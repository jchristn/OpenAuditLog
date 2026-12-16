namespace OpenAuditLog
{
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Durable audit log: persists events and delivers them to registered targets.  Implemented by <see cref="AuditLog"/>;
    /// depend on this interface to mock the audit log in your own tests.
    /// </summary>
    public interface IAuditLog : IDisposable, IAsyncDisposable
    {
        /// <summary>
        /// Raised after each failed delivery attempt.
        /// </summary>
        event EventHandler<EntryEventArgs> EntrySendFailure;

        /// <summary>
        /// Raised when an entry exhausts its attempts and is removed from the pending queue (and dead-lettered, if enabled).
        /// </summary>
        event EventHandler<EntryEventArgs> EntryEvicted;

        /// <summary>
        /// Raised after an entry is delivered successfully.
        /// </summary>
        event EventHandler<EntryEventArgs> EntryDelivered;

        /// <summary>
        /// Snapshot of the registered targets.
        /// </summary>
        IReadOnlyList<AuditLogTarget> Targets { get; }

        /// <summary>
        /// Register a target.  Pending entries persisted for its GUID (for example, before a restart) resume delivery.
        /// </summary>
        /// <param name="target">Target.</param>
        void AddTarget(AuditLogTarget target);

        /// <summary>
        /// Check whether a target with the given name is registered.
        /// </summary>
        /// <param name="name">Name.</param>
        /// <returns>True if registered.</returns>
        bool TargetExistsByName(string name);

        /// <summary>
        /// Check whether a target with the given GUID is registered.
        /// </summary>
        /// <param name="guid">GUID.</param>
        /// <returns>True if registered.</returns>
        bool TargetExistsByGuid(string guid);

        /// <summary>
        /// Unregister a target.
        /// </summary>
        /// <param name="guid">Target GUID.</param>
        /// <param name="deletePending">True (default) to delete its pending entries; false to keep them for when it is registered again.</param>
        void RemoveTarget(string guid, bool deletePending = true);

        /// <summary>
        /// Persist an event for delivery.  Returns once the event is durably stored.
        /// </summary>
        /// <param name="entry">Entry.</param>
        /// <param name="targetGuids">Target GUIDs to deliver to; null means every registered target.  GUIDs that are not
        /// registered yet are allowed and are delivered once a target with that GUID is added.</param>
        /// <param name="maxAttempts">Maximum attempts per target; null uses the configured default.</param>
        /// <returns>Event GUID.</returns>
        /// <exception cref="InvalidOperationException">No targets are registered and none were specified.</exception>
        string AddEvent(AuditLogEntry entry, IEnumerable<string> targetGuids = null, int? maxAttempts = null);

        /// <summary>
        /// Remove pending copies of an event.
        /// </summary>
        /// <param name="guid">Event GUID.</param>
        /// <param name="targetGuid">Optional target GUID; null removes the event for every target.</param>
        void RemoveEvent(string guid, string targetGuid = null);

        /// <summary>
        /// Run a single delivery pass immediately.
        /// </summary>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Number of entries processed (delivered, failed or evicted).</returns>
        Task<int> ProcessPendingAsync(CancellationToken token = default);

        /// <summary>
        /// Run delivery passes until no entry is due for any registered target.  Entries waiting on a retry delay are not waited for.
        /// </summary>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Number of entries processed.</returns>
        Task<int> FlushAsync(CancellationToken token = default);

        /// <summary>
        /// Count pending entries.
        /// </summary>
        /// <param name="targetGuid">Optional target GUID.</param>
        /// <returns>Count.</returns>
        long GetPendingCount(string targetGuid = null);

        /// <summary>
        /// List target GUIDs that have pending entries but are not registered.
        /// </summary>
        /// <returns>Target GUIDs.</returns>
        List<string> GetOrphanedTargetGuids();

        /// <summary>
        /// Delete pending entries for targets that are not registered.
        /// </summary>
        /// <returns>Entries deleted.</returns>
        int PurgeOrphanedEntries();

        /// <summary>
        /// Query delivered entries.  Requires <see cref="AuditLogOptions.RetainHistory"/>.
        /// </summary>
        /// <param name="query">Query; null returns the most recent records.</param>
        /// <returns>Records, newest first.</returns>
        List<AuditLogModel> QueryHistory(AuditLogQuery query = null);

        /// <summary>
        /// Query dead letters.
        /// </summary>
        /// <param name="query">Query; null returns the most recent records.</param>
        /// <returns>Records, newest first.</returns>
        List<AuditLogModel> GetDeadLetters(AuditLogQuery query = null);

        /// <summary>
        /// Count dead letters.
        /// </summary>
        /// <param name="targetGuid">Optional target GUID.</param>
        /// <returns>Count.</returns>
        long GetDeadLetterCount(string targetGuid = null);

        /// <summary>
        /// Move dead-lettered copies of an event back to the pending queue with their attempts reset.
        /// </summary>
        /// <param name="guid">Event GUID.</param>
        /// <param name="targetGuid">Optional target GUID.</param>
        /// <param name="maxAttempts">Maximum attempts; null uses the configured default.</param>
        /// <returns>Entries requeued.</returns>
        int RequeueDeadLetter(string guid, string targetGuid = null, int? maxAttempts = null);

        /// <summary>
        /// Delete dead letters.
        /// </summary>
        /// <param name="olderThanUtc">Only those evicted before this time; null deletes all.</param>
        /// <returns>Entries deleted.</returns>
        int PurgeDeadLetters(DateTime? olderThanUtc = null);
    }
}
