namespace OpenAuditLog
{
    using System;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// A destination for audit log events.  Supply a synchronous <see cref="Action"/>, an asynchronous
    /// <see cref="AsyncAction"/> (see <see cref="FromAsync(string, Func{AuditLogEntry, CancellationToken, Task{bool}})"/>),
    /// or derive from this class and override <see cref="SendAsync(AuditLogEntry, CancellationToken)"/>.
    /// A delivery returning false or throwing counts as a failed attempt and is retried with backoff.
    /// </summary>
    public class AuditLogTarget
    {
        #region Public-Members

        /// <summary>
        /// Unique identifier.  Persisted with each pending entry, so keep it stable across restarts.
        /// </summary>
        public string GUID { get; set; } = Guid.NewGuid().ToString();

        /// <summary>
        /// Unique name.
        /// </summary>
        public string Name { get; set; } = null;

        /// <summary>
        /// Synchronous delivery function.  Return true on success.
        /// </summary>
        public Func<AuditLogEntry, bool> Action { get; set; } = null;

        /// <summary>
        /// Asynchronous delivery function.  Return true on success.  Takes precedence over <see cref="Action"/>.
        /// </summary>
        public Func<AuditLogEntry, CancellationToken, Task<bool>> AsyncAction { get; set; } = null;

        /// <summary>
        /// Maximum time allowed for a single delivery.  A delivery exceeding it is cancelled and counted as a failure.
        /// Null means no per-target limit.
        /// </summary>
        public TimeSpan? Timeout
        {
            get
            {
                return _Timeout;
            }
            set
            {
                if (value != null && value.Value <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(Timeout), "Timeout must be greater than zero.");
                _Timeout = value;
            }
        }

        #endregion

        #region Private-Members

        private TimeSpan? _Timeout = null;
        private Task _Abandoned = null;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate with a synchronous delivery function and an auto-generated GUID.
        /// </summary>
        /// <param name="name">Name.</param>
        /// <param name="action">Delivery function; return true on success.</param>
        public AuditLogTarget(string name, Func<AuditLogEntry, bool> action)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            Action = action ?? throw new ArgumentNullException(nameof(action));
        }

        /// <summary>
        /// Instantiate with a synchronous delivery function.
        /// </summary>
        /// <param name="guid">GUID.</param>
        /// <param name="name">Name.</param>
        /// <param name="action">Delivery function; return true on success.</param>
        public AuditLogTarget(string guid, string name, Func<AuditLogEntry, bool> action)
        {
            GUID = guid ?? throw new ArgumentNullException(nameof(guid));
            Name = name ?? throw new ArgumentNullException(nameof(name));
            Action = action ?? throw new ArgumentNullException(nameof(action));
        }

        /// <summary>
        /// Instantiate for a derived class that overrides <see cref="SendAsync(AuditLogEntry, CancellationToken)"/>.
        /// </summary>
        /// <param name="guid">GUID.  A new GUID is generated when null.</param>
        /// <param name="name">Name.</param>
        protected AuditLogTarget(string guid, string name)
        {
            GUID = guid ?? Guid.NewGuid().ToString();
            Name = name ?? throw new ArgumentNullException(nameof(name));
        }

        /// <summary>
        /// Create a target with an asynchronous delivery function and an auto-generated GUID.
        /// </summary>
        /// <param name="name">Name.</param>
        /// <param name="action">Delivery function; return true on success.</param>
        /// <returns>Target.</returns>
        public static AuditLogTarget FromAsync(string name, Func<AuditLogEntry, CancellationToken, Task<bool>> action)
        {
            return FromAsync(Guid.NewGuid().ToString(), name, action);
        }

        /// <summary>
        /// Create a target with an asynchronous delivery function.
        /// </summary>
        /// <param name="guid">GUID.</param>
        /// <param name="name">Name.</param>
        /// <param name="action">Delivery function; return true on success.</param>
        /// <returns>Target.</returns>
        public static AuditLogTarget FromAsync(string guid, string name, Func<AuditLogEntry, CancellationToken, Task<bool>> action)
        {
            if (guid == null) throw new ArgumentNullException(nameof(guid));
            if (action == null) throw new ArgumentNullException(nameof(action));
            return new AuditLogTarget(guid, name) { AsyncAction = action };
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Deliver an entry, applying <see cref="Timeout"/>.
        /// </summary>
        /// <param name="entry">Entry.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>True if delivered.</returns>
        public async Task<bool> DeliverAsync(AuditLogEntry entry, CancellationToken token = default)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));

            if (_Timeout == null) return await SendAsync(entry, token).ConfigureAwait(false);

            CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(_Timeout.Value);

            // Run on the thread pool so a target that blocks synchronously cannot defeat the timeout.
            Task<bool> send = Task.Run(() => SendAsync(entry, cts.Token));
            Task completed = await Task.WhenAny(send, Task.Delay(System.Threading.Timeout.Infinite, cts.Token)).ConfigureAwait(false);

            if (completed == send)
            {
                cts.Dispose();
                return await send.ConfigureAwait(false);
            }

            // The send ignored cancellation and is still running.  Remember it so the next delivery to this
            // target waits for it instead of overtaking it.
            _Abandoned = send;
            _ = send.ContinueWith(t => { _ = t.Exception; cts.Dispose(); }, TaskScheduler.Default);

            token.ThrowIfCancellationRequested();
            throw new TimeoutException("Delivery to target '" + Name + "' exceeded " + _Timeout.Value.TotalMilliseconds + "ms.");
        }

        /// <summary>
        /// True while a delivery abandoned after exceeding <see cref="Timeout"/> is still running.  The audit log does not
        /// start another delivery to this target until it finishes, so later entries cannot overtake it.
        /// </summary>
        public bool HasAbandonedDelivery
        {
            get
            {
                Task abandoned = _Abandoned;
                return abandoned != null && !abandoned.IsCompleted;
            }
        }

        /// <inheritdoc />
        public override string ToString()
        {
            return Name + " (" + GUID + ")";
        }

        #endregion

        #region Protected-Methods

        /// <summary>
        /// True when the target is able to deliver entries.  Derived classes overriding <see cref="SendAsync(AuditLogEntry, CancellationToken)"/> should return true.
        /// </summary>
        protected internal virtual bool CanDeliver
        {
            get { return AsyncAction != null || Action != null; }
        }

        /// <summary>
        /// Deliver an entry.  Override in derived classes.
        /// </summary>
        /// <param name="entry">Entry.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>True if delivered.</returns>
        protected virtual Task<bool> SendAsync(AuditLogEntry entry, CancellationToken token)
        {
            if (AsyncAction != null) return AsyncAction(entry, token);
            if (Action != null) return Task.FromResult(Action(entry));
            throw new InvalidOperationException("Target '" + Name + "' has no delivery function.");
        }

        #endregion

    }
}
