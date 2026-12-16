namespace OpenAuditLog.Telemetry
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Diagnostics.Metrics;

    /// <summary>
    /// Names of the metrics and traces OpenAuditLog emits.  Subscribe with OpenTelemetry using
    /// <c>.AddMeter(AuditLogTelemetry.MeterName)</c> and <c>.AddSource(AuditLogTelemetry.ActivitySourceName)</c>.
    /// </summary>
    public static class AuditLogTelemetry
    {
        #region Public-Members

        /// <summary>
        /// Meter name.
        /// </summary>
        public const string MeterName = "OpenAuditLog";

        /// <summary>
        /// Activity source name.
        /// </summary>
        public const string ActivitySourceName = "OpenAuditLog";

        /// <summary>
        /// Counter: events accepted by AddEvent.
        /// </summary>
        public const string EventsAdded = "openauditlog.events.added";

        /// <summary>
        /// Counter: successful deliveries, tagged by target.
        /// </summary>
        public const string DeliveriesSucceeded = "openauditlog.deliveries.succeeded";

        /// <summary>
        /// Counter: failed delivery attempts, tagged by target.
        /// </summary>
        public const string DeliveriesFailed = "openauditlog.deliveries.failed";

        /// <summary>
        /// Counter: entries evicted after exhausting their attempts, tagged by target.
        /// </summary>
        public const string EntriesEvicted = "openauditlog.entries.evicted";

        /// <summary>
        /// Histogram: delivery duration in milliseconds, tagged by target and outcome.
        /// </summary>
        public const string DeliveryDuration = "openauditlog.delivery.duration";

        /// <summary>
        /// Gauge: pending entries across all targets.
        /// </summary>
        public const string PendingEntries = "openauditlog.entries.pending";

        #endregion

        #region Internal-Members

        internal static readonly ActivitySource ActivitySource = new ActivitySource(ActivitySourceName, Version);

        internal static string Version
        {
            get { return typeof(AuditLogTelemetry).Assembly.GetName().Version?.ToString() ?? "0.0.0"; }
        }

        #endregion
    }

    /// <summary>
    /// Per-instance instruments.  Each <see cref="AuditLog"/> owns one so its pending-count gauge is released on dispose.
    /// </summary>
    internal sealed class AuditLogInstruments : IDisposable
    {
        #region Internal-Members

        internal Counter<long> EventsAdded { get; }

        internal Counter<long> DeliveriesSucceeded { get; }

        internal Counter<long> DeliveriesFailed { get; }

        internal Counter<long> EntriesEvicted { get; }

        internal Histogram<double> DeliveryDuration { get; }

        #endregion

        #region Private-Members

        private readonly Meter _Meter;

        #endregion

        #region Constructors-and-Factories

        internal AuditLogInstruments(Func<long> pendingCount)
        {
            _Meter = new Meter(AuditLogTelemetry.MeterName, AuditLogTelemetry.Version);
            EventsAdded = _Meter.CreateCounter<long>(AuditLogTelemetry.EventsAdded, "{event}", "Events accepted by AddEvent.");
            DeliveriesSucceeded = _Meter.CreateCounter<long>(AuditLogTelemetry.DeliveriesSucceeded, "{delivery}", "Successful deliveries.");
            DeliveriesFailed = _Meter.CreateCounter<long>(AuditLogTelemetry.DeliveriesFailed, "{delivery}", "Failed delivery attempts.");
            EntriesEvicted = _Meter.CreateCounter<long>(AuditLogTelemetry.EntriesEvicted, "{entry}", "Entries evicted after exhausting their attempts.");
            DeliveryDuration = _Meter.CreateHistogram<double>(AuditLogTelemetry.DeliveryDuration, "ms", "Delivery duration.");

            if (pendingCount != null)
            {
                _Meter.CreateObservableGauge(AuditLogTelemetry.PendingEntries, () => SafeCount(pendingCount), "{entry}", "Pending entries across all targets.");
            }
        }

        #endregion

        #region Internal-Methods

        internal static KeyValuePair<string, object> TargetTag(AuditLogTarget target)
        {
            return new KeyValuePair<string, object>("target", target.Name);
        }

        public void Dispose()
        {
            _Meter.Dispose();
        }

        #endregion

        #region Private-Methods

        private static long SafeCount(Func<long> pendingCount)
        {
            try
            {
                return pendingCount();
            }
            catch
            {
                return 0;
            }
        }

        #endregion
    }
}
