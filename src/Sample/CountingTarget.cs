namespace Sample
{
    using System.Threading;
    using System.Threading.Tasks;
    using OpenAuditLog;

    /// <summary>
    /// Example of a custom target built by deriving from <see cref="AuditLogTarget"/>.
    /// </summary>
    public sealed class CountingTarget : AuditLogTarget
    {
        private int _Count = 0;

        /// <summary>
        /// Events received.
        /// </summary>
        public int Count
        {
            get { return Volatile.Read(ref _Count); }
        }

        /// <summary>
        /// Instantiate.
        /// </summary>
        public CountingTarget() : base("counting-guid", "counting")
        {
        }

        /// <inheritdoc />
        protected override bool CanDeliver
        {
            get { return true; }
        }

        /// <inheritdoc />
        protected override Task<bool> SendAsync(AuditLogEntry entry, CancellationToken token)
        {
            Interlocked.Increment(ref _Count);
            return Task.FromResult(true);
        }
    }
}
