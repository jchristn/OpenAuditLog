namespace OpenAuditLog.Storage
{
    using System;
    using System.Collections.Generic;
    using OpenAuditLog.Integrity;

    /// <summary>
    /// Persistence for pending entries, delivery history, dead letters and the integrity chain head.
    /// Implementations must be thread-safe.  <see cref="SqliteAuditLogStore"/> is the default; <see cref="InMemoryAuditLogStore"/>
    /// is provided for tests and non-durable scenarios.
    /// </summary>
    public interface IAuditLogStore : IDisposable
    {
        /// <summary>
        /// Create or migrate the schema.  Called once by <see cref="AuditLog"/> before use.
        /// </summary>
        void Initialize();

        /// <summary>
        /// Read the head of the integrity chain, or null if no chained event has been written.
        /// </summary>
        /// <returns>Chain state.</returns>
        ChainState GetChainHead();

        /// <summary>
        /// Atomically insert pending records (one per target) and, when supplied, advance the integrity chain head.
        /// </summary>
        /// <param name="records">Records; <see cref="AuditLogModel.Id"/> is assigned by the store.</param>
        /// <param name="chainHead">New chain head, or null.</param>
        void Insert(IReadOnlyList<AuditLogModel> records, ChainState chainHead);

        /// <summary>
        /// Read pending records for a target in delivery order (ascending <see cref="AuditLogModel.Id"/>).
        /// </summary>
        /// <param name="targetGuid">Target GUID.</param>
        /// <param name="max">Maximum records.</param>
        /// <param name="dueBy">When supplied, only records whose next attempt is due at or before this time.</param>
        /// <returns>Records.</returns>
        List<AuditLogModel> SelectPending(string targetGuid, int max, DateTime? dueBy);

        /// <summary>
        /// Persist the attempt count, next attempt time and last error of a pending record.
        /// </summary>
        /// <param name="record">Record.</param>
        void UpdateAttempt(AuditLogModel record);

        /// <summary>
        /// Remove a delivered record, optionally copying it to history, atomically.
        /// </summary>
        /// <param name="record">Record.</param>
        /// <param name="deliveredUtc">Delivery timestamp.</param>
        /// <param name="retainHistory">Copy to history.</param>
        void CompleteDelivery(AuditLogModel record, DateTime deliveredUtc, bool retainHistory);

        /// <summary>
        /// Remove a pending record that exhausted its attempts, optionally moving it to the dead-letter table, atomically.
        /// </summary>
        /// <param name="record">Record.</param>
        /// <param name="evictedUtc">Eviction timestamp.</param>
        /// <param name="deadLetter">Move to dead letters.</param>
        void Evict(AuditLogModel record, DateTime evictedUtc, bool deadLetter);

        /// <summary>
        /// Delete pending records for an event.
        /// </summary>
        /// <param name="guid">Event GUID.</param>
        /// <param name="targetGuid">Optional target GUID.</param>
        /// <returns>Records deleted.</returns>
        int DeletePending(string guid, string targetGuid);

        /// <summary>
        /// Delete every pending record for a target.
        /// </summary>
        /// <param name="targetGuid">Target GUID.</param>
        /// <returns>Records deleted.</returns>
        int DeletePendingForTarget(string targetGuid);

        /// <summary>
        /// Delete pending records whose target is not in the supplied set.
        /// </summary>
        /// <param name="knownTargetGuids">Registered target GUIDs.</param>
        /// <returns>Records deleted.</returns>
        int DeletePendingExcept(ICollection<string> knownTargetGuids);

        /// <summary>
        /// Count pending records.
        /// </summary>
        /// <param name="targetGuid">Optional target GUID.</param>
        /// <returns>Count.</returns>
        long CountPending(string targetGuid);

        /// <summary>
        /// List distinct target GUIDs that have pending records.
        /// </summary>
        /// <returns>Target GUIDs.</returns>
        List<string> GetPendingTargetGuids();

        /// <summary>
        /// Query delivery history.
        /// </summary>
        /// <param name="query">Query.</param>
        /// <returns>Records, newest first.</returns>
        List<AuditLogModel> QueryHistory(AuditLogQuery query);

        /// <summary>
        /// Delete history records delivered before a time.
        /// </summary>
        /// <param name="olderThanUtc">Cutoff.</param>
        /// <returns>Records deleted.</returns>
        int PurgeHistory(DateTime olderThanUtc);

        /// <summary>
        /// Query dead letters.
        /// </summary>
        /// <param name="query">Query.</param>
        /// <returns>Records, newest first.</returns>
        List<AuditLogModel> QueryDeadLetters(AuditLogQuery query);

        /// <summary>
        /// Count dead letters.
        /// </summary>
        /// <param name="targetGuid">Optional target GUID.</param>
        /// <returns>Count.</returns>
        long CountDeadLetters(string targetGuid);

        /// <summary>
        /// Move dead letters for an event back to pending with attempts reset, atomically.
        /// </summary>
        /// <param name="guid">Event GUID.</param>
        /// <param name="targetGuid">Optional target GUID.</param>
        /// <param name="maxAttempts">Maximum attempts for the requeued records.</param>
        /// <returns>Records requeued.</returns>
        int RequeueDeadLetters(string guid, string targetGuid, int maxAttempts);

        /// <summary>
        /// Delete dead letters.
        /// </summary>
        /// <param name="olderThanUtc">When supplied, only those evicted before this time; otherwise all.</param>
        /// <returns>Records deleted.</returns>
        int PurgeDeadLetters(DateTime? olderThanUtc);
    }
}
