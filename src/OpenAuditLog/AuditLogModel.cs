namespace OpenAuditLog
{
    using System;
    using System.Text.Json.Serialization;

    /// <summary>
    /// Persisted form of an audit log event for a single target.  Reference-typed fields are stored as JSON text.
    /// Used by <see cref="Storage.IAuditLogStore"/> implementations and returned by history and dead-letter queries.
    /// </summary>
    public class AuditLogModel
    {
        #region Public-Members

        /// <summary>
        /// Store-assigned row identifier.  Defines delivery order within a target.
        /// </summary>
        [JsonIgnore]
        public long Id { get; set; } = 0;

        /// <summary>
        /// Event GUID.
        /// </summary>
        public string GUID { get; set; } = Guid.NewGuid().ToString();

        /// <summary>
        /// Target GUID.
        /// </summary>
        public string TargetGUID { get; set; } = null;

        /// <summary>
        /// Identity, as JSON.
        /// </summary>
        public string Identity { get; set; } = null;

        /// <summary>
        /// Source, as JSON.
        /// </summary>
        public string Source { get; set; } = null;

        /// <summary>
        /// Target object, as JSON.
        /// </summary>
        public string Target { get; set; } = null;

        /// <summary>
        /// Resource, as JSON.
        /// </summary>
        public string Resource { get; set; } = null;

        /// <summary>
        /// Event type.
        /// </summary>
        public string Type { get; set; } = null;

        /// <summary>
        /// Event result.
        /// </summary>
        public EventResult Result { get; set; } = EventResult.Unknown;

        /// <summary>
        /// Content length.
        /// </summary>
        public long ContentLength { get; set; } = 0;

        /// <summary>
        /// Metadata, as JSON.
        /// </summary>
        public string Metadata { get; set; } = null;

        /// <summary>
        /// Number of failed delivery attempts so far.
        /// </summary>
        public int Attempts { get; set; } = 0;

        /// <summary>
        /// Maximum delivery attempts before the entry is evicted.
        /// </summary>
        public int MaxAttempts { get; set; } = 0;

        /// <summary>
        /// Creation timestamp, in UTC.
        /// </summary>
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// Earliest time the next delivery attempt may be made, in UTC.  Null means immediately.
        /// </summary>
        public DateTime? NextAttemptUtc { get; set; } = null;

        /// <summary>
        /// Description of the most recent delivery failure.
        /// </summary>
        public string LastError { get; set; } = null;

        /// <summary>
        /// Integrity chain sequence number.
        /// </summary>
        public long Sequence { get; set; } = 0;

        /// <summary>
        /// Integrity hash.
        /// </summary>
        public string Hash { get; set; } = null;

        /// <summary>
        /// Previous integrity hash in the chain.
        /// </summary>
        public string PreviousHash { get; set; } = null;

        /// <summary>
        /// When the entry was delivered, in UTC.  Populated for history records only.
        /// </summary>
        public DateTime? DeliveredUtc { get; set; } = null;

        /// <summary>
        /// When the entry was evicted, in UTC.  Populated for dead-letter records only.
        /// </summary>
        public DateTime? EvictedUtc { get; set; } = null;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        public AuditLogModel()
        {

        }

        /// <summary>
        /// Instantiate from an entry, serializing reference-typed fields to JSON.
        /// </summary>
        /// <param name="entry">Entry.</param>
        public AuditLogModel(AuditLogEntry entry)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            if (String.IsNullOrEmpty(entry.GUID)) entry.GUID = Guid.NewGuid().ToString();

            GUID = entry.GUID;
            TargetGUID = entry.TargetGUID;
            Identity = Common.SerializeJson(entry.Identity, false);
            Source = Common.SerializeJson(entry.Source, false);
            Target = Common.SerializeJson(entry.Target, false);
            Resource = Common.SerializeJson(entry.Resource, false);
            Type = entry.Type;
            Result = entry.Result;
            ContentLength = entry.ContentLength;
            Metadata = Common.SerializeJson(entry.Metadata, false);
            MaxAttempts = entry.MaxAttempts;
            CreatedUtc = Common.ToUtc(entry.CreatedUtc);
            Sequence = entry.Sequence;
            Hash = entry.Hash;
            PreviousHash = entry.PreviousHash;
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Convert to an entry.  JSON fields are deserialized to JSON DOM values.
        /// </summary>
        /// <returns>Entry.</returns>
        public AuditLogEntry ToAuditLogEntry()
        {
            AuditLogEntry ret = new AuditLogEntry();
            ret.GUID = GUID;
            ret.TargetGUID = TargetGUID;
            if (!String.IsNullOrEmpty(Identity)) ret.Identity = Common.DeserializeJson<object>(Identity);
            if (!String.IsNullOrEmpty(Source)) ret.Source = Common.DeserializeJson<object>(Source);
            if (!String.IsNullOrEmpty(Target)) ret.Target = Common.DeserializeJson<object>(Target);
            if (!String.IsNullOrEmpty(Resource)) ret.Resource = Common.DeserializeJson<object>(Resource);
            ret.Type = Type;
            ret.Result = Result;
            ret.ContentLength = ContentLength;
            if (!String.IsNullOrEmpty(Metadata)) ret.Metadata = Common.DeserializeJson<object>(Metadata);
            ret.MaxAttempts = MaxAttempts;
            ret.CreatedUtc = CreatedUtc;
            ret.Sequence = Sequence;
            ret.Hash = Hash;
            ret.PreviousHash = PreviousHash;
            return ret;
        }

        /// <summary>
        /// Create a shallow copy.
        /// </summary>
        /// <returns>Copy.</returns>
        public AuditLogModel Clone()
        {
            return (AuditLogModel)MemberwiseClone();
        }

        #endregion
    }
}
