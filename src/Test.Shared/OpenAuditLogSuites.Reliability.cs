namespace Test.Shared
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using OpenAuditLog;
    using OpenAuditLog.Integrity;
    using Touchstone.Core;

    /// <summary>
    /// Reliability suites: regressions, options, delivery semantics, dead letters, history and concurrency.
    /// </summary>
    public static partial class OpenAuditLogSuites
    {
        #region Regression

        private static TestSuiteDescriptor RegressionSuite()
        {
            string suiteId = "regression";
            return new TestSuiteDescriptor(
                suiteId,
                "Regression tests for v1.x defects",
                new List<TestCaseDescriptor>
                {
                    new TestCaseDescriptor(suiteId, "throwing_target_is_evicted_after_max_attempts", "A target that throws counts attempts and is evicted (previously retried forever)", async token =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog())
                        {
                            int failures = 0, evictions = 0;
                            m.Log.EntrySendFailure += (s, a) => Interlocked.Increment(ref failures);
                            m.Log.EntryEvicted += (s, a) => Interlocked.Increment(ref evictions);
                            m.Log.AddTarget(new AuditLogTarget("t-throw", "throws", e => throw new InvalidOperationException("boom")));
                            m.Log.AddEvent(new AuditLogEntry { Type = "Throws" }, null, 3);

                            for (int i = 0; i < 5; i++) await m.Log.ProcessPendingAsync(token).ConfigureAwait(false);

                            Assert(failures == 3, "Expected exactly 3 failed attempts, saw " + failures + ".");
                            Assert(evictions == 1, "Expected exactly one eviction, saw " + evictions + ".");
                            Assert(m.Log.GetPendingCount() == 0, "Entry should no longer be pending.");
                            List<AuditLogModel> dead = m.Log.GetDeadLetters();
                            Assert(dead.Count == 1, "Entry should be dead-lettered.");
                            Assert(dead[0].LastError.Contains("boom"), "Dead letter should record the last error.");
                            Assert(dead[0].Attempts == 3, "Dead letter should record the attempt count.");
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "add_event_empty_target_list_throws", "AddEvent rejects an explicit but empty target list", _ =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog())
                        {
                            m.Log.AddTarget(new AuditLogTarget("t", e => true));
                            AssertThrows<ArgumentException>(() => m.Log.AddEvent(new AuditLogEntry(), new List<string>()), "Empty list should throw.");
                            AssertThrows<ArgumentException>(() => m.Log.AddEvent(new AuditLogEntry(), new List<string> { "", null }), "List of blanks should throw.");
                            Assert(m.Log.GetPendingCount() == 0, "Nothing should be persisted.");
                        }
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "unregistered_target_entries_are_kept", "Entries for a target that is not registered are kept, not deleted (previous startup race)", async token =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog())
                        {
                            int delivered = 0;
                            m.Log.AddTarget(new AuditLogTarget("guid-a", "a", e => { Interlocked.Increment(ref delivered); return true; }));
                            m.Log.AddEvent(new AuditLogEntry(), new List<string> { "guid-a", "guid-later" });

                            await m.Log.FlushAsync(token).ConfigureAwait(false);

                            Assert(delivered == 1, "Registered target should receive the event.");
                            Assert(m.Log.GetPendingCount("guid-later") == 1, "Entry for the unregistered target must be kept.");
                            Assert(m.Log.GetOrphanedTargetGuids().SequenceEqual(new[] { "guid-later" }), "Orphaned target should be reported.");

                            int laterDelivered = 0;
                            m.Log.AddTarget(new AuditLogTarget("guid-later", "later", e => { Interlocked.Increment(ref laterDelivered); return true; }));
                            await m.Log.FlushAsync(token).ConfigureAwait(false);
                            Assert(laterDelivered == 1, "Entry should be delivered once its target registers.");
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "purge_orphaned_entries", "PurgeOrphanedEntries removes entries for unregistered targets only", _ =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog())
                        {
                            m.Log.AddTarget(new AuditLogTarget("guid-a", "a", e => true));
                            m.Log.AddEvent(new AuditLogEntry(), new List<string> { "guid-a", "ghost-1", "ghost-2" });

                            Assert(m.Log.PurgeOrphanedEntries() == 2, "Two orphaned entries should be purged.");
                            Assert(m.Log.GetPendingCount() == 1, "The registered target's entry should remain.");
                            Assert(m.Log.GetOrphanedTargetGuids().Count == 0, "No orphans should remain.");
                        }
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "dispose_waits_for_inflight_delivery", "Dispose waits for an in-flight delivery instead of closing the store underneath it", _ =>
                    {
                        TempAuditLog t = new TempAuditLog(10);
                        bool started = false, finished = false;
                        t.Log.AddTarget(new AuditLogTarget("slow", e =>
                        {
                            Volatile.Write(ref started, true);
                            Thread.Sleep(400);
                            Volatile.Write(ref finished, true);
                            return true;
                        }));
                        t.Log.AddEvent(new AuditLogEntry());

                        Assert(Wait.Until(() => Volatile.Read(ref started)), "Delivery should start.");
                        t.Dispose();
                        Assert(Volatile.Read(ref finished), "Dispose returned before the in-flight delivery finished.");
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "dispose_is_idempotent_and_blocks_further_use", "Dispose can be called twice and later calls throw ObjectDisposedException", _ =>
                    {
                        string path = TempDatabase.CreatePath();
                        try
                        {
                            AuditLog log = new AuditLog(TestOptions.Fast(path));
                            log.AddTarget(new AuditLogTarget("t", e => true));
                            log.Dispose();
                            log.Dispose();

                            AssertThrows<ObjectDisposedException>(() => log.AddEvent(new AuditLogEntry()), "AddEvent after dispose should throw.");
                            AssertThrows<ObjectDisposedException>(() => log.GetPendingCount(), "GetPendingCount after dispose should throw.");
                            AssertThrows<ObjectDisposedException>(() => log.ProcessPendingAsync().GetAwaiter().GetResult(), "ProcessPendingAsync after dispose should throw.");
                            AssertThrows<ObjectDisposedException>(() => log.Store.CountPending(null), "The owned store should be disposed.");
                        }
                        finally
                        {
                            TempDatabase.DeleteWithRetry(path);
                        }
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "dispose_async_releases_resources", "DisposeAsync stops the emitter and closes the store", async _ =>
                    {
                        string path = TempDatabase.CreatePath();
                        try
                        {
                            AuditLog log = new AuditLog(TestOptions.Fast(path));
                            await log.DisposeAsync().ConfigureAwait(false);
                            await log.DisposeAsync().ConfigureAwait(false);
                            AssertThrows<ObjectDisposedException>(() => log.Store.CountPending(null), "Store should be disposed.");

                            using (AuditLog reopened = new AuditLog(TestOptions.Fast(path)))
                            {
                                Assert(reopened.GetPendingCount() == 0, "Database should reopen cleanly.");
                            }
                        }
                        finally
                        {
                            TempDatabase.DeleteWithRetry(path);
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "handler_and_logger_exceptions_do_not_stop_emitter", "Exceptions thrown by event handlers or the logger do not stop delivery", _ =>
                    {
                        using (TempAuditLog t = new TempAuditLog(10))
                        {
                            int delivered = 0;
                            t.Log.Logger = msg => throw new InvalidOperationException("logger boom");
                            t.Log.EntryDelivered += (s, a) => { Interlocked.Increment(ref delivered); throw new InvalidOperationException("handler boom"); };
                            t.Log.AddTarget(new AuditLogTarget("t", e => true));
                            t.Log.AddEvent(new AuditLogEntry());
                            t.Log.AddEvent(new AuditLogEntry());
                            Assert(Wait.Until(() => Volatile.Read(ref delivered) >= 2), "Both events should be delivered despite throwing handlers.");
                        }
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "throwing_ilogger_does_not_stop_delivery", "A logging provider that throws cannot fault the emitter or lose attempt counts", _ =>
                    {
                        AuditLogOptions options = TestOptions.Fast();
                        options.MaxAttempts = 3;
                        using (AuditLog log = new AuditLog(options, new OpenAuditLog.Storage.InMemoryAuditLogStore(), new ThrowingLoggerFactory()))
                        {
                            log.AddTarget(new AuditLogTarget("failing", "failing", e => false));
                            log.AddEvent(new AuditLogEntry { Type = "Fails" });
                            Assert(Wait.Until(() => log.GetDeadLetterCount() == 1), "Failing entry should be dead-lettered after its attempts despite the logger throwing.");

                            int delivered = 0;
                            log.AddTarget(new AuditLogTarget("ok", "ok", e => { Interlocked.Increment(ref delivered); return true; }));
                            log.AddEvent(new AuditLogEntry { Type = "Later" }, new[] { "ok" });
                            Assert(Wait.Until(() => Volatile.Read(ref delivered) == 1), "The emitter should still be running.");
                        }
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "slow_target_does_not_delay_other_targets", "A slow delivery to one target does not hold up delivery to another", async token =>
                    {
                        using (TempAuditLog t = new TempAuditLog())
                        {
                            using (ManualResetEventSlim release = new ManualResetEventSlim(false))
                            {
                                t.Log.AddTarget(AuditLogTarget.FromAsync("slow", "slow", async (e, tk) => { await Task.Run(() => release.Wait(10000)).ConfigureAwait(false); return true; }));
                                int fast = 0;
                                t.Log.AddTarget(new AuditLogTarget("fast", "fast", e => { Interlocked.Increment(ref fast); return true; }));

                                t.Log.AddEvent(new AuditLogEntry { Type = "Both" });
                                await Task.Delay(200, token).ConfigureAwait(false);
                                t.Log.AddEvent(new AuditLogEntry { Type = "FastOnly" }, new[] { "fast" });

                                Stopwatch sw = Stopwatch.StartNew();
                                Assert(Wait.Until(() => Volatile.Read(ref fast) == 2, 3000), "Fast target should receive both events while the slow target is busy.");
                                Assert(sw.ElapsedMilliseconds < 3000, "Fast target was delayed by the slow target.");
                                release.Set();
                            }
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "timeout_applies_to_blocking_sync_target", "Timeout is enforced for a synchronous target that blocks, and counts as a failed attempt", async token =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog())
                        {
                            AuditLogTarget slow = new AuditLogTarget("blocking", "blocking", e => { Thread.Sleep(2000); return true; });
                            slow.Timeout = TimeSpan.FromMilliseconds(100);
                            m.Log.AddTarget(slow);
                            m.Log.AddEvent(new AuditLogEntry());

                            Stopwatch sw = Stopwatch.StartNew();
                            await m.Log.ProcessPendingAsync(token).ConfigureAwait(false);
                            Assert(sw.ElapsedMilliseconds < 1500, "Timeout was not enforced (" + sw.ElapsedMilliseconds + "ms).");
                            AuditLogModel record = m.Store.SelectPending("blocking", 10, null).Single();
                            Assert(record.Attempts == 1, "Timed-out delivery should count as a failed attempt.");
                            Assert(record.LastError.Contains("TimeoutException"), "Last error should record the timeout.");
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "abandoned_delivery_preserves_order", "A timed-out delivery that ignores cancellation is not overtaken by later entries", async token =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog())
                        {
                            ConcurrentQueue<string> received = new ConcurrentQueue<string>();
                            int calls = 0;
                            AuditLogTarget target = AuditLogTarget.FromAsync("ordered", "ordered", async (e, tk) =>
                            {
                                if (Interlocked.Increment(ref calls) == 1) await Task.Delay(600).ConfigureAwait(false);   // ignores cancellation
                                received.Enqueue(e.Type);
                                return true;
                            });
                            target.Timeout = TimeSpan.FromMilliseconds(100);
                            m.Log.AddTarget(target);
                            m.Log.AddEvent(new AuditLogEntry { Type = "e1" });
                            m.Log.AddEvent(new AuditLogEntry { Type = "e2" });

                            await m.Log.FlushAsync(token).ConfigureAwait(false);
                            Assert(target.HasAbandonedDelivery, "The timed-out delivery should be reported as still running.");
                            Assert(!received.Contains("e2"), "e2 must not be delivered while e1's first attempt is still running.");

                            Assert(Wait.Until(() => !target.HasAbandonedDelivery, 5000), "Abandoned delivery should finish.");
                            await m.Log.FlushAsync(token).ConfigureAwait(false);

                            List<string> order = received.ToList();
                            Assert(order.LastIndexOf("e1") < order.IndexOf("e2"), "Order violated: " + String.Join(",", order));
                            Assert(m.Log.GetPendingCount() == 0, "Everything should be delivered.");
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "dispose_waits_at_most_shutdown_timeout", "Dispose waits for a stuck delivery for no more than ShutdownTimeoutMs in total", async token =>
                    {
                        AuditLogOptions options = TestOptions.Fast();
                        options.ShutdownTimeoutMs = 500;
                        AuditLog log = new AuditLog(options, new OpenAuditLog.Storage.InMemoryAuditLogStore());
                        using (ManualResetEventSlim started = new ManualResetEventSlim(false))
                        {
                            log.AddTarget(new AuditLogTarget("stuck", "stuck", e => { started.Set(); Thread.Sleep(3000); return true; }));
                            log.AddEvent(new AuditLogEntry());
                            Assert(started.Wait(5000), "Delivery should start.");

                            Stopwatch sw = Stopwatch.StartNew();
                            log.Dispose();
                            Assert(sw.ElapsedMilliseconds < 1300, "Dispose took " + sw.ElapsedMilliseconds + "ms with a 500ms timeout.");
                        }
                        await Task.Delay(0, token).ConfigureAwait(false);
                    }),
                    new TestCaseDescriptor(suiteId, "removed_entry_is_not_resurrected", "An entry removed during its final failed delivery does not reappear as a dead letter", async token =>
                    {
                        foreach (bool sqlite in new[] { false, true })
                        {
                            using (TempAuditLog t = new TempAuditLog(configure: o => { o.StartEmitter = false; o.Retry.InitialDelayMs = 0; }))
                            using (ManualAuditLog m = new ManualAuditLog())
                            {
                                AuditLog log = sqlite ? t.Log : m.Log;
                                string guid = null;
                                log.AddTarget(new AuditLogTarget("t", "t", e => { log.RemoveEvent(guid); return false; }));
                                guid = log.AddEvent(new AuditLogEntry(), null, 1);

                                await log.ProcessPendingAsync(token).ConfigureAwait(false);

                                Assert(log.GetPendingCount() == 0, "Entry should be gone (" + (sqlite ? "sqlite" : "memory") + ").");
                                Assert(log.GetDeadLetterCount() == 0, "Removed entry must not be dead-lettered (" + (sqlite ? "sqlite" : "memory") + ").");
                            }
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "shutdown_failure_is_not_counted", "A target that returns false because shutdown cancelled it does not use up an attempt", async token =>
                    {
                        OpenAuditLog.Storage.InMemoryAuditLogStore store = new OpenAuditLog.Storage.InMemoryAuditLogStore();
                        AuditLog log = new AuditLog(TestOptions.Fast(), store);
                        using (ManualResetEventSlim started = new ManualResetEventSlim(false))
                        {
                            log.AddTarget(AuditLogTarget.FromAsync("t", "t", async (e, tk) =>
                            {
                                started.Set();
                                try { await Task.Delay(Timeout.Infinite, tk).ConfigureAwait(false); }
                                catch (OperationCanceledException) { }
                                return false;
                            }));
                            log.AddEvent(new AuditLogEntry());
                            Assert(started.Wait(5000), "Delivery should start.");
                            await log.DisposeAsync().ConfigureAwait(false);
                        }

                        AuditLogModel record = store.SelectPending("t", 10, null).Single();
                        Assert(record.Attempts == 0, "Cancelled delivery should not count as an attempt, saw " + record.Attempts + ".");
                    }),
                    new TestCaseDescriptor(suiteId, "user_supplied_store_is_not_disposed", "A store supplied by the caller is left open when the AuditLog is disposed", _ =>
                    {
                        OpenAuditLog.Storage.InMemoryAuditLogStore store = new OpenAuditLog.Storage.InMemoryAuditLogStore();
                        AuditLog log = new AuditLog(TestOptions.Manual(), store);
                        log.AddTarget(new AuditLogTarget("t", e => true));
                        log.AddEvent(new AuditLogEntry());
                        log.Dispose();
                        Assert(store.CountPending(null) == 1, "Caller-owned store should remain usable.");
                        return Task.CompletedTask;
                    })
                });
        }

        #endregion

        #region Options

        private static TestSuiteDescriptor OptionsSuite()
        {
            string suiteId = "options";
            return new TestSuiteDescriptor(
                suiteId,
                "AuditLogOptions, RetryPolicy and constructor validation",
                new List<TestCaseDescriptor>
                {
                    new TestCaseDescriptor(suiteId, "defaults", "Options have documented defaults", _ =>
                    {
                        AuditLogOptions o = new AuditLogOptions();
                        Assert(o.DatabaseFilename == "auditlog.db", "DatabaseFilename default.");
                        Assert(o.IntervalMs == 5000 && o.BatchSize == 100 && o.MaxAttempts == 5, "Numeric defaults.");
                        Assert(o.PreserveOrder && o.EnableDeadLetter && o.StartEmitter, "Boolean defaults (true).");
                        Assert(!o.RetainHistory && !o.Integrity.Enabled, "Boolean defaults (false).");
                        Assert(o.HistoryRetention == null && o.DeadLetterRetention == null, "Retention defaults.");
                        Assert(o.ShutdownTimeoutMs == 30000, "ShutdownTimeoutMs default.");
                        Assert(o.Redactor == null, "Redactor default.");
                        Assert(o.UtcNow().Kind == DateTimeKind.Utc, "Clock returns UTC.");
                        Assert(o.Retry.InitialDelayMs == 1000 && o.Retry.MaxDelayMs == 300000 && o.Retry.Multiplier == 2.0 && o.Retry.JitterRatio == 0.2, "Retry defaults.");
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "validation", "Options reject out-of-range values", _ =>
                    {
                        AuditLogOptions o = new AuditLogOptions();
                        AssertThrows<ArgumentException>(() => o.IntervalMs = 0, "IntervalMs.");
                        AssertThrows<ArgumentException>(() => o.BatchSize = 0, "BatchSize.");
                        AssertThrows<ArgumentException>(() => o.MaxAttempts = 0, "MaxAttempts.");
                        AssertThrows<ArgumentException>(() => o.ShutdownTimeoutMs = -1, "ShutdownTimeoutMs.");
                        AssertThrows<ArgumentException>(() => o.Retry.InitialDelayMs = -1, "InitialDelayMs.");
                        AssertThrows<ArgumentException>(() => o.Retry.MaxDelayMs = -1, "MaxDelayMs.");
                        AssertThrows<ArgumentException>(() => o.Retry.Multiplier = 0.5, "Multiplier.");
                        AssertThrows<ArgumentException>(() => o.Retry.JitterRatio = 1.5, "JitterRatio high.");
                        AssertThrows<ArgumentException>(() => o.Retry.JitterRatio = -0.1, "JitterRatio low.");
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "retry_delay_math", "RetryPolicy grows exponentially, caps at the maximum and honors zero", _ =>
                    {
                        RetryPolicy p = new RetryPolicy { InitialDelayMs = 100, MaxDelayMs = 1000, Multiplier = 2, JitterRatio = 0 };
                        Assert(p.GetDelay(0) == TimeSpan.Zero, "Zero attempts means no delay.");
                        Assert(p.GetDelay(1).TotalMilliseconds == 100, "First delay.");
                        Assert(p.GetDelay(2).TotalMilliseconds == 200, "Second delay.");
                        Assert(p.GetDelay(4).TotalMilliseconds == 800, "Fourth delay.");
                        Assert(p.GetDelay(5).TotalMilliseconds == 1000, "Capped delay.");
                        Assert(p.GetDelay(500).TotalMilliseconds == 1000, "Huge attempt counts stay capped.");
                        Assert(new RetryPolicy { InitialDelayMs = 0 }.GetDelay(3) == TimeSpan.Zero, "Zero initial delay disables backoff.");

                        RetryPolicy j = new RetryPolicy { InitialDelayMs = 1000, MaxDelayMs = 1000, JitterRatio = 0.5 };
                        for (int i = 0; i < 200; i++)
                        {
                            double ms = j.GetDelay(1).TotalMilliseconds;
                            Assert(ms >= 500 && ms <= 1500, "Jitter out of bounds: " + ms);
                        }
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "constructor_validation", "AuditLog constructors validate their arguments", _ =>
                    {
                        AssertThrows<ArgumentNullException>(() => new AuditLog((AuditLogOptions)null), "Null options.");
                        AssertThrows<ArgumentException>(() => new AuditLog(new AuditLogOptions { DatabaseFilename = null }), "Missing filename with no store.");
                        AssertThrows<ArgumentNullException>(() => new OpenAuditLog.Storage.SqliteAuditLogStore(""), "Empty store filename.");
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "store_initialization_failure_propagates", "A database that cannot be opened fails construction", _ =>
                    {
                        using (TempDirectory dir = new TempDirectory())
                        {
                            System.IO.Directory.CreateDirectory(dir.Path);
                            AssertThrows<Exception>(() => new AuditLog(new AuditLogOptions { DatabaseFilename = dir.Path, StartEmitter = false }), "Opening a directory as a database should fail.");
                        }
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "properties_proxy_options", "AuditLog convenience properties read and write the options", _ =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog())
                        {
                            m.Log.IntervalMs = 123;
                            m.Log.BatchSize = 7;
                            m.Log.MaxAttempts = 9;
                            Assert(m.Log.Options.IntervalMs == 123 && m.Log.Options.BatchSize == 7 && m.Log.Options.MaxAttempts == 9, "Properties should write through to options.");
                            Assert(ReferenceEquals(m.Log.Store, m.Store), "Store property should expose the store.");
                        }
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "null_nested_options_are_defaulted", "Null Retry, Integrity and clock options are replaced with defaults", _ =>
                    {
                        AuditLogOptions o = TestOptions.Manual();
                        o.Retry = null;
                        o.Integrity = null;
                        o.UtcNow = null;
                        using (AuditLog log = new AuditLog(o, new OpenAuditLog.Storage.InMemoryAuditLogStore()))
                        {
                            Assert(log.Options.Retry != null && log.Options.Integrity != null && log.Options.UtcNow != null, "Nested options should be defaulted.");
                        }
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "query_validation", "AuditLogQuery validates paging", _ =>
                    {
                        AuditLogQuery q = new AuditLogQuery();
                        Assert(q.Skip == 0 && q.MaxResults == 100, "Query defaults.");
                        AssertThrows<ArgumentException>(() => q.Skip = -1, "Negative skip.");
                        AssertThrows<ArgumentException>(() => q.MaxResults = 0, "Zero max.");
                        AssertThrows<ArgumentException>(() => q.MaxResults = 10001, "Too-large max.");
                        return Task.CompletedTask;
                    })
                });
        }

        #endregion

        #region Delivery

        private static TestSuiteDescriptor DeliverySuite()
        {
            string suiteId = "delivery";
            return new TestSuiteDescriptor(
                suiteId,
                "Delivery semantics: async targets, timeouts, ordering, backoff and parallelism",
                new List<TestCaseDescriptor>
                {
                    new TestCaseDescriptor(suiteId, "async_target_delivers", "An async target created with FromAsync receives events", async token =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog())
                        {
                            ConcurrentQueue<string> got = new ConcurrentQueue<string>();
                            m.Log.AddTarget(AuditLogTarget.FromAsync("async", async (e, ct) =>
                            {
                                await Task.Yield();
                                got.Enqueue(e.Type);
                                return true;
                            }));
                            m.Log.AddEvent(new AuditLogEntry { Type = "AsyncEvent" });
                            await m.Log.FlushAsync(token).ConfigureAwait(false);
                            Assert(got.SequenceEqual(new[] { "AsyncEvent" }), "Async target should receive the event.");
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "async_target_validation", "FromAsync and DeliverAsync validate arguments", async _ =>
                    {
                        AssertThrows<ArgumentNullException>(() => AuditLogTarget.FromAsync("n", null), "Null action.");
                        AssertThrows<ArgumentNullException>(() => AuditLogTarget.FromAsync(null, "n", (e, ct) => Task.FromResult(true)), "Null GUID.");
                        AssertThrows<ArgumentNullException>(() => AuditLogTarget.FromAsync("g", null, (e, ct) => Task.FromResult(true)), "Null name.");

                        AuditLogTarget t = AuditLogTarget.FromAsync("g", "n", (e, ct) => Task.FromResult(true));
                        Assert(t.GUID == "g" && t.Name == "n", "FromAsync should set GUID and name.");
                        Assert(t.ToString() == "n (g)", "ToString format.");
                        bool threw = false;
                        try { await t.DeliverAsync(null).ConfigureAwait(false); } catch (ArgumentNullException) { threw = true; }
                        Assert(threw, "DeliverAsync(null) should throw.");

                        AuditLogTarget empty = new AuditLogTarget("n", e => true);
                        empty.Action = null;
                        threw = false;
                        try { await empty.DeliverAsync(new AuditLogEntry()).ConfigureAwait(false); } catch (InvalidOperationException) { threw = true; }
                        Assert(threw, "A target with no delivery function should throw.");
                    }),
                    new TestCaseDescriptor(suiteId, "async_action_takes_precedence", "When both Action and AsyncAction are set, AsyncAction is used", async token =>
                    {
                        int sync = 0, async = 0;
                        AuditLogTarget t = new AuditLogTarget("both", e => { sync++; return true; });
                        t.AsyncAction = (e, ct) => { async++; return Task.FromResult(true); };
                        await t.DeliverAsync(new AuditLogEntry(), token).ConfigureAwait(false);
                        Assert(async == 1 && sync == 0, "AsyncAction should take precedence.");
                    }),
                    new TestCaseDescriptor(suiteId, "target_timeout_counts_as_failure", "A delivery exceeding the target timeout is cancelled and counted as a failure", async token =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog())
                        {
                            Exception seen = null;
                            m.Log.EntrySendFailure += (s, a) => seen = a.Exception;
                            AuditLogTarget slow = AuditLogTarget.FromAsync("slow", async (e, ct) => { await Task.Delay(10000, ct).ConfigureAwait(false); return true; });
                            slow.Timeout = TimeSpan.FromMilliseconds(50);
                            m.Log.AddTarget(slow);
                            m.Log.AddEvent(new AuditLogEntry(), null, 5);

                            Stopwatch sw = Stopwatch.StartNew();
                            await m.Log.ProcessPendingAsync(token).ConfigureAwait(false);
                            Assert(sw.ElapsedMilliseconds < 5000, "Timeout should cut the delivery short.");
                            Assert(seen is TimeoutException, "Failure should carry a TimeoutException, saw " + (seen?.GetType().Name ?? "null") + ".");
                            Assert(m.Log.GetPendingCount() == 1, "Entry should remain pending for retry.");
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "target_timeout_ignored_token", "A timeout still fires when the target ignores its cancellation token", async token =>
                    {
                        AuditLogTarget stubborn = AuditLogTarget.FromAsync("stubborn", async (e, ct) => { await Task.Delay(1500).ConfigureAwait(false); return true; });
                        stubborn.Timeout = TimeSpan.FromMilliseconds(50);
                        Stopwatch sw = Stopwatch.StartNew();
                        bool timedOut = false;
                        try { await stubborn.DeliverAsync(new AuditLogEntry(), token).ConfigureAwait(false); } catch (TimeoutException) { timedOut = true; }
                        Assert(timedOut && sw.ElapsedMilliseconds < 1000, "Timeout should fire without waiting for the target.");

                        AuditLogTarget quick = AuditLogTarget.FromAsync("quick", (e, ct) => Task.FromResult(true));
                        quick.Timeout = TimeSpan.FromSeconds(5);
                        Assert(await quick.DeliverAsync(new AuditLogEntry(), token).ConfigureAwait(false), "A fast delivery within the timeout succeeds.");
                    }),
                    new TestCaseDescriptor(suiteId, "target_timeout_validation", "Timeout rejects zero and negative values", _ =>
                    {
                        AuditLogTarget t = new AuditLogTarget("t", e => true);
                        AssertThrows<ArgumentOutOfRangeException>(() => t.Timeout = TimeSpan.Zero, "Zero timeout.");
                        AssertThrows<ArgumentOutOfRangeException>(() => t.Timeout = TimeSpan.FromSeconds(-1), "Negative timeout.");
                        t.Timeout = null;
                        Assert(t.Timeout == null, "Null clears the timeout.");
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "preserves_order_per_target", "Entries are delivered to a target in the order they were added", async token =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog(o => o.BatchSize = 7))
                        {
                            ConcurrentQueue<string> got = new ConcurrentQueue<string>();
                            m.Log.AddTarget(new AuditLogTarget("ordered", e => { got.Enqueue(e.Type); return true; }));
                            List<string> expected = Enumerable.Range(0, 30).Select(i => "E" + i).ToList();
                            foreach (string type in expected) m.Log.AddEvent(new AuditLogEntry { Type = type });

                            await m.Log.FlushAsync(token).ConfigureAwait(false);
                            Assert(got.SequenceEqual(expected), "Delivery order should match insertion order.");
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "failed_entry_blocks_later_entries_when_ordered", "With PreserveOrder a failed entry blocks later entries until its retry succeeds", async token =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog(o => o.Retry.InitialDelayMs = 60000))
                        {
                            ConcurrentQueue<string> got = new ConcurrentQueue<string>();
                            int calls = 0;
                            m.Log.AddTarget(new AuditLogTarget("flaky", e =>
                            {
                                if (Interlocked.Increment(ref calls) == 1) return false;
                                got.Enqueue(e.Type);
                                return true;
                            }));
                            m.Log.AddEvent(new AuditLogEntry { Type = "first" });
                            m.Log.AddEvent(new AuditLogEntry { Type = "second" });

                            await m.Log.FlushAsync(token).ConfigureAwait(false);
                            Assert(got.Count == 0, "Second entry must not overtake the failed first entry.");

                            m.Clock.Advance(TimeSpan.FromMinutes(2));
                            await m.Log.FlushAsync(token).ConfigureAwait(false);
                            Assert(got.SequenceEqual(new[] { "first", "second" }), "Both should be delivered in order after the retry delay.");
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "later_entries_proceed_when_unordered", "With PreserveOrder disabled later entries are delivered while a failed entry waits", async token =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog(o => { o.Retry.InitialDelayMs = 60000; o.PreserveOrder = false; }))
                        {
                            ConcurrentQueue<string> got = new ConcurrentQueue<string>();
                            m.Log.AddTarget(new AuditLogTarget("flaky", e =>
                            {
                                if (e.Type == "first" && got.IsEmpty) return false;
                                got.Enqueue(e.Type);
                                return true;
                            }));
                            m.Log.AddEvent(new AuditLogEntry { Type = "first" });
                            m.Log.AddEvent(new AuditLogEntry { Type = "second" });

                            await m.Log.FlushAsync(token).ConfigureAwait(false);
                            Assert(got.SequenceEqual(new[] { "second" }), "Second entry should be delivered while the first waits.");
                            Assert(m.Log.GetPendingCount() == 1, "First entry should still be pending.");

                            m.Clock.Advance(TimeSpan.FromMinutes(2));
                            await m.Log.FlushAsync(token).ConfigureAwait(false);
                            Assert(got.SequenceEqual(new[] { "second", "first" }), "First entry should be delivered after its delay.");
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "backoff_schedules_next_attempt", "A failed attempt is not retried until its backoff delay has elapsed", async token =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog(o => { o.Retry.InitialDelayMs = 1000; o.Retry.Multiplier = 2; o.Retry.MaxDelayMs = 60000; }))
                        {
                            int attempts = 0;
                            m.Log.AddTarget(new AuditLogTarget("fails", e => { Interlocked.Increment(ref attempts); return false; }));
                            m.Log.AddEvent(new AuditLogEntry(), null, 10);

                            await m.Log.ProcessPendingAsync(token).ConfigureAwait(false);
                            AuditLogModel pending = m.Store.SelectPending(m.Log.Targets[0].GUID, 10, null).Single();
                            Assert(pending.Attempts == 1, "Attempt count should be persisted.");
                            Assert(pending.NextAttemptUtc == m.Clock.UtcNow.AddSeconds(1), "First retry should be scheduled one second out.");
                            Assert(pending.LastError == "Target reported failure.", "Last error should be recorded.");

                            await m.Log.ProcessPendingAsync(token).ConfigureAwait(false);
                            Assert(attempts == 1, "No retry before the delay elapses.");

                            m.Clock.Advance(TimeSpan.FromSeconds(1));
                            await m.Log.ProcessPendingAsync(token).ConfigureAwait(false);
                            Assert(attempts == 2, "Retry once the delay elapses.");
                            pending = m.Store.SelectPending(m.Log.Targets[0].GUID, 10, null).Single();
                            Assert(pending.NextAttemptUtc == m.Clock.UtcNow.AddSeconds(2), "Second retry should back off to two seconds.");
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "targets_are_delivered_in_parallel", "A slow target does not delay delivery to other targets", async token =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog())
                        {
                            Stopwatch sw = Stopwatch.StartNew();
                            long fastDoneAt = -1;
                            m.Log.AddTarget(AuditLogTarget.FromAsync("slow", async (e, ct) => { await Task.Delay(800, ct).ConfigureAwait(false); return true; }));
                            m.Log.AddTarget(AuditLogTarget.FromAsync("fast", (e, ct) => { Interlocked.CompareExchange(ref fastDoneAt, sw.ElapsedMilliseconds, -1); return Task.FromResult(true); }));
                            m.Log.AddTarget(AuditLogTarget.FromAsync("slow2", async (e, ct) => { await Task.Delay(800, ct).ConfigureAwait(false); return true; }));
                            m.Log.AddEvent(new AuditLogEntry());

                            await m.Log.ProcessPendingAsync(token).ConfigureAwait(false);
                            Assert(Interlocked.Read(ref fastDoneAt) >= 0 && Interlocked.Read(ref fastDoneAt) < 600, "Fast target waited on the slow target (" + fastDoneAt + "ms).");
                            Assert(sw.ElapsedMilliseconds < 1500, "Slow targets should run concurrently (" + sw.ElapsedMilliseconds + "ms).");
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "entry_delivered_event", "EntryDelivered is raised with the entry and target", async token =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog())
                        {
                            EntryEventArgs args = null;
                            m.Log.EntryDelivered += (s, a) => args = a;
                            AuditLogTarget target = new AuditLogTarget("t", e => true);
                            m.Log.AddTarget(target);
                            string guid = m.Log.AddEvent(new AuditLogEntry { Type = "X" });
                            await m.Log.FlushAsync(token).ConfigureAwait(false);
                            Assert(args != null && args.Entry.GUID == guid && ReferenceEquals(args.Target, target), "EntryDelivered should carry entry and target.");
                            Assert(args.Entry.TargetGUID == target.GUID, "Delivered entry should carry its target GUID.");
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "evicted_event_carries_target", "EntryEvicted carries the target that gave up", async token =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog())
                        {
                            EntryEventArgs args = null;
                            m.Log.EntryEvicted += (s, a) => args = a;
                            AuditLogTarget target = new AuditLogTarget("t", e => false);
                            m.Log.AddTarget(target);
                            m.Log.AddEvent(new AuditLogEntry(), null, 1);
                            await m.Log.FlushAsync(token).ConfigureAwait(false);
                            Assert(args != null && ReferenceEquals(args.Target, target), "EntryEvicted should carry the target.");
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "flush_drains_multiple_batches", "FlushAsync delivers every due entry across several batches", async token =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog(o => o.BatchSize = 10))
                        {
                            int delivered = 0;
                            m.Log.AddTarget(new AuditLogTarget("t", e => { Interlocked.Increment(ref delivered); return true; }));
                            for (int i = 0; i < 55; i++) m.Log.AddEvent(new AuditLogEntry());

                            int processed = await m.Log.FlushAsync(token).ConfigureAwait(false);
                            Assert(processed == 55 && delivered == 55, "Expected 55 deliveries, saw " + delivered + ".");
                            Assert(await m.Log.FlushAsync(token).ConfigureAwait(false) == 0, "A second flush has nothing to do.");
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "process_with_no_targets_is_noop", "ProcessPendingAsync with no targets processes nothing", async token =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog())
                        {
                            Assert(await m.Log.ProcessPendingAsync(token).ConfigureAwait(false) == 0, "Nothing to process.");
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "add_event_wakes_emitter", "AddEvent wakes the emitter instead of waiting for the interval", _ =>
                    {
                        using (TempAuditLog t = new TempAuditLog(600000))
                        {
                            int delivered = 0;
                            t.Log.AddTarget(new AuditLogTarget("t", e => { Interlocked.Increment(ref delivered); return true; }));
                            Thread.Sleep(100);
                            t.Log.AddEvent(new AuditLogEntry());
                            Assert(Wait.Until(() => Volatile.Read(ref delivered) == 1, 5000), "Event should be delivered without waiting for the 10 minute interval.");
                        }
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "backlog_drains_without_waiting", "A backlog larger than the batch size drains without waiting for the interval", _ =>
                    {
                        using (TempAuditLog t = new TempAuditLog(600000, o => o.BatchSize = 5))
                        {
                            int delivered = 0;
                            for (int i = 0; i < 23; i++) t.Log.AddEvent(new AuditLogEntry(), new List<string> { "later" });
                            t.Log.AddTarget(new AuditLogTarget("later", "later", e => { Interlocked.Increment(ref delivered); return true; }));
                            Assert(Wait.Until(() => Volatile.Read(ref delivered) == 23, 10000), "Backlog should drain, delivered " + delivered + ".");
                        }
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "remove_target_can_keep_pending", "RemoveTarget with deletePending=false keeps entries for re-registration", _ =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog())
                        {
                            m.Log.AddTarget(new AuditLogTarget("g", "n", e => true));
                            m.Log.AddEvent(new AuditLogEntry());
                            m.Log.RemoveTarget("g", false);
                            Assert(!m.Log.TargetExistsByGuid("g"), "Target should be removed.");
                            Assert(m.Log.GetPendingCount("g") == 1, "Pending entry should be kept.");
                            m.Log.RemoveTarget("unknown");
                        }
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "targets_snapshot_and_guid_case", "Targets returns a snapshot and GUID lookups are case-insensitive", _ =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog())
                        {
                            m.Log.AddTarget(new AuditLogTarget("ABC-1", "one", e => true));
                            IReadOnlyList<AuditLogTarget> snapshot = m.Log.Targets;
                            m.Log.AddTarget(new AuditLogTarget("two", e => true));
                            Assert(snapshot.Count == 1 && m.Log.Targets.Count == 2, "Targets should be a snapshot.");
                            Assert(m.Log.TargetExistsByGuid("abc-1"), "GUID lookup should be case-insensitive.");
                            AssertThrows<ArgumentException>(() => m.Log.AddTarget(new AuditLogTarget("abc-1", "dup", e => true)), "Duplicate GUID differing only by case.");
                        }
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "remove_event_for_one_target", "RemoveEvent with a target GUID removes only that copy", _ =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog())
                        {
                            m.Log.AddTarget(new AuditLogTarget("a", "a", e => true));
                            m.Log.AddTarget(new AuditLogTarget("b", "b", e => true));
                            string guid = m.Log.AddEvent(new AuditLogEntry());
                            m.Log.RemoveEvent(guid, "a");
                            Assert(m.Log.GetPendingCount("a") == 0 && m.Log.GetPendingCount("b") == 1, "Only target a's copy should be removed.");
                            m.Log.RemoveEvent(guid);
                            Assert(m.Log.GetPendingCount() == 0, "Remaining copy should be removed.");
                        }
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "target_removed_mid_pass_stops_delivery", "A target removed during a pass receives no further entries", async token =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog())
                        {
                            int calls = 0;
                            AuditLogLogHolder holder = new AuditLogLogHolder { Log = m.Log };
                            m.Log.AddTarget(new AuditLogTarget("g", "n", e =>
                            {
                                if (Interlocked.Increment(ref calls) == 1) holder.Log.RemoveTarget("g", false);
                                return true;
                            }));
                            for (int i = 0; i < 5; i++) m.Log.AddEvent(new AuditLogEntry());
                            await m.Log.ProcessPendingAsync(token).ConfigureAwait(false);
                            Assert(calls == 1, "Delivery should stop once the target is removed, saw " + calls + " calls.");
                            Assert(m.Log.GetPendingCount("g") == 4, "Remaining entries stay pending.");
                        }
                    })
                });
        }

        private sealed class AuditLogLogHolder
        {
            internal AuditLog Log;
        }

        #endregion

        #region Dead letters

        private static TestSuiteDescriptor DeadLetterSuite()
        {
            string suiteId = "dead-letter";
            return new TestSuiteDescriptor(
                suiteId,
                "Dead-letter table: eviction, query, requeue, purge and retention",
                new List<TestCaseDescriptor>
                {
                    new TestCaseDescriptor(suiteId, "evicted_entry_is_dead_lettered", "An evicted entry is moved to the dead-letter table with its details", async token =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog())
                        {
                            m.Log.AddTarget(new AuditLogTarget("g", "n", e => false));
                            string guid = m.Log.AddEvent(new AuditLogEntry { Type = "Lost", Identity = "bob" }, null, 2);
                            await m.Log.FlushAsync(token).ConfigureAwait(false);

                            Assert(m.Log.GetDeadLetterCount() == 1 && m.Log.GetDeadLetterCount("g") == 1, "One dead letter expected.");
                            AuditLogModel dead = m.Log.GetDeadLetters().Single();
                            Assert(dead.GUID == guid && dead.TargetGUID == "g" && dead.Type == "Lost", "Dead letter should keep event fields.");
                            Assert(dead.EvictedUtc == m.Clock.UtcNow, "EvictedUtc should be set from the clock.");
                            Assert(dead.ToAuditLogEntry().Identity.ToString() == "bob", "Payload should be preserved.");
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "dead_letter_disabled_deletes", "With dead-lettering disabled an evicted entry is deleted", async token =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog(o => o.EnableDeadLetter = false))
                        {
                            m.Log.AddTarget(new AuditLogTarget("g", "n", e => false));
                            m.Log.AddEvent(new AuditLogEntry(), null, 1);
                            await m.Log.FlushAsync(token).ConfigureAwait(false);
                            Assert(m.Log.GetDeadLetterCount() == 0 && m.Log.GetPendingCount() == 0, "Entry should be gone.");
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "requeue_redelivers", "RequeueDeadLetter moves an entry back to pending and it is redelivered", async token =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog())
                        {
                            bool healthy = false;
                            int delivered = 0;
                            m.Log.AddTarget(new AuditLogTarget("g", "n", e => { if (!healthy) return false; delivered++; return true; }));
                            string guid = m.Log.AddEvent(new AuditLogEntry(), null, 1);
                            await m.Log.FlushAsync(token).ConfigureAwait(false);
                            Assert(m.Log.GetDeadLetterCount() == 1, "Should be dead-lettered.");

                            healthy = true;
                            Assert(m.Log.RequeueDeadLetter(guid, null, 3) == 1, "One entry should be requeued.");
                            Assert(m.Log.GetDeadLetterCount() == 0 && m.Log.GetPendingCount() == 1, "Entry should be pending again.");
                            await m.Log.FlushAsync(token).ConfigureAwait(false);
                            Assert(delivered == 1, "Requeued entry should be delivered.");
                            Assert(m.Log.RequeueDeadLetter("nope") == 0, "Unknown GUID requeues nothing.");
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "requeue_validation", "RequeueDeadLetter validates arguments", _ =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog())
                        {
                            AssertThrows<ArgumentNullException>(() => m.Log.RequeueDeadLetter(null), "Null GUID.");
                            AssertThrows<ArgumentException>(() => m.Log.RequeueDeadLetter("g", null, 0), "Zero attempts.");
                        }
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "purge_dead_letters", "PurgeDeadLetters deletes by age or entirely", async token =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog())
                        {
                            m.Log.AddTarget(new AuditLogTarget("g", "n", e => false));
                            m.Log.AddEvent(new AuditLogEntry(), null, 1);
                            await m.Log.FlushAsync(token).ConfigureAwait(false);
                            m.Clock.Advance(TimeSpan.FromHours(1));
                            m.Log.AddEvent(new AuditLogEntry(), null, 1);
                            await m.Log.FlushAsync(token).ConfigureAwait(false);

                            Assert(m.Log.PurgeDeadLetters(m.Clock.UtcNow.AddMinutes(-30)) == 1, "Only the older dead letter should be purged.");
                            Assert(m.Log.PurgeDeadLetters() == 1, "Purging everything removes the rest.");
                            Assert(m.Log.GetDeadLetterCount() == 0, "None should remain.");
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "dead_letter_retention", "DeadLetterRetention purges old dead letters during maintenance", async token =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog(o => o.DeadLetterRetention = TimeSpan.FromHours(1)))
                        {
                            m.Log.AddTarget(new AuditLogTarget("g", "n", e => false));
                            m.Log.AddEvent(new AuditLogEntry(), null, 1);
                            await m.Log.FlushAsync(token).ConfigureAwait(false);
                            Assert(m.Log.GetDeadLetterCount() == 1, "Dead letter should exist.");

                            m.Clock.Advance(TimeSpan.FromHours(2));
                            await m.Log.ProcessPendingAsync(token).ConfigureAwait(false);
                            Assert(m.Log.GetDeadLetterCount() == 0, "Retention should purge the old dead letter.");
                        }
                    })
                });
        }

        #endregion

        #region History

        private static TestSuiteDescriptor HistorySuite()
        {
            string suiteId = "history";
            return new TestSuiteDescriptor(
                suiteId,
                "Local delivery history: retention and queries",
                new List<TestCaseDescriptor>
                {
                    new TestCaseDescriptor(suiteId, "disabled_by_default", "History is not retained unless enabled", async token =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog())
                        {
                            m.Log.AddTarget(new AuditLogTarget("t", e => true));
                            m.Log.AddEvent(new AuditLogEntry());
                            await m.Log.FlushAsync(token).ConfigureAwait(false);
                            Assert(m.Log.QueryHistory().Count == 0, "No history expected.");
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "retains_delivered_entries", "Delivered entries are retained with their delivery time", async token =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog(o => o.RetainHistory = true))
                        {
                            m.Log.AddTarget(new AuditLogTarget("g", "n", e => true));
                            string guid = m.Log.AddEvent(new AuditLogEntry { Type = "Kept" });
                            await m.Log.FlushAsync(token).ConfigureAwait(false);
                            AuditLogModel h = m.Log.QueryHistory().Single();
                            Assert(h.GUID == guid && h.Type == "Kept" && h.DeliveredUtc == m.Clock.UtcNow, "History record should match the delivery.");
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "history_retention", "HistoryRetention purges old history during maintenance", async token =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog(o => { o.RetainHistory = true; o.HistoryRetention = TimeSpan.FromDays(1); }))
                        {
                            m.Log.AddTarget(new AuditLogTarget("t", e => true));
                            m.Log.AddEvent(new AuditLogEntry());
                            await m.Log.FlushAsync(token).ConfigureAwait(false);
                            m.Clock.Advance(TimeSpan.FromDays(2));
                            m.Log.AddEvent(new AuditLogEntry());
                            await m.Log.FlushAsync(token).ConfigureAwait(false);
                            Assert(m.Log.QueryHistory().Count == 1, "Only the recent history record should remain.");
                        }
                    })
                });
        }

        #endregion

        #region Concurrency

        private static TestSuiteDescriptor ConcurrencySuite()
        {
            string suiteId = "concurrency";
            return new TestSuiteDescriptor(
                suiteId,
                "Concurrent producers, target changes and passes",
                new List<TestCaseDescriptor>
                {
                    new TestCaseDescriptor(suiteId, "concurrent_producers_keep_a_valid_chain", "Concurrent AddEvent calls are all delivered and form one contiguous integrity chain", _ =>
                    {
                        using (TempAuditLog t = new TempAuditLog(10, o => o.Integrity.Enabled = true))
                        {
                            ConcurrentBag<AuditLogEntry> received = new ConcurrentBag<AuditLogEntry>();
                            t.Log.AddTarget(new AuditLogTarget("t", e => { received.Add(e); return true; }));

                            Parallel.For(0, 8, worker =>
                            {
                                for (int i = 0; i < 25; i++) t.Log.AddEvent(new AuditLogEntry { Type = "W" + worker, Metadata = i });
                            });

                            Assert(Wait.Until(() => received.Count == 200), "All 200 events should be delivered, saw " + received.Count + ".");
                            IntegrityVerificationResult result = AuditLogIntegrity.Verify(received);
                            Assert(result.IsValid, "Chain should verify: " + String.Join("; ", result.Issues));
                            Assert(received.Select(e => e.Sequence).OrderBy(s => s).SequenceEqual(Enumerable.Range(1, 200).Select(i => (long)i)), "Sequences should be 1..200.");
                        }
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "concurrent_passes_do_not_double_deliver", "Concurrent ProcessPendingAsync and FlushAsync calls deliver each entry once", async token =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog(o => o.BatchSize = 3))
                        {
                            ConcurrentDictionary<string, int> counts = new ConcurrentDictionary<string, int>();
                            m.Log.AddTarget(AuditLogTarget.FromAsync("t", async (e, ct) => { await Task.Yield(); counts.AddOrUpdate(e.GUID, 1, (k, v) => v + 1); return true; }));
                            for (int i = 0; i < 40; i++) m.Log.AddEvent(new AuditLogEntry());

                            await Task.WhenAll(Enumerable.Range(0, 6).Select(i => i % 2 == 0 ? m.Log.FlushAsync(token) : m.Log.ProcessPendingAsync(token))).ConfigureAwait(false);
                            await m.Log.FlushAsync(token).ConfigureAwait(false);
                            Assert(counts.Count == 40 && counts.Values.All(v => v == 1), "Each entry should be delivered exactly once.");
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "targets_change_while_producing", "Adding and removing targets while producing events is safe", _ =>
                    {
                        using (TempAuditLog t = new TempAuditLog(10))
                        {
                            int delivered = 0;
                            t.Log.AddTarget(new AuditLogTarget("stable", "stable", e => { Interlocked.Increment(ref delivered); return true; }));

                            Task producer = Task.Run(() => { for (int i = 0; i < 100; i++) t.Log.AddEvent(new AuditLogEntry()); });
                            Task churn = Task.Run(() =>
                            {
                                for (int i = 0; i < 30; i++)
                                {
                                    t.Log.AddTarget(new AuditLogTarget("churn-" + i, "churn-" + i, e => true));
                                    t.Log.RemoveTarget("churn-" + i);
                                }
                            });
                            Task.WaitAll(producer, churn);

                            Assert(Wait.Until(() => Volatile.Read(ref delivered) == 100), "Stable target should receive all 100 events, saw " + delivered + ".");
                        }
                        return Task.CompletedTask;
                    })
                });
        }

        #endregion
    }
}
