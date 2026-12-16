namespace OpenAuditLog.Storage
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using OpenAuditLog.Integrity;

    /// <summary>
    /// Non-durable, thread-safe in-memory store.  Pending events are lost when the process exits, so use it only for
    /// tests, development, or scenarios where durability is not required.
    /// </summary>
    public class InMemoryAuditLogStore : IAuditLogStore
    {
        #region Private-Members

        private readonly object _Lock = new object();
        private readonly List<AuditLogModel> _Pending = new List<AuditLogModel>();
        private readonly List<AuditLogModel> _History = new List<AuditLogModel>();
        private readonly List<AuditLogModel> _DeadLetters = new List<AuditLogModel>();
        private ChainState _ChainHead = null;
        private long _NextId = 1;

        #endregion

        #region Public-Methods

        /// <inheritdoc />
        public void Initialize()
        {
        }

        /// <inheritdoc />
        public ChainState GetChainHead()
        {
            lock (_Lock)
            {
                if (_ChainHead == null) return null;
                return new ChainState { Sequence = _ChainHead.Sequence, Hash = _ChainHead.Hash };
            }
        }

        /// <inheritdoc />
        public void Insert(IReadOnlyList<AuditLogModel> records, ChainState chainHead)
        {
            if (records == null) throw new ArgumentNullException(nameof(records));

            lock (_Lock)
            {
                foreach (AuditLogModel record in records)
                {
                    record.Id = _NextId++;
                    _Pending.Add(record.Clone());
                }

                if (chainHead != null) _ChainHead = new ChainState { Sequence = chainHead.Sequence, Hash = chainHead.Hash };
            }
        }

        /// <inheritdoc />
        public List<AuditLogModel> SelectPending(string targetGuid, int max, DateTime? dueBy)
        {
            if (String.IsNullOrEmpty(targetGuid)) throw new ArgumentNullException(nameof(targetGuid));
            if (max < 1) throw new ArgumentOutOfRangeException(nameof(max));

            lock (_Lock)
            {
                return _Pending
                    .Where(r => SameGuid(r.TargetGUID, targetGuid))
                    .Where(r => dueBy == null || r.NextAttemptUtc == null || r.NextAttemptUtc.Value <= dueBy.Value)
                    .OrderBy(r => r.Id)
                    .Take(max)
                    .Select(r => r.Clone())
                    .ToList();
            }
        }

        /// <inheritdoc />
        public void UpdateAttempt(AuditLogModel record)
        {
            if (record == null) throw new ArgumentNullException(nameof(record));

            lock (_Lock)
            {
                AuditLogModel existing = _Pending.FirstOrDefault(r => r.Id == record.Id);
                if (existing == null) return;
                existing.Attempts = record.Attempts;
                existing.NextAttemptUtc = record.NextAttemptUtc;
                existing.LastError = record.LastError;
            }
        }

        /// <inheritdoc />
        public void CompleteDelivery(AuditLogModel record, DateTime deliveredUtc, bool retainHistory)
        {
            if (record == null) throw new ArgumentNullException(nameof(record));

            lock (_Lock)
            {
                int removed = _Pending.RemoveAll(r => r.Id == record.Id);
                if (removed > 0 && retainHistory)
                {
                    AuditLogModel copy = record.Clone();
                    copy.Id = _NextId++;
                    copy.DeliveredUtc = deliveredUtc;
                    _History.Add(copy);
                }
            }
        }

        /// <inheritdoc />
        public void Evict(AuditLogModel record, DateTime evictedUtc, bool deadLetter)
        {
            if (record == null) throw new ArgumentNullException(nameof(record));

            lock (_Lock)
            {
                int removed = _Pending.RemoveAll(r => r.Id == record.Id);
                if (removed > 0 && deadLetter)
                {
                    AuditLogModel copy = record.Clone();
                    copy.Id = _NextId++;
                    copy.EvictedUtc = evictedUtc;
                    _DeadLetters.Add(copy);
                }
            }
        }

        /// <inheritdoc />
        public int DeletePending(string guid, string targetGuid)
        {
            if (String.IsNullOrEmpty(guid)) throw new ArgumentNullException(nameof(guid));

            lock (_Lock)
            {
                return _Pending.RemoveAll(r => SameGuid(r.GUID, guid) && (String.IsNullOrEmpty(targetGuid) || SameGuid(r.TargetGUID, targetGuid)));
            }
        }

        /// <inheritdoc />
        public int DeletePendingForTarget(string targetGuid)
        {
            if (String.IsNullOrEmpty(targetGuid)) throw new ArgumentNullException(nameof(targetGuid));

            lock (_Lock)
            {
                return _Pending.RemoveAll(r => SameGuid(r.TargetGUID, targetGuid));
            }
        }

        /// <inheritdoc />
        public int DeletePendingExcept(ICollection<string> knownTargetGuids)
        {
            if (knownTargetGuids == null) throw new ArgumentNullException(nameof(knownTargetGuids));

            lock (_Lock)
            {
                return _Pending.RemoveAll(r => !knownTargetGuids.Any(k => SameGuid(k, r.TargetGUID)));
            }
        }

        /// <inheritdoc />
        public long CountPending(string targetGuid)
        {
            lock (_Lock)
            {
                return _Pending.LongCount(r => String.IsNullOrEmpty(targetGuid) || SameGuid(r.TargetGUID, targetGuid));
            }
        }

        /// <inheritdoc />
        public List<string> GetPendingTargetGuids()
        {
            lock (_Lock)
            {
                return _Pending.Select(r => r.TargetGUID).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }
        }

        /// <inheritdoc />
        public List<AuditLogModel> QueryHistory(AuditLogQuery query)
        {
            lock (_Lock)
            {
                return Filter(_History, query);
            }
        }

        /// <inheritdoc />
        public int PurgeHistory(DateTime olderThanUtc)
        {
            lock (_Lock)
            {
                return _History.RemoveAll(r => r.DeliveredUtc != null && r.DeliveredUtc.Value < olderThanUtc);
            }
        }

        /// <inheritdoc />
        public List<AuditLogModel> QueryDeadLetters(AuditLogQuery query)
        {
            lock (_Lock)
            {
                return Filter(_DeadLetters, query);
            }
        }

        /// <inheritdoc />
        public long CountDeadLetters(string targetGuid)
        {
            lock (_Lock)
            {
                return _DeadLetters.LongCount(r => String.IsNullOrEmpty(targetGuid) || SameGuid(r.TargetGUID, targetGuid));
            }
        }

        /// <inheritdoc />
        public int RequeueDeadLetters(string guid, string targetGuid, int maxAttempts)
        {
            if (String.IsNullOrEmpty(guid)) throw new ArgumentNullException(nameof(guid));
            if (maxAttempts < 1) throw new ArgumentOutOfRangeException(nameof(maxAttempts));

            lock (_Lock)
            {
                List<AuditLogModel> matches = _DeadLetters
                    .Where(r => SameGuid(r.GUID, guid) && (String.IsNullOrEmpty(targetGuid) || SameGuid(r.TargetGUID, targetGuid)))
                    .OrderBy(r => r.Id)
                    .ToList();

                foreach (AuditLogModel match in matches)
                {
                    _DeadLetters.Remove(match);
                    AuditLogModel pending = match.Clone();
                    pending.Id = _NextId++;
                    pending.Attempts = 0;
                    pending.MaxAttempts = maxAttempts;
                    pending.NextAttemptUtc = null;
                    pending.EvictedUtc = null;
                    _Pending.Add(pending);
                }

                return matches.Count;
            }
        }

        /// <inheritdoc />
        public int PurgeDeadLetters(DateTime? olderThanUtc)
        {
            lock (_Lock)
            {
                if (olderThanUtc == null)
                {
                    int count = _DeadLetters.Count;
                    _DeadLetters.Clear();
                    return count;
                }

                return _DeadLetters.RemoveAll(r => r.EvictedUtc != null && r.EvictedUtc.Value < olderThanUtc.Value);
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
        }

        #endregion

        #region Private-Methods

        private static bool SameGuid(string a, string b)
        {
            return String.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        private static bool Contains(string haystack, string needle)
        {
            return haystack != null && haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static List<AuditLogModel> Filter(List<AuditLogModel> source, AuditLogQuery query)
        {
            if (query == null) query = new AuditLogQuery();

            IEnumerable<AuditLogModel> q = source;
            if (!String.IsNullOrEmpty(query.GUID)) q = q.Where(r => SameGuid(r.GUID, query.GUID));
            if (!String.IsNullOrEmpty(query.TargetGUID)) q = q.Where(r => SameGuid(r.TargetGUID, query.TargetGUID));
            if (!String.IsNullOrEmpty(query.Type)) q = q.Where(r => String.Equals(r.Type, query.Type, StringComparison.OrdinalIgnoreCase));
            if (query.Result != null) q = q.Where(r => r.Result == query.Result.Value);
            if (query.CreatedAfterUtc != null) q = q.Where(r => r.CreatedUtc >= query.CreatedAfterUtc.Value);
            if (query.CreatedBeforeUtc != null) q = q.Where(r => r.CreatedUtc < query.CreatedBeforeUtc.Value);
            if (!String.IsNullOrEmpty(query.IdentityContains)) q = q.Where(r => Contains(r.Identity, query.IdentityContains));
            if (!String.IsNullOrEmpty(query.MetadataContains)) q = q.Where(r => Contains(r.Metadata, query.MetadataContains));

            return q.OrderByDescending(r => r.Id).Skip(query.Skip).Take(query.MaxResults).Select(r => r.Clone()).ToList();
        }

        #endregion
    }
}
