namespace OpenAuditLog
{
    using System;

    /// <summary>
    /// Filters for history and dead-letter queries.  All filters are optional and combined with AND.
    /// </summary>
    public class AuditLogQuery
    {
        #region Public-Members

        /// <summary>
        /// Event GUID.
        /// </summary>
        public string GUID { get; set; } = null;

        /// <summary>
        /// Target GUID.
        /// </summary>
        public string TargetGUID { get; set; } = null;

        /// <summary>
        /// Event type (exact match, case-insensitive).
        /// </summary>
        public string Type { get; set; } = null;

        /// <summary>
        /// Event result.
        /// </summary>
        public EventResult? Result { get; set; } = null;

        /// <summary>
        /// Only events created at or after this time (UTC).
        /// </summary>
        public DateTime? CreatedAfterUtc { get; set; } = null;

        /// <summary>
        /// Only events created before this time (UTC).
        /// </summary>
        public DateTime? CreatedBeforeUtc { get; set; } = null;

        /// <summary>
        /// Only events whose serialized identity contains this text (case-insensitive).
        /// </summary>
        public string IdentityContains { get; set; } = null;

        /// <summary>
        /// Only events whose serialized metadata contains this text (case-insensitive).
        /// </summary>
        public string MetadataContains { get; set; } = null;

        /// <summary>
        /// Records to skip, for paging.
        /// </summary>
        public int Skip
        {
            get { return _Skip; }
            set
            {
                if (value < 0) throw new ArgumentException("Skip must be zero or greater.");
                _Skip = value;
            }
        }

        /// <summary>
        /// Maximum records to return.
        /// </summary>
        public int MaxResults
        {
            get { return _MaxResults; }
            set
            {
                if (value < 1 || value > 10000) throw new ArgumentException("MaxResults must be between 1 and 10000.");
                _MaxResults = value;
            }
        }

        #endregion

        #region Private-Members

        private int _Skip = 0;
        private int _MaxResults = 100;

        #endregion
    }
}
