namespace OpenAuditLog
{
    using System;

    /// <summary>
    /// Configuration for <see cref="AuditLog"/>.  Bindable from <c>IConfiguration</c>; delegate-typed members must be set in code.
    /// </summary>
    public class AuditLogOptions
    {
        #region Public-Members

        /// <summary>
        /// SQLite database filename used when no custom store is supplied.
        /// </summary>
        public string DatabaseFilename { get; set; } = "auditlog.db";

        /// <summary>
        /// Maximum time between emitter passes, in milliseconds.  The emitter also wakes immediately when an event is added.
        /// </summary>
        public int IntervalMs
        {
            get { return _IntervalMs; }
            set
            {
                if (value < 1) throw new ArgumentException("IntervalMs must be greater than zero.");
                _IntervalMs = value;
            }
        }

        /// <summary>
        /// Maximum entries processed per target per pass.
        /// </summary>
        public int BatchSize
        {
            get { return _BatchSize; }
            set
            {
                if (value < 1) throw new ArgumentException("BatchSize must be greater than zero.");
                _BatchSize = value;
            }
        }

        /// <summary>
        /// Default maximum delivery attempts per target before an entry is evicted.
        /// </summary>
        public int MaxAttempts
        {
            get { return _MaxAttempts; }
            set
            {
                if (value < 1) throw new ArgumentException("MaxAttempts must be one or greater.");
                _MaxAttempts = value;
            }
        }

        /// <summary>
        /// Backoff applied between failed delivery attempts.
        /// </summary>
        public RetryPolicy Retry { get; set; } = new RetryPolicy();

        /// <summary>
        /// When true (default), entries are delivered to each target strictly in the order they were added: a failed
        /// entry blocks later entries for the same target until it succeeds or is evicted.  When false, later entries
        /// may be delivered while a failed entry waits for its retry.
        /// </summary>
        public bool PreserveOrder { get; set; } = true;

        /// <summary>
        /// When true (default), entries that exhaust their attempts are moved to a dead-letter table instead of being deleted.
        /// </summary>
        public bool EnableDeadLetter { get; set; } = true;

        /// <summary>
        /// When true, successfully delivered entries are copied to a queryable history table.  Default false.
        /// </summary>
        public bool RetainHistory { get; set; } = false;

        /// <summary>
        /// How long history records are retained.  Null keeps history indefinitely.
        /// </summary>
        public TimeSpan? HistoryRetention { get; set; } = null;

        /// <summary>
        /// How long dead-letter records are retained.  Null keeps them indefinitely.
        /// </summary>
        public TimeSpan? DeadLetterRetention { get; set; } = null;

        /// <summary>
        /// Tamper-evident hash chaining.
        /// </summary>
        public IntegrityOptions Integrity { get; set; } = new IntegrityOptions();

        /// <summary>
        /// When true (default), the background emitter starts on construction.  Set to false to drive delivery
        /// manually with <see cref="AuditLog.ProcessPendingAsync(System.Threading.CancellationToken)"/>.
        /// </summary>
        public bool StartEmitter { get; set; } = true;

        /// <summary>
        /// Maximum time Dispose waits for an in-flight delivery to observe cancellation, in milliseconds.
        /// </summary>
        public int ShutdownTimeoutMs
        {
            get { return _ShutdownTimeoutMs; }
            set
            {
                if (value < 0) throw new ArgumentException("ShutdownTimeoutMs must be zero or greater.");
                _ShutdownTimeoutMs = value;
            }
        }

        /// <summary>
        /// Optional function applied to every entry before it is persisted, for example to mask personal data.
        /// Return the entry to store (it may be the same instance).  See <see cref="Redaction.PropertyRedactor"/>.
        /// </summary>
        public Func<AuditLogEntry, AuditLogEntry> Redactor { get; set; } = null;

        /// <summary>
        /// Clock used for retry scheduling and retention.  Override in tests.
        /// </summary>
        public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

        #endregion

        #region Private-Members

        private int _IntervalMs = 5000;
        private int _BatchSize = 100;
        private int _MaxAttempts = 5;
        private int _ShutdownTimeoutMs = 30000;

        #endregion
    }

    /// <summary>
    /// Exponential backoff with jitter between failed delivery attempts.
    /// </summary>
    public class RetryPolicy
    {
        #region Public-Members

        /// <summary>
        /// Delay after the first failure, in milliseconds.  Zero retries on the next emitter pass.
        /// </summary>
        public int InitialDelayMs
        {
            get { return _InitialDelayMs; }
            set
            {
                if (value < 0) throw new ArgumentException("InitialDelayMs must be zero or greater.");
                _InitialDelayMs = value;
            }
        }

        /// <summary>
        /// Upper bound on the delay, in milliseconds.
        /// </summary>
        public int MaxDelayMs
        {
            get { return _MaxDelayMs; }
            set
            {
                if (value < 0) throw new ArgumentException("MaxDelayMs must be zero or greater.");
                _MaxDelayMs = value;
            }
        }

        /// <summary>
        /// Multiplier applied to the delay after each successive failure.
        /// </summary>
        public double Multiplier
        {
            get { return _Multiplier; }
            set
            {
                if (value < 1) throw new ArgumentException("Multiplier must be one or greater.");
                _Multiplier = value;
            }
        }

        /// <summary>
        /// Random jitter as a fraction of the delay (0 to 1).  0.2 means plus or minus 20 percent.
        /// </summary>
        public double JitterRatio
        {
            get { return _JitterRatio; }
            set
            {
                if (value < 0 || value > 1) throw new ArgumentException("JitterRatio must be between zero and one.");
                _JitterRatio = value;
            }
        }

        #endregion

        #region Private-Members

        private int _InitialDelayMs = 1000;
        private int _MaxDelayMs = 300000;
        private double _Multiplier = 2.0;
        private double _JitterRatio = 0.2;

        [ThreadStatic]
        private static Random _Random;

        #endregion

        #region Public-Methods

        /// <summary>
        /// Compute the delay before the next attempt.
        /// </summary>
        /// <param name="failedAttempts">Number of failed attempts so far (one or greater).</param>
        /// <returns>Delay.</returns>
        public TimeSpan GetDelay(int failedAttempts)
        {
            if (failedAttempts < 1 || _InitialDelayMs == 0) return TimeSpan.Zero;

            double delay = _InitialDelayMs * Math.Pow(_Multiplier, Math.Min(failedAttempts - 1, 62));
            delay = Math.Min(delay, Math.Max(_MaxDelayMs, _InitialDelayMs));

            if (_JitterRatio > 0)
            {
                if (_Random == null) _Random = new Random(Guid.NewGuid().GetHashCode());
                double jitter = ((_Random.NextDouble() * 2) - 1) * _JitterRatio;
                delay = delay * (1 + jitter);
            }

            return TimeSpan.FromMilliseconds(Math.Max(0, delay));
        }

        #endregion
    }

    /// <summary>
    /// Tamper-evident hash chaining.  Each event records the hash of the previous event so any deletion, insertion
    /// or modification downstream can be detected with <see cref="Integrity.AuditLogIntegrity"/>.
    /// </summary>
    public class IntegrityOptions
    {
        /// <summary>
        /// Enable hash chaining.  Default false.
        /// </summary>
        public bool Enabled { get; set; } = false;

        /// <summary>
        /// Optional secret key.  When set, hashes are HMAC-SHA-256 (forgery-resistant); otherwise plain SHA-256.
        /// </summary>
        public string Key { get; set; } = null;
    }
}
