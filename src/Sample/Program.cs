namespace Sample
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using OpenAuditLog;
    using OpenAuditLog.Formatting;
    using OpenAuditLog.Integrity;
    using OpenAuditLog.Redaction;
    using OpenAuditLog.Targets;

    /// <summary>
    /// End-to-end tour of OpenAuditLog: targets, retries, dead letters, history, redaction and integrity verification.
    /// Run with: dotnet run --project src/Sample -f net10.0
    /// </summary>
    public static class Program
    {
        public static async Task Main(string[] args)
        {
            string workDir = Path.Combine(Path.GetTempPath(), "openauditlog-sample");
            Directory.CreateDirectory(workDir);
            string dbFile = Path.Combine(workDir, "auditlog.db");

            AuditLogOptions options = new AuditLogOptions
            {
                DatabaseFilename = dbFile,
                IntervalMs = 1000,
                MaxAttempts = 3,
                RetainHistory = true,
                HistoryRetention = TimeSpan.FromDays(30),
                Redactor = new PropertyRedactor("password", "ssn").Redact
            };
            options.Retry.InitialDelayMs = 200;
            options.Integrity.Enabled = true;
            options.Integrity.Key = "replace-with-a-secret-from-your-vault";

            List<AuditLogEntry> received = new List<AuditLogEntry>();

            using (AuditLog log = new AuditLog(options))
            {
                log.Logger = Console.WriteLine;
                log.EntrySendFailure += (s, e) => Console.WriteLine("  ! " + e.Target.Name + " failed for " + e.Entry.GUID + ": " + e.Exception?.Message);
                log.EntryEvicted += (s, e) => Console.WriteLine("  x " + e.Entry.GUID + " dead-lettered for " + e.Target.Name);

                // An asynchronous target; stable GUIDs let pending entries resume after a restart.
                log.AddTarget(AuditLogTarget.FromAsync("console-guid", "console", async (entry, token) =>
                {
                    await Task.Yield();
                    Console.WriteLine("  > " + AuditLogFormatters.ToCef(entry));
                    lock (received) received.Add(entry);
                    return true;
                }));

                // A built-in target: JSON lines with rotation.
                log.AddTarget(new JsonFileTarget("jsonl", workDir, "audit", "jsonl-guid") { MaxFileBytes = 1024 * 1024, MaxFiles = 5 });

                // A custom target derived from AuditLogTarget.
                CountingTarget counter = new CountingTarget();
                log.AddTarget(counter);

                // A target that always fails, to demonstrate retries and dead-lettering.
                log.AddTarget(new AuditLogTarget("broken-guid", "broken", entry => false));

                log.AddEvent(new AuditLogEntry(
                    identity: new { User = "alice", Password = "hunter2" },
                    source: "10.0.0.15",
                    resource: "/orders/42",
                    eventType: "Read",
                    eventResult: EventResult.Success));

                log.AddEvent(new AuditLogEntry
                {
                    Identity = "bob",
                    Type = "Delete",
                    Result = EventResult.Denied,
                    Metadata = new Dictionary<string, object> { { "reason", "insufficient role" }, { "ssn", "123-45-6789" } }
                });

                // Wait until everything due has been delivered (the broken target backs off between attempts).
                for (int i = 0; i < 20 && log.GetPendingCount() > 0; i++)
                {
                    await log.FlushAsync().ConfigureAwait(false);
                    await Task.Delay(250).ConfigureAwait(false);
                }

                Console.WriteLine();
                Console.WriteLine("Counted:      " + counter.Count + " events");
                Console.WriteLine("Pending:      " + log.GetPendingCount());
                Console.WriteLine("Dead letters: " + log.GetDeadLetterCount());
                Console.WriteLine("History:      " + log.QueryHistory(new AuditLogQuery { Type = "Read" }).Count + " 'Read' deliveries");

                IntegrityVerificationResult verification;
                lock (received) verification = AuditLogIntegrity.Verify(received, options.Integrity.Key);
                Console.WriteLine("Integrity:    " + (verification.IsValid ? "valid" : "INVALID") + " (" + verification.EntriesChecked + " events)");

                // Once the downstream problem is fixed, requeue the dead letters.
                log.RemoveTarget("broken-guid", false);
                log.AddTarget(new AuditLogTarget("broken-guid", "broken", entry => true));
                foreach (string guid in log.GetDeadLetters().Select(d => d.GUID).Distinct())
                {
                    log.RequeueDeadLetter(guid);
                }

                await log.FlushAsync().ConfigureAwait(false);
                Console.WriteLine("After requeue, dead letters: " + log.GetDeadLetterCount() + ", pending: " + log.GetPendingCount());
                Console.WriteLine("JSON lines written to " + Path.Combine(workDir, "audit.jsonl"));
            }
        }
    }
}
