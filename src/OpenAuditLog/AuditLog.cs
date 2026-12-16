namespace OpenAuditLog
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Extensions.Logging;
    using OpenAuditLog.Integrity;
    using OpenAuditLog.Storage;
    using OpenAuditLog.Telemetry;

    /// <summary>
    /// Durable audit log.  Events added with <see cref="AddEvent"/> are persisted (one record per target) before the call
    /// returns, then delivered at-least-once, in order per target, by a background emitter.  Targets are delivered to in
    /// parallel.  Failed deliveries are retried with exponential backoff; entries that exhaust their attempts are
    /// dead-lettered.  Thread-safe.
    /// </summary>
    public class AuditLog : IAuditLog
    {
        #region Public-Members

        /// <summary>
        /// Simple logger, for example <c>Console.WriteLine</c>.  Also serves as a logger of last resort for entries that
        /// cannot be delivered.  For structured logging pass an <see cref="ILoggerFactory"/> to the constructor.
        /// </summary>
        public Action<string> Logger { get; set; } = null;

        /// <summary>
        /// Maximum time between emitter passes, in milliseconds.
        /// </summary>
        public int IntervalMs
        {
            get { return _Options.IntervalMs; }
            set { _Options.IntervalMs = value; }
        }

        /// <summary>
        /// Maximum entries processed per target per pass.
        /// </summary>
        public int BatchSize
        {
            get { return _Options.BatchSize; }
            set { _Options.BatchSize = value; }
        }

        /// <summary>
        /// Default maximum delivery attempts per target.
        /// </summary>
        public int MaxAttempts
        {
            get { return _Options.MaxAttempts; }
            set { _Options.MaxAttempts = value; }
        }

        /// <summary>
        /// Options in effect.
        /// </summary>
        public AuditLogOptions Options
        {
            get { return _Options; }
        }

        /// <summary>
        /// Underlying store.
        /// </summary>
        public IAuditLogStore Store
        {
            get { return _Store; }
        }

        /// <inheritdoc />
        public IReadOnlyList<AuditLogTarget> Targets
        {
            get
            {
                lock (_Lock)
                {
                    return _Targets.ToList();
                }
            }
        }

        /// <inheritdoc />
        public event EventHandler<EntryEventArgs> EntrySendFailure;

        /// <inheritdoc />
        public event EventHandler<EntryEventArgs> EntryEvicted;

        /// <inheritdoc />
        public event EventHandler<EntryEventArgs> EntryDelivered;

        #endregion

        #region Private-Members

        private const string _Header = "[OpenAuditLog] ";
        private static readonly TimeSpan _MaintenanceInterval = TimeSpan.FromMinutes(1);

        private readonly AuditLogOptions _Options;
        private readonly IAuditLogStore _Store;
        private readonly bool _OwnsStore;
        private readonly ILogger _ILogger;
        private readonly AuditLogInstruments _Instruments;

        private readonly object _Lock = new object();
        private readonly List<AuditLogTarget> _Targets = new List<AuditLogTarget>();
        private ChainState _ChainHead = null;

        // One lock per target: a target is never processed by two workers at once (preserving its order),
        // while different targets proceed independently.
        private readonly Dictionary<AuditLogTarget, SemaphoreSlim> _TargetLocks = new Dictionary<AuditLogTarget, SemaphoreSlim>();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<Task, byte> _InFlight = new System.Collections.Concurrent.ConcurrentDictionary<Task, byte>();
        private readonly SemaphoreSlim _Wake = new SemaphoreSlim(0, 1);
        private readonly CancellationTokenSource _TokenSource = new CancellationTokenSource();
        private readonly Task _Emitter = null;
        private DateTime _LastMaintenanceUtc = DateTime.MinValue;
        private int _MaintenanceRunning = 0;
        private int _Disposed = 0;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate with default options and a SQLite database.
        /// </summary>
        /// <param name="filename">SQLite database filename.</param>
        public AuditLog(string filename)
            : this(new AuditLogOptions { DatabaseFilename = filename ?? throw new ArgumentNullException(nameof(filename)) })
        {
        }

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="options">Options.</param>
        /// <param name="store">Store; when null a <see cref="SqliteAuditLogStore"/> is created for <see cref="AuditLogOptions.DatabaseFilename"/>
        /// and disposed with this instance.  A supplied store is not disposed.</param>
        /// <param name="loggerFactory">Optional logger factory for structured logging.</param>
        public AuditLog(AuditLogOptions options, IAuditLogStore store = null, ILoggerFactory loggerFactory = null)
        {
            _Options = options ?? throw new ArgumentNullException(nameof(options));
            if (_Options.Retry == null) _Options.Retry = new RetryPolicy();
            if (_Options.Integrity == null) _Options.Integrity = new IntegrityOptions();
            if (_Options.UtcNow == null) _Options.UtcNow = () => DateTime.UtcNow;

            if (store == null)
            {
                if (String.IsNullOrEmpty(_Options.DatabaseFilename)) throw new ArgumentException("DatabaseFilename is required when no store is supplied.", nameof(options));
                store = new SqliteAuditLogStore(_Options.DatabaseFilename);
                _OwnsStore = true;
            }

            _Store = store;
            _ILogger = loggerFactory?.CreateLogger("OpenAuditLog");

            try
            {
                _Store.Initialize();
                if (_Options.Integrity.Enabled) _ChainHead = _Store.GetChainHead();
            }
            catch
            {
                if (_OwnsStore) _Store.Dispose();
                throw;
            }

            _Instruments = new AuditLogInstruments(() => _Store.CountPending(null));

            if (_Options.StartEmitter)
            {
                CancellationToken token = _TokenSource.Token;
                _Emitter = Task.Run(() => EmitterLoopAsync(token));
            }
        }

        #endregion

        #region Public-Methods

        /// <inheritdoc />
        public void AddTarget(AuditLogTarget target)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            if (String.IsNullOrEmpty(target.Name)) throw new ArgumentNullException(nameof(AuditLogTarget.Name));
            if (String.IsNullOrEmpty(target.GUID)) throw new ArgumentNullException(nameof(AuditLogTarget.GUID));
            if (!target.CanDeliver) throw new ArgumentNullException(nameof(AuditLogTarget.Action), "Target has no delivery function.");

            lock (_Lock)
            {
                if (_Targets.Any(t => t.Name.Equals(target.Name)))
                    throw new ArgumentException("Target with name '" + target.Name + "' already exists.");

                if (_Targets.Any(t => SameGuid(t.GUID, target.GUID)))
                    throw new ArgumentException("Target with GUID '" + target.GUID + "' already exists.");

                _Targets.Add(target);
            }

            Log(LogLevel.Information, "added target " + target.Name + " GUID " + target.GUID);
            Signal();
        }

        /// <inheritdoc />
        public bool TargetExistsByName(string name)
        {
            if (String.IsNullOrEmpty(name)) throw new ArgumentNullException(nameof(name));

            lock (_Lock)
            {
                return _Targets.Any(t => t.Name.Equals(name));
            }
        }

        /// <inheritdoc />
        public bool TargetExistsByGuid(string guid)
        {
            if (String.IsNullOrEmpty(guid)) throw new ArgumentNullException(nameof(guid));

            lock (_Lock)
            {
                return _Targets.Any(t => SameGuid(t.GUID, guid));
            }
        }

        /// <inheritdoc />
        public void RemoveTarget(string guid, bool deletePending = true)
        {
            if (String.IsNullOrEmpty(guid)) throw new ArgumentNullException(nameof(guid));

            List<AuditLogTarget> removed;

            lock (_Lock)
            {
                removed = _Targets.Where(t => SameGuid(t.GUID, guid)).ToList();
                if (removed.Count < 1) return;

                foreach (AuditLogTarget target in removed) _Targets.Remove(target);
                if (deletePending) _Store.DeletePendingForTarget(guid);
            }

            foreach (AuditLogTarget target in removed)
            {
                Log(LogLevel.Information, "removed target " + target.Name + " GUID " + target.GUID + (deletePending ? " and deleted its pending entries" : ""));
            }
        }

        /// <inheritdoc />
        public string AddEvent(AuditLogEntry entry, IEnumerable<string> targetGuids = null, int? maxAttempts = null)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            if (maxAttempts != null && maxAttempts.Value < 1) throw new ArgumentException("The value for 'maxAttempts' must be one or greater.");
            ThrowIfDisposed();

            if (String.IsNullOrEmpty(entry.GUID)) entry.GUID = Guid.NewGuid().ToString();
            entry.MaxAttempts = maxAttempts ?? _Options.MaxAttempts;

            if (_Options.Redactor != null)
            {
                AuditLogEntry redacted = _Options.Redactor(entry);
                if (redacted == null) throw new InvalidOperationException("The configured Redactor returned null.");
                redacted.GUID = entry.GUID;
                redacted.MaxAttempts = entry.MaxAttempts;
                entry = redacted;
            }

            List<string> explicitTargets = null;
            if (targetGuids != null)
            {
                explicitTargets = targetGuids
                    .Where(g => !String.IsNullOrEmpty(g))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (explicitTargets.Count < 1) throw new ArgumentException("At least one target GUID must be supplied when targetGuids is not null.", nameof(targetGuids));
            }

            AuditLogModel model = new AuditLogModel(entry);

            lock (_Lock)
            {
                List<string> destinations = explicitTargets ?? _Targets.Select(t => t.GUID).ToList();
                if (destinations.Count < 1)
                {
                    throw new InvalidOperationException(
                        "No targets are registered, so the event would be lost.  Add a target first, or pass targetGuids explicitly to persist it for a target that will be registered later.");
                }

                ChainState newHead = null;
                if (_Options.Integrity.Enabled)
                {
                    model.Sequence = (_ChainHead?.Sequence ?? 0) + 1;
                    model.PreviousHash = _ChainHead?.Hash;
                    model.Hash = AuditLogIntegrity.ComputeHash(model, _Options.Integrity.Key);
                    newHead = new ChainState { Sequence = model.Sequence, Hash = model.Hash };
                }

                List<AuditLogModel> records = new List<AuditLogModel>(destinations.Count);
                foreach (string destination in destinations)
                {
                    AuditLogModel record = model.Clone();
                    record.Id = 0;
                    record.TargetGUID = destination;
                    records.Add(record);
                }

                _Store.Insert(records, newHead);
                if (newHead != null) _ChainHead = newHead;
            }

            entry.Sequence = model.Sequence;
            entry.Hash = model.Hash;
            entry.PreviousHash = model.PreviousHash;

            _Instruments.EventsAdded.Add(1);
            Signal();
            return model.GUID;
        }

        /// <inheritdoc />
        public void RemoveEvent(string guid, string targetGuid = null)
        {
            if (String.IsNullOrEmpty(guid)) throw new ArgumentNullException(nameof(guid));
            ThrowIfDisposed();
            _Store.DeletePending(guid, targetGuid);
        }

        /// <inheritdoc />
        public async Task<int> ProcessPendingAsync(CancellationToken token = default)
        {
            PassResult result = await RunPassAsync(token).ConfigureAwait(false);
            return result.Processed;
        }

        /// <inheritdoc />
        public async Task<int> FlushAsync(CancellationToken token = default)
        {
            int total = 0;

            while (true)
            {
                PassResult result = await RunPassAsync(token).ConfigureAwait(false);
                total += result.Processed;
                if (result.Processed == 0) return total;
            }
        }

        /// <inheritdoc />
        public long GetPendingCount(string targetGuid = null)
        {
            ThrowIfDisposed();
            return _Store.CountPending(targetGuid);
        }

        /// <inheritdoc />
        public List<string> GetOrphanedTargetGuids()
        {
            ThrowIfDisposed();
            HashSet<string> registered = RegisteredGuids();
            return _Store.GetPendingTargetGuids().Where(g => !registered.Contains(g)).ToList();
        }

        /// <inheritdoc />
        public int PurgeOrphanedEntries()
        {
            ThrowIfDisposed();

            lock (_Lock)
            {
                int deleted = _Store.DeletePendingExcept(RegisteredGuids());
                if (deleted > 0) Log(LogLevel.Information, "purged " + deleted + " pending entries for unregistered targets");
                return deleted;
            }
        }

        /// <inheritdoc />
        public List<AuditLogModel> QueryHistory(AuditLogQuery query = null)
        {
            ThrowIfDisposed();
            return _Store.QueryHistory(query ?? new AuditLogQuery());
        }

        /// <inheritdoc />
        public List<AuditLogModel> GetDeadLetters(AuditLogQuery query = null)
        {
            ThrowIfDisposed();
            return _Store.QueryDeadLetters(query ?? new AuditLogQuery());
        }

        /// <inheritdoc />
        public long GetDeadLetterCount(string targetGuid = null)
        {
            ThrowIfDisposed();
            return _Store.CountDeadLetters(targetGuid);
        }

        /// <inheritdoc />
        public int RequeueDeadLetter(string guid, string targetGuid = null, int? maxAttempts = null)
        {
            if (String.IsNullOrEmpty(guid)) throw new ArgumentNullException(nameof(guid));
            if (maxAttempts != null && maxAttempts.Value < 1) throw new ArgumentException("The value for 'maxAttempts' must be one or greater.");
            ThrowIfDisposed();

            int count = _Store.RequeueDeadLetters(guid, targetGuid, maxAttempts ?? _Options.MaxAttempts);
            if (count > 0)
            {
                Log(LogLevel.Information, "requeued " + count + " dead-lettered entries for event " + guid);
                Signal();
            }

            return count;
        }

        /// <inheritdoc />
        public int PurgeDeadLetters(DateTime? olderThanUtc = null)
        {
            ThrowIfDisposed();
            return _Store.PurgeDeadLetters(olderThanUtc);
        }

        /// <summary>
        /// Stop the emitter, wait for in-flight deliveries to finish (up to <see cref="AuditLogOptions.ShutdownTimeoutMs"/> in total),
        /// and release resources.  Pending entries remain persisted and are delivered the next time the database is opened.
        /// </summary>
        public void Dispose()
        {
            if (!BeginDispose()) return;

            bool completed;
            try
            {
                completed = WhenStopped().Wait(TimeSpan.FromMilliseconds(_Options.ShutdownTimeoutMs));
            }
            catch (AggregateException)
            {
                completed = true;
            }

            CompleteDispose(completed);
        }

        /// <summary>
        /// Asynchronously stop the emitter, wait for in-flight deliveries to finish (up to <see cref="AuditLogOptions.ShutdownTimeoutMs"/> in total),
        /// and release resources.
        /// </summary>
        /// <returns>Task.</returns>
        public async ValueTask DisposeAsync()
        {
            if (!BeginDispose()) return;

            Task stopped = WhenStopped();
            Task finished = await Task.WhenAny(stopped, Task.Delay(_Options.ShutdownTimeoutMs)).ConfigureAwait(false);
            CompleteDispose(finished == stopped);
        }

        #endregion

        #region Private-Methods

        private bool BeginDispose()
        {
            if (Interlocked.Exchange(ref _Disposed, 1) != 0) return false;

            Log(LogLevel.Debug, "disposing");
            _TokenSource.Cancel();
            return true;
        }

        private Task WhenStopped()
        {
            List<Task> tasks = _InFlight.Keys.ToList();
            if (_Emitter != null) tasks.Add(_Emitter);

            // Observe faults so waiting never throws; callers only care about completion.
            return Task.WhenAll(tasks.Select(t => t.ContinueWith(_ => { }, TaskScheduler.Default)));
        }

        private void CompleteDispose(bool stoppedCleanly)
        {
            if (!stoppedCleanly) Log(LogLevel.Warning, "deliveries did not stop within the shutdown timeout; closing the store anyway");

            _Instruments.Dispose();
            if (_OwnsStore) _Store.Dispose();
            _TokenSource.Dispose();
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _Disposed) != 0) throw new ObjectDisposedException(nameof(AuditLog));
        }

        private static bool SameGuid(string a, string b)
        {
            return String.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        private HashSet<string> RegisteredGuids()
        {
            lock (_Lock)
            {
                return new HashSet<string>(_Targets.Select(t => t.GUID), StringComparer.OrdinalIgnoreCase);
            }
        }

        private bool IsRegistered(AuditLogTarget target)
        {
            lock (_Lock)
            {
                return _Targets.Contains(target);
            }
        }

        private SemaphoreSlim GetTargetLock(AuditLogTarget target)
        {
            lock (_Lock)
            {
                if (!_TargetLocks.TryGetValue(target, out SemaphoreSlim sem))
                {
                    sem = new SemaphoreSlim(1, 1);
                    _TargetLocks[target] = sem;
                }

                return sem;
            }
        }

        private void Signal()
        {
            try
            {
                if (_Wake.CurrentCount == 0) _Wake.Release();
            }
            catch (SemaphoreFullException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private Task Track(Task task)
        {
            _InFlight.TryAdd(task, 0);
            _ = task.ContinueWith(t => _InFlight.TryRemove(t, out _), TaskScheduler.Default);
            return task;
        }

        private async Task EmitterLoopAsync(CancellationToken token)
        {
            Log(LogLevel.Debug, "emitter started");

            while (!token.IsCancellationRequested)
            {
                try
                {
                    RunMaintenance();

                    List<AuditLogTarget> targets;
                    lock (_Lock)
                    {
                        targets = _Targets.ToList();
                    }

                    // Start a worker for every idle target.  A target that is still busy (for example, a slow
                    // delivery) is skipped and does not delay any other target.
                    foreach (AuditLogTarget target in targets)
                    {
                        SemaphoreSlim sem = GetTargetLock(target);
                        if (!sem.Wait(0)) continue;
                        _ = Track(Task.Run(() => WorkerAsync(target, sem, token)));
                    }
                }
                catch (Exception e)
                {
                    Log(LogLevel.Error, "emitter iteration failed", e);
                }

                try
                {
                    await _Wake.WaitAsync(_Options.IntervalMs, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }

            Log(LogLevel.Debug, "emitter stopped");
        }

        private async Task WorkerAsync(AuditLogTarget target, SemaphoreSlim sem, CancellationToken token)
        {
            try
            {
                TargetPassResult result = await ProcessTargetAsync(target, token).ConfigureAwait(false);
                if (result.Backlog) Signal();
            }
            catch (Exception e) when (token.IsCancellationRequested)
            {
                _ = e;
            }
            catch (Exception e)
            {
                Log(LogLevel.Error, "delivery worker for target " + target.Name + " failed", e);
            }
            finally
            {
                sem.Release();
            }
        }

        private async Task<PassResult> RunPassAsync(CancellationToken token)
        {
            ThrowIfDisposed();
            RunMaintenance();

            List<AuditLogTarget> targets;
            lock (_Lock)
            {
                targets = _Targets.ToList();
            }

            if (targets.Count < 1) return new PassResult();

            Task<TargetPassResult>[] tasks = targets.Select(t => RunTargetAsync(t, token)).ToArray();
            foreach (Task<TargetPassResult> task in tasks) _ = Track(task);
            TargetPassResult[] results = await Task.WhenAll(tasks).ConfigureAwait(false);

            return new PassResult
            {
                Processed = results.Sum(r => r.Processed),
                Backlog = results.Any(r => r.Backlog)
            };
        }

        private async Task<TargetPassResult> RunTargetAsync(AuditLogTarget target, CancellationToken token)
        {
            SemaphoreSlim sem = GetTargetLock(target);
            await sem.WaitAsync(token).ConfigureAwait(false);

            try
            {
                ThrowIfDisposed();
                return await ProcessTargetAsync(target, token).ConfigureAwait(false);
            }
            finally
            {
                sem.Release();
            }
        }

        private async Task<TargetPassResult> ProcessTargetAsync(AuditLogTarget target, CancellationToken token)
        {
            // Yield so one target's synchronous work does not delay the others.
            await Task.Yield();

            TargetPassResult result = new TargetPassResult();
            if (token.IsCancellationRequested || _TokenSource.IsCancellationRequested) return result;

            // A delivery abandoned after a timeout may still be running.  Starting the next one now could let a
            // later entry overtake it, so wait (without counting an attempt) until it finishes.
            if (target.HasAbandonedDelivery) return result;

            DateTime now = _Options.UtcNow();
            List<AuditLogModel> records = _Store.SelectPending(target.GUID, _Options.BatchSize, _Options.PreserveOrder ? (DateTime?)null : now);
            bool allDelivered = true;

            foreach (AuditLogModel record in records)
            {
                token.ThrowIfCancellationRequested();
                if (!IsRegistered(target)) return result;

                if (record.Attempts >= record.MaxAttempts)
                {
                    Evict(record, target, SafeToEntry(record));
                    result.Processed++;
                    continue;
                }

                if (record.NextAttemptUtc != null && record.NextAttemptUtc.Value > now)
                {
                    allDelivered = false;
                    if (_Options.PreserveOrder) break;
                    continue;
                }

                bool delivered = await DeliverAsync(target, record, token).ConfigureAwait(false);
                result.Processed++;

                if (!delivered)
                {
                    allDelivered = false;
                    if (_Options.PreserveOrder || target.HasAbandonedDelivery) break;
                }
            }

            result.Backlog = allDelivered && records.Count >= _Options.BatchSize;
            return result;
        }

        private async Task<bool> DeliverAsync(AuditLogTarget target, AuditLogModel record, CancellationToken token)
        {
            KeyValuePair<string, object> targetTag = AuditLogInstruments.TargetTag(target);
            Stopwatch sw = Stopwatch.StartNew();
            AuditLogEntry entry = null;
            Exception exception = null;
            bool delivered = false;

            using (Activity activity = AuditLogTelemetry.ActivitySource.StartActivity("OpenAuditLog.Deliver", ActivityKind.Producer))
            {
                activity?.SetTag("openauditlog.event.guid", record.GUID);
                activity?.SetTag("openauditlog.target.name", target.Name);
                activity?.SetTag("openauditlog.target.guid", target.GUID);
                activity?.SetTag("openauditlog.attempt", record.Attempts + 1);

                try
                {
                    entry = record.ToAuditLogEntry();
                    delivered = await target.DeliverAsync(entry, token).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    exception = e;
                }

                // Shutting down: an unsuccessful attempt is not counted and the entry stays pending.
                if (!delivered && token.IsCancellationRequested) throw new OperationCanceledException(token);

                sw.Stop();
                activity?.SetStatus(delivered ? ActivityStatusCode.Ok : ActivityStatusCode.Error, delivered ? null : (exception?.Message ?? "target reported failure"));
            }

            _Instruments.DeliveryDuration.Record(sw.Elapsed.TotalMilliseconds, targetTag, new KeyValuePair<string, object>("outcome", delivered ? "success" : "failure"));

            if (entry == null) entry = SafeToEntry(record);
            DateTime now = _Options.UtcNow();

            if (delivered)
            {
                _Store.CompleteDelivery(record, now, _Options.RetainHistory);
                _Instruments.DeliveriesSucceeded.Add(1, targetTag);
                Log(LogLevel.Debug, "target " + target.GUID + " " + target.Name + " success for entry " + record.GUID);
                Raise(EntryDelivered, new EntryEventArgs(entry, target));
                return true;
            }

            record.Attempts++;
            record.LastError = Common.Truncate(exception != null ? exception.GetType().Name + ": " + exception.Message : "Target reported failure.", 2048);
            record.NextAttemptUtc = now + _Options.Retry.GetDelay(record.Attempts);
            bool exhausted = record.Attempts >= record.MaxAttempts;

            // Persist the attempt before logging or raising events, so nothing downstream can lose it.
            if (!exhausted) _Store.UpdateAttempt(record);
            _Instruments.DeliveriesFailed.Add(1, targetTag);

            Log(LogLevel.Warning,
                "target " + target.GUID + " " + target.Name + " failed for entry " + record.GUID +
                " (" + record.Attempts + " of " + record.MaxAttempts + " max): " + record.LastError,
                exception);

            if (exhausted)
            {
                Evict(record, target, entry, true, exception);
            }
            else
            {
                Raise(EntrySendFailure, new EntryEventArgs(entry, target, exception));
            }

            return false;
        }

        private void Evict(AuditLogModel record, AuditLogTarget target, AuditLogEntry entry, bool finalAttemptFailed = false, Exception lastException = null)
        {
            _Store.Evict(record, _Options.UtcNow(), _Options.EnableDeadLetter);
            _Instruments.EntriesEvicted.Add(1, AuditLogInstruments.TargetTag(target));

            Log(LogLevel.Error,
                "entry " + record.GUID + " for target " + target.Name + " reached maximum attempts (" + record.Attempts + " of " + record.MaxAttempts + "), " +
                (_Options.EnableDeadLetter ? "moved to dead letters" : "deleted") + ":" + Environment.NewLine +
                Common.SerializeJson(entry, false));

            if (finalAttemptFailed)
            {
                // The final failed attempt is reported before the eviction, matching the order of earlier attempts.
                Raise(EntrySendFailure, new EntryEventArgs(entry, target, lastException));
            }

            Raise(EntryEvicted, new EntryEventArgs(entry, target));
        }

        private AuditLogEntry SafeToEntry(AuditLogModel record)
        {
            try
            {
                return record.ToAuditLogEntry();
            }
            catch (Exception)
            {
                return new AuditLogEntry
                {
                    GUID = record.GUID,
                    TargetGUID = record.TargetGUID,
                    Type = record.Type,
                    Result = record.Result,
                    CreatedUtc = record.CreatedUtc,
                    MaxAttempts = record.MaxAttempts
                };
            }
        }

        private void RunMaintenance()
        {
            if (_Options.HistoryRetention == null && _Options.DeadLetterRetention == null) return;
            if (Interlocked.Exchange(ref _MaintenanceRunning, 1) != 0) return;

            try
            {
                DateTime now = _Options.UtcNow();
                if (now - _LastMaintenanceUtc < _MaintenanceInterval) return;
                _LastMaintenanceUtc = now;

                if (_Options.HistoryRetention != null)
                {
                    int purged = _Store.PurgeHistory(now - _Options.HistoryRetention.Value);
                    if (purged > 0) Log(LogLevel.Information, "purged " + purged + " history records past retention");
                }

                if (_Options.DeadLetterRetention != null)
                {
                    int purged = _Store.PurgeDeadLetters(now - _Options.DeadLetterRetention.Value);
                    if (purged > 0) Log(LogLevel.Information, "purged " + purged + " dead letters past retention");
                }
            }
            catch (Exception e)
            {
                Log(LogLevel.Error, "retention maintenance failed", e);
            }
            finally
            {
                Volatile.Write(ref _MaintenanceRunning, 0);
            }
        }

        private void Raise(EventHandler<EntryEventArgs> handler, EntryEventArgs args)
        {
            if (handler == null) return;

            try
            {
                handler(this, args);
            }
            catch (Exception e)
            {
                Log(LogLevel.Error, "an event handler threw an exception", e);
            }
        }

        private void Log(LogLevel level, string msg, Exception e = null)
        {
            // Loggers must never take down delivery, so failures in either sink are swallowed.
            Action<string> logger = Logger;
            if (logger != null)
            {
                try
                {
                    logger(_Header + msg + (e != null ? Environment.NewLine + e : ""));
                }
                catch
                {
                }
            }

            ILogger structured = _ILogger;
            if (structured != null)
            {
                try
                {
                    if (structured.IsEnabled(level)) structured.Log(level, e, "{Message}", msg);
                }
                catch
                {
                }
            }
        }

        #endregion

        #region Private-Classes

        private sealed class PassResult
        {
            internal int Processed;
            internal bool Backlog;
        }

        private sealed class TargetPassResult
        {
            internal int Processed;
            internal bool Backlog;
        }

        #endregion
    }
}
