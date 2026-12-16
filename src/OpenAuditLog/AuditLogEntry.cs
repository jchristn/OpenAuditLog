namespace OpenAuditLog
{
    using System;

    /// <summary>
    /// An audit log event.  Reference-typed fields (identity, source, target, resource, metadata) accept any
    /// JSON-serializable object; after persistence they are delivered to targets as JSON DOM values.
    /// </summary>
    public class AuditLogEntry
    {
        #region Public-Members

        /// <summary>
        /// Unique identifier for the event.  Shared by every per-target copy of the event.
        /// </summary>
        public string GUID { get; set; } = Guid.NewGuid().ToString();

        /// <summary>
        /// GUID of the target this copy of the event is being delivered to.  Populated by the emitter.
        /// </summary>
        public string TargetGUID { get; set; } = null;

        /// <summary>
        /// Who performed the action (user, service principal, API key, etc).
        /// </summary>
        public object Identity { get; set; } = null;

        /// <summary>
        /// Where the action originated (IP address, host, application, etc).
        /// </summary>
        public object Source { get; set; } = null;

        /// <summary>
        /// What the action was performed against.
        /// </summary>
        public object Target { get; set; } = null;

        /// <summary>
        /// The resource involved in the action.
        /// </summary>
        public object Resource { get; set; } = null;

        /// <summary>
        /// Event type, for example Login, Read, Write, Delete.
        /// </summary>
        public string Type { get; set; } = null;

        /// <summary>
        /// Outcome of the action.
        /// </summary>
        public EventResult Result { get; set; } = EventResult.Unknown;

        /// <summary>
        /// Length of any content involved in the action.
        /// </summary>
        public long ContentLength { get; set; } = 0;

        /// <summary>
        /// Arbitrary additional data.
        /// </summary>
        public object Metadata { get; set; } = null;

        /// <summary>
        /// Maximum delivery attempts per target.  Assigned by AddEvent.
        /// </summary>
        public int MaxAttempts { get; set; } = 0;

        /// <summary>
        /// Creation timestamp, in UTC.
        /// </summary>
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// Position of the event in the tamper-evident hash chain.  Zero when integrity chaining is disabled.
        /// </summary>
        public long Sequence { get; set; } = 0;

        /// <summary>
        /// Integrity hash of the event (SHA-256, or HMAC-SHA-256 when a key is configured).  Null when integrity chaining is disabled.
        /// </summary>
        public string Hash { get; set; } = null;

        /// <summary>
        /// Integrity hash of the previous event in the chain.  Null for the first event or when integrity chaining is disabled.
        /// </summary>
        public string PreviousHash { get; set; } = null;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        public AuditLogEntry()
        {

        }

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="identity">Identity.</param>
        /// <param name="source">Source.</param>
        /// <param name="target">Target.</param>
        /// <param name="resource">Resource.</param>
        /// <param name="metadata">Metadata.</param>
        /// <param name="eventType">Event type.</param>
        /// <param name="eventResult">Event result.</param>
        /// <param name="contentLength">Content length.</param>
        public AuditLogEntry(
            object identity = null,
            object source = null,
            object target = null,
            object resource = null,
            object metadata = null,
            string eventType = null,
            EventResult eventResult = EventResult.Unknown,
            long contentLength = 0)
        {
            Identity = identity;
            Source = source;
            Target = target;
            Resource = resource;
            Metadata = metadata;
            Type = eventType;
            Result = eventResult;
            ContentLength = contentLength;
        }

        #endregion
    }
}
