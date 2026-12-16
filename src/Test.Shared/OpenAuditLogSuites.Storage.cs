namespace Test.Shared
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Text.Json;
    using System.Text.Json.Nodes;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Data.Sqlite;
    using OpenAuditLog;
    using OpenAuditLog.Integrity;
    using OpenAuditLog.Redaction;
    using OpenAuditLog.Storage;
    using Touchstone.Core;

    /// <summary>
    /// Storage, integrity and redaction suites.
    /// </summary>
    public static partial class OpenAuditLogSuites
    {
        #region Store fixtures

        private interface IStoreFixture : IDisposable
        {
            IAuditLogStore Store { get; }

            IAuditLogStore Reopen();
        }

        private sealed class SqliteStoreFixture : IStoreFixture
        {
            private readonly string _Path = TempDatabase.CreatePath();

            public IAuditLogStore Store { get; private set; }

            public SqliteStoreFixture()
            {
                Store = new SqliteAuditLogStore(_Path);
                Store.Initialize();
            }

            public IAuditLogStore Reopen()
            {
                Store.Dispose();
                Store = new SqliteAuditLogStore(_Path);
                Store.Initialize();
                return Store;
            }

            public void Dispose()
            {
                Store.Dispose();
                TempDatabase.DeleteWithRetry(_Path);
            }
        }

        private sealed class MemoryStoreFixture : IStoreFixture
        {
            public IAuditLogStore Store { get; } = new InMemoryAuditLogStore();

            public IAuditLogStore Reopen()
            {
                return Store;
            }

            public void Dispose()
            {
                Store.Dispose();
            }
        }

        private static AuditLogModel Record(string target, string type = "T", DateTime? created = null)
        {
            return new AuditLogModel(new AuditLogEntry
            {
                Type = type,
                Identity = new { User = "alice" },
                Metadata = new { Note = "100% done_ok" },
                Result = EventResult.Success,
                ContentLength = 12,
                MaxAttempts = 5,
                CreatedUtc = created ?? new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            })
            { TargetGUID = target };
        }

        #endregion

        #region Store contract

        private static TestSuiteDescriptor StoreContractSuite(string suiteId, string name, Func<IStoreFixture> create)
        {
            DateTime t0 = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            return new TestSuiteDescriptor(
                suiteId,
                name,
                new List<TestCaseDescriptor>
                {
                    new TestCaseDescriptor(suiteId, "insert_assigns_ids_and_selects_in_order", "Insert assigns increasing ids and SelectPending returns them in order", _ =>
                    {
                        using (IStoreFixture f = create())
                        {
                            List<AuditLogModel> records = Enumerable.Range(0, 5).Select(i => Record("a", "T" + i)).ToList();
                            f.Store.Insert(records, null);
                            Assert(records.Select(r => r.Id).Distinct().Count() == 5 && records.All(r => r.Id > 0), "Ids should be assigned.");

                            List<AuditLogModel> pending = f.Store.SelectPending("a", 3, null);
                            Assert(pending.Select(r => r.Type).SequenceEqual(new[] { "T0", "T1", "T2" }), "Should return the first three in order.");
                            Assert(f.Store.SelectPending("b", 10, null).Count == 0, "Other targets have nothing pending.");
                            AssertThrows<ArgumentNullException>(() => f.Store.SelectPending(null, 1, null), "Null target.");
                            AssertThrows<ArgumentOutOfRangeException>(() => f.Store.SelectPending("a", 0, null), "Zero max.");
                            AssertThrows<ArgumentNullException>(() => f.Store.Insert(null, null), "Null records.");
                        }
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "round_trips_all_fields", "Every field survives a store round-trip", _ =>
                    {
                        using (IStoreFixture f = create())
                        {
                            AuditLogModel r = Record("a");
                            r.Sequence = 7;
                            r.Hash = "h";
                            r.PreviousHash = "p";
                            r.Result = EventResult.Denied;
                            f.Store.Insert(new[] { r }, null);
                            AuditLogModel back = f.Reopen().SelectPending("a", 1, null).Single();
                            Assert(back.GUID == r.GUID && back.TargetGUID == "a" && back.Type == "T", "Identity fields.");
                            Assert(back.Identity == r.Identity && back.Metadata == r.Metadata, "JSON fields.");
                            Assert(back.Result == EventResult.Denied && back.ContentLength == 12 && back.MaxAttempts == 5 && back.Attempts == 0, "Scalar fields.");
                            Assert(back.CreatedUtc == r.CreatedUtc && back.CreatedUtc.Kind == DateTimeKind.Utc, "CreatedUtc.");
                            Assert(back.Sequence == 7 && back.Hash == "h" && back.PreviousHash == "p", "Chain fields.");
                            Assert(back.NextAttemptUtc == null && back.LastError == null, "Retry fields.");
                        }
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "due_filter_and_update_attempt", "UpdateAttempt persists retry state and SelectPending honors the due filter", _ =>
                    {
                        using (IStoreFixture f = create())
                        {
                            AuditLogModel r = Record("a");
                            f.Store.Insert(new[] { r }, null);
                            r.Attempts = 2;
                            r.LastError = "nope";
                            r.NextAttemptUtc = t0.AddMinutes(5);
                            f.Store.UpdateAttempt(r);

                            IAuditLogStore s = f.Reopen();
                            Assert(s.SelectPending("a", 10, t0).Count == 0, "Not yet due.");
                            AuditLogModel due = s.SelectPending("a", 10, t0.AddMinutes(5)).Single();
                            Assert(due.Attempts == 2 && due.LastError == "nope" && due.NextAttemptUtc == t0.AddMinutes(5), "Retry state should persist.");
                            Assert(s.SelectPending("a", 10, null).Count == 1, "No due filter returns everything.");
                            AssertThrows<ArgumentNullException>(() => s.UpdateAttempt(null), "Null record.");
                        }
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "complete_and_evict", "CompleteDelivery and Evict remove pending records and optionally copy them", _ =>
                    {
                        using (IStoreFixture f = create())
                        {
                            List<AuditLogModel> r = Enumerable.Range(0, 4).Select(i => Record("a", "T" + i)).ToList();
                            f.Store.Insert(r, null);
                            f.Store.CompleteDelivery(r[0], t0, true);
                            f.Store.CompleteDelivery(r[1], t0, false);
                            r[2].LastError = "bad";
                            f.Store.Evict(r[2], t0, true);
                            f.Store.Evict(r[3], t0, false);

                            Assert(f.Store.CountPending(null) == 0, "Nothing pending.");
                            List<AuditLogModel> history = f.Store.QueryHistory(new AuditLogQuery());
                            Assert(history.Count == 1 && history[0].Type == "T0" && history[0].DeliveredUtc == t0, "One history record.");
                            List<AuditLogModel> dead = f.Store.QueryDeadLetters(new AuditLogQuery());
                            Assert(dead.Count == 1 && dead[0].Type == "T2" && dead[0].EvictedUtc == t0 && dead[0].LastError == "bad", "One dead letter.");
                            AssertThrows<ArgumentNullException>(() => f.Store.CompleteDelivery(null, t0, true), "Null record.");
                            AssertThrows<ArgumentNullException>(() => f.Store.Evict(null, t0, true), "Null record.");
                        }
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "delete_and_count", "Delete and count operations scope by event and target", _ =>
                    {
                        using (IStoreFixture f = create())
                        {
                            AuditLogModel shared = Record("a");
                            AuditLogModel copy = shared.Clone();
                            copy.TargetGUID = "b";
                            f.Store.Insert(new[] { shared, copy, Record("a"), Record("c") }, null);

                            Assert(f.Store.CountPending(null) == 4 && f.Store.CountPending("a") == 2, "Counts.");
                            Assert(f.Store.GetPendingTargetGuids().OrderBy(g => g).SequenceEqual(new[] { "a", "b", "c" }), "Pending target GUIDs.");
                            Assert(f.Store.DeletePending(shared.GUID, "b") == 1, "Delete one copy.");
                            Assert(f.Store.DeletePending(shared.GUID, null) == 1, "Delete remaining copy.");
                            Assert(f.Store.DeletePendingExcept(new List<string> { "a" }) == 1, "Delete records for unknown targets.");
                            Assert(f.Store.DeletePendingForTarget("a") == 1, "Delete by target.");
                            f.Store.Insert(new[] { Record("x") }, null);
                            Assert(f.Store.DeletePendingExcept(new List<string>()) == 1, "Empty known set deletes everything.");
                            AssertThrows<ArgumentNullException>(() => f.Store.DeletePending(null, null), "Null GUID.");
                            AssertThrows<ArgumentNullException>(() => f.Store.DeletePendingForTarget(""), "Empty target.");
                            AssertThrows<ArgumentNullException>(() => f.Store.DeletePendingExcept(null), "Null known set.");
                        }
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "chain_head", "The chain head is stored atomically with inserts and survives reopen", _ =>
                    {
                        using (IStoreFixture f = create())
                        {
                            Assert(f.Store.GetChainHead() == null, "No head initially.");
                            f.Store.Insert(new[] { Record("a") }, new ChainState { Sequence = 1, Hash = "h1" });
                            f.Store.Insert(new[] { Record("a") }, new ChainState { Sequence = 2, Hash = "h2" });
                            f.Store.Insert(new[] { Record("a") }, null);
                            ChainState head = f.Reopen().GetChainHead();
                            Assert(head.Sequence == 2 && head.Hash == "h2", "Head should be the latest supplied.");
                        }
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "requeue_and_purge_dead_letters", "Dead letters can be requeued and purged", _ =>
                    {
                        using (IStoreFixture f = create())
                        {
                            AuditLogModel a = Record("a");
                            AuditLogModel b = a.Clone();
                            b.TargetGUID = "b";
                            f.Store.Insert(new[] { a, b }, null);
                            a.Attempts = 5;
                            f.Store.Evict(a, t0, true);
                            f.Store.Evict(b, t0.AddHours(1), true);

                            Assert(f.Store.CountDeadLetters(null) == 2 && f.Store.CountDeadLetters("a") == 1, "Dead letter counts.");
                            Assert(f.Store.RequeueDeadLetters(a.GUID, "a", 9) == 1, "Requeue one copy.");
                            AuditLogModel requeued = f.Store.SelectPending("a", 1, null).Single();
                            Assert(requeued.Attempts == 0 && requeued.MaxAttempts == 9 && requeued.NextAttemptUtc == null, "Requeued record is reset.");
                            Assert(f.Store.PurgeDeadLetters(t0.AddMinutes(30)) == 0, "Nothing older than cutoff.");
                            Assert(f.Store.PurgeDeadLetters(t0.AddHours(2)) == 1, "Purge by age.");
                            Assert(f.Store.PurgeDeadLetters(null) == 0, "Nothing left.");
                            AssertThrows<ArgumentNullException>(() => f.Store.RequeueDeadLetters(null, null, 1), "Null GUID.");
                            AssertThrows<ArgumentOutOfRangeException>(() => f.Store.RequeueDeadLetters("g", null, 0), "Zero attempts.");
                        }
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "query_filters_and_paging", "History queries filter by every field and page newest first", _ =>
                    {
                        using (IStoreFixture f = create())
                        {
                            List<AuditLogModel> records = new List<AuditLogModel>();
                            for (int i = 0; i < 10; i++)
                            {
                                AuditLogModel r = Record(i % 2 == 0 ? "even" : "odd", i < 5 ? "Login" : "Logout", t0.AddMinutes(i));
                                r.Result = i == 3 ? EventResult.Denied : EventResult.Success;
                                if (i == 7) r.Identity = "{\"User\":\"50%_off\"}";
                                records.Add(r);
                            }

                            f.Store.Insert(records, null);
                            foreach (AuditLogModel r in records) f.Store.CompleteDelivery(r, t0.AddMinutes(30), true);

                            Assert(f.Store.QueryHistory(null).Count == 10, "Null query returns everything.");
                            Assert(f.Store.QueryHistory(new AuditLogQuery { TargetGUID = "even" }).Count == 5, "Target filter.");
                            Assert(f.Store.QueryHistory(new AuditLogQuery { Type = "login" }).Count == 5, "Type filter is case-insensitive.");
                            Assert(f.Store.QueryHistory(new AuditLogQuery { Result = EventResult.Denied }).Single().CreatedUtc == t0.AddMinutes(3), "Result filter.");
                            Assert(f.Store.QueryHistory(new AuditLogQuery { GUID = records[4].GUID }).Single().Type == "Login", "GUID filter.");
                            Assert(f.Store.QueryHistory(new AuditLogQuery { CreatedAfterUtc = t0.AddMinutes(2), CreatedBeforeUtc = t0.AddMinutes(5) }).Count == 3, "Date range.");
                            Assert(f.Store.QueryHistory(new AuditLogQuery { IdentityContains = "ALICE" }).Count == 9, "Identity contains, case-insensitive.");
                            Assert(f.Store.QueryHistory(new AuditLogQuery { IdentityContains = "50%_" }).Count == 1, "LIKE wildcards are matched literally.");
                            Assert(f.Store.QueryHistory(new AuditLogQuery { MetadataContains = "100%" }).Count == 10, "Metadata contains.");
                            Assert(f.Store.QueryHistory(new AuditLogQuery { MetadataContains = "zzz" }).Count == 0, "Metadata no match.");

                            List<AuditLogModel> page = f.Store.QueryHistory(new AuditLogQuery { Skip = 2, MaxResults = 3 });
                            Assert(page.Select(r => r.CreatedUtc).SequenceEqual(new[] { t0.AddMinutes(7), t0.AddMinutes(6), t0.AddMinutes(5) }), "Paging should be newest first.");

                            Assert(f.Store.PurgeHistory(t0.AddMinutes(30)) == 0, "Nothing older than cutoff.");
                            Assert(f.Store.PurgeHistory(t0.AddMinutes(31)) == 10, "Purge all.");
                            Assert(f.Store.QueryDeadLetters(new AuditLogQuery { Type = "x" }).Count == 0, "Dead-letter query on empty table.");
                        }
                        return Task.CompletedTask;
                    })
                });
        }

        #endregion

        #region Sqlite

        private const string V1Schema =
            "CREATE TABLE `entries` (`id` INTEGER PRIMARY KEY AUTOINCREMENT NOT NULL , `guid` VARCHAR(64) COLLATE NOCASE NOT NULL , `targetguid` VARCHAR(64) COLLATE NOCASE NOT NULL , " +
            "`identity` BLOB , `source` BLOB , `target` BLOB , `resource` BLOB , `type` VARCHAR(64) COLLATE NOCASE , `result` VARCHAR(32) COLLATE NOCASE , `len` BIGINT , `md` BLOB , " +
            "`attempts` INTEGER NOT NULL , `maxattempts` INTEGER NOT NULL , `createdutc` TEXT NOT NULL );";

        private static void CreateV1Database(string path)
        {
            using (SqliteConnection conn = new SqliteConnection("Data Source=" + path + ";Pooling=False"))
            {
                conn.Open();
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    // Schema and row formats captured from a database written by OpenAuditLog v1.0.5 (WatsonORM).
                    cmd.CommandText = V1Schema +
                        "INSERT INTO entries (guid, targetguid, identity, source, target, resource, type, result, len, md, attempts, maxattempts, createdutc) VALUES " +
                        "('11111111-1111-1111-1111-111111111111', 'tg-1', '{\"User\":\"bob\"}', NULL, NULL, NULL, 'Login', 'Denied', 5, '{\"A\":1}', 0, 5, '2026-12-16 04:13:28.696434')," +
                        "('22222222-2222-2222-2222-222222222222', 'tg-1', NULL, NULL, NULL, NULL, 'Plain', 'Unknown', 0, NULL, 2, 5, '2026-12-16 04:13:28.709565');";
                    cmd.ExecuteNonQuery();
                }
            }
        }

        private static object Scalar(string path, string sql)
        {
            using (SqliteConnection conn = new SqliteConnection("Data Source=" + path + ";Pooling=False"))
            {
                conn.Open();
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = sql;
                    return cmd.ExecuteScalar();
                }
            }
        }

        private static TestSuiteDescriptor SqliteSuite()
        {
            string suiteId = "sqlite";
            return new TestSuiteDescriptor(
                suiteId,
                "SQLite store: v1 migration, durability settings and reopen",
                new List<TestCaseDescriptor>
                {
                    new TestCaseDescriptor(suiteId, "migrates_and_delivers_v1_database", "A v1.x database is migrated in place and its pending entries are delivered", async token =>
                    {
                        string path = TempDatabase.CreatePath();
                        try
                        {
                            CreateV1Database(path);
                            AuditLogOptions options = TestOptions.Manual();
                            options.DatabaseFilename = path;

                            using (AuditLog log = new AuditLog(options))
                            {
                                Assert(log.GetPendingCount("tg-1") == 2, "Both v1 rows should be pending.");
                                ConcurrentQueue<AuditLogEntry> got = new ConcurrentQueue<AuditLogEntry>();
                                log.AddTarget(new AuditLogTarget("tg-1", "legacy", e => { got.Enqueue(e); return true; }));
                                await log.FlushAsync(token).ConfigureAwait(false);

                                AuditLogEntry first = got.First();
                                Assert(got.Count == 2, "Both rows should be delivered.");
                                Assert(first.GUID == "11111111-1111-1111-1111-111111111111" && first.Type == "Login" && first.Result == EventResult.Denied, "Scalar fields.");
                                Assert(Common.SerializeJson(first.Identity, false) == "{\"User\":\"bob\"}" && first.ContentLength == 5, "Payload fields.");
                                Assert(first.CreatedUtc == new DateTime(2026, 12, 16, 4, 13, 28, DateTimeKind.Utc).AddTicks(6964340), "Timestamp should parse as UTC.");
                            }

                            Assert(Convert.ToInt64(Scalar(path, "PRAGMA user_version;")) == SqliteAuditLogStore.SchemaVersion, "Schema version should be recorded.");
                            Assert(Convert.ToInt64(Scalar(path, "SELECT COUNT(*) FROM pragma_table_info('entries') WHERE name IN ('nextattemptutc','lasterror','seq','hash','prevhash');")) == 5, "New columns should be added.");

                            using (AuditLog again = new AuditLog(new AuditLogOptions { DatabaseFilename = path, StartEmitter = false }))
                            {
                                Assert(again.GetPendingCount() == 0, "Reopening a migrated database is idempotent.");
                            }
                        }
                        finally
                        {
                            TempDatabase.DeleteWithRetry(path);
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "v1_attempts_are_honored", "Attempts recorded by v1 count toward the limit", async token =>
                    {
                        string path = TempDatabase.CreatePath();
                        try
                        {
                            CreateV1Database(path);
                            AuditLogOptions options = TestOptions.Manual();
                            options.DatabaseFilename = path;
                            using (AuditLog log = new AuditLog(options))
                            {
                                int calls = 0;
                                log.AddTarget(new AuditLogTarget("tg-1", "legacy", e => { if (e.Type == "Plain") calls++; return false; }));
                                await log.FlushAsync(token).ConfigureAwait(false);
                                Assert(calls == 3, "Row with 2 prior attempts should get 3 more, saw " + calls + ".");
                            }
                        }
                        finally
                        {
                            TempDatabase.DeleteWithRetry(path);
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "uses_wal_journal", "The database uses WAL journaling", _ =>
                    {
                        using (TempAuditLog t = new TempAuditLog())
                        {
                            Assert(String.Equals(Convert.ToString(Scalar(t.Path, "PRAGMA journal_mode;")), "wal", StringComparison.OrdinalIgnoreCase), "Journal mode should be WAL.");
                        }
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "store_requires_initialize", "Operations before Initialize or after Dispose fail clearly", _ =>
                    {
                        string path = TempDatabase.CreatePath();
                        try
                        {
                            SqliteAuditLogStore store = new SqliteAuditLogStore(path);
                            AssertThrows<InvalidOperationException>(() => store.CountPending(null), "Before Initialize.");
                            store.Initialize();
                            store.Initialize();
                            Assert(store.Filename == path, "Filename.");
                            store.Dispose();
                            store.Dispose();
                            AssertThrows<ObjectDisposedException>(() => store.CountPending(null), "After Dispose.");
                            AssertThrows<ObjectDisposedException>(() => store.Initialize(), "Initialize after Dispose.");
                        }
                        finally
                        {
                            TempDatabase.DeleteWithRetry(path);
                        }
                        return Task.CompletedTask;
                    })
                });
        }

        #endregion

        #region Integrity

        private static TestSuiteDescriptor IntegritySuite()
        {
            string suiteId = "integrity";
            return new TestSuiteDescriptor(
                suiteId,
                "Tamper-evident hash chaining and verification",
                new List<TestCaseDescriptor>
                {
                    new TestCaseDescriptor(suiteId, "disabled_by_default", "Without integrity enabled entries carry no chain fields", async token =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog())
                        {
                            AuditLogEntry seen = null;
                            m.Log.AddTarget(new AuditLogTarget("t", e => { seen = e; return true; }));
                            m.Log.AddEvent(new AuditLogEntry());
                            await m.Log.FlushAsync(token).ConfigureAwait(false);
                            Assert(seen.Sequence == 0 && seen.Hash == null && seen.PreviousHash == null, "No chain fields expected.");
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "chain_links_and_verifies", "Delivered entries form a linked chain that verifies, de-duplicating per-target copies", async token =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog(o => o.Integrity.Enabled = true))
                        {
                            ConcurrentQueue<AuditLogEntry> got = new ConcurrentQueue<AuditLogEntry>();
                            m.Log.AddTarget(new AuditLogTarget("a", e => { got.Enqueue(e); return true; }));
                            m.Log.AddTarget(new AuditLogTarget("b", e => { got.Enqueue(e); return true; }));

                            AuditLogEntry first = new AuditLogEntry { Type = "One", Identity = new { User = "x" } };
                            m.Log.AddEvent(first);
                            Assert(first.Sequence == 1 && first.Hash != null && first.PreviousHash == null, "Caller's entry should receive chain fields.");
                            m.Log.AddEvent(new AuditLogEntry { Type = "Two" });
                            m.Log.AddEvent(new AuditLogEntry { Type = "Three", Metadata = new { N = 3 } });
                            await m.Log.FlushAsync(token).ConfigureAwait(false);

                            Assert(got.Count == 6, "Each event goes to both targets.");
                            List<AuditLogEntry> forA = got.Where(e => e.TargetGUID == m.Log.Targets[0].GUID).OrderBy(e => e.Sequence).ToList();
                            Assert(forA[1].PreviousHash == forA[0].Hash && forA[2].PreviousHash == forA[1].Hash, "Entries should link.");
                            Assert(got.Where(e => e.Sequence == 2).Select(e => e.Hash).Distinct().Count() == 1, "Copies share a hash.");

                            IntegrityVerificationResult result = AuditLogIntegrity.Verify(got);
                            Assert(result.IsValid && result.EntriesChecked == 3, "Chain should verify across 3 distinct events: " + String.Join("; ", result.Issues));
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "detects_tampering", "Verification detects modification, deletion and re-linking", _ =>
                    {
                        List<AuditLogEntry> chain = BuildChain(5, null);
                        Assert(AuditLogIntegrity.Verify(chain).IsValid, "Untouched chain verifies.");

                        List<AuditLogEntry> modified = BuildChain(5, null);
                        modified[2].Metadata = "changed";
                        IntegrityVerificationResult r1 = AuditLogIntegrity.Verify(modified);
                        Assert(!r1.IsValid && r1.Issues.Single().Sequence == 3 && r1.Issues[0].Reason.Contains("Hash mismatch"), "Modification detected.");

                        List<AuditLogEntry> missing = BuildChain(5, null);
                        missing.RemoveAt(2);
                        IntegrityVerificationResult r2 = AuditLogIntegrity.Verify(missing);
                        Assert(!r2.IsValid && r2.Issues.Single().Reason.Contains("Sequence gap"), "Deletion detected.");

                        List<AuditLogEntry> relinked = BuildChain(5, null);
                        relinked[3].PreviousHash = "0000";
                        IntegrityVerificationResult r3 = AuditLogIntegrity.Verify(relinked);
                        Assert(r3.Issues.Any(i => i.Reason.Contains("Hash mismatch")) && r3.Issues.Any(i => i.Reason.Contains("Chain break")), "Re-linking detected.");
                        Assert(r3.Issues[0].ToString().StartsWith("#4 "), "Issue ToString format.");

                        IntegrityVerificationResult r4 = AuditLogIntegrity.Verify(new[] { new AuditLogEntry(), null });
                        Assert(!r4.IsValid && r4.Issues[0].Reason.Contains("not part of"), "Unchained entry reported.");
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "hmac_key", "Keyed chains use HMAC and fail verification without the key", _ =>
                    {
                        List<AuditLogEntry> chain = BuildChain(3, "secret");
                        Assert(AuditLogIntegrity.Verify(chain, "secret").IsValid, "Verifies with the right key.");
                        Assert(!AuditLogIntegrity.Verify(chain, "wrong").IsValid, "Fails with the wrong key.");
                        Assert(!AuditLogIntegrity.Verify(chain).IsValid, "Fails without the key.");
                        Assert(AuditLogIntegrity.ComputeHash(chain[0], "secret") != AuditLogIntegrity.ComputeHash(chain[0]), "HMAC differs from SHA-256.");
                        Assert(AuditLogIntegrity.ComputeHash(chain[0]).Length == 64, "Hex SHA-256 length.");
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "verifies_after_json_transport", "A chain still verifies after entries travel as JSON (for example via a webhook)", async token =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog(o => { o.Integrity.Enabled = true; o.Integrity.Key = "k"; }))
                        {
                            ConcurrentQueue<string> wire = new ConcurrentQueue<string>();
                            m.Log.AddTarget(new AuditLogTarget("t", e => { wire.Enqueue(Common.SerializeJson(e, false)); return true; }));
                            m.Log.AddEvent(new AuditLogEntry { Identity = "<script>&\"é☃", Metadata = new { Price = 1.50m, Big = 12345678901234L, Tags = new[] { "a", "b" } } });
                            m.Log.AddEvent(new AuditLogEntry { Source = new Dictionary<string, object> { { "ip", "10.0.0.1" } }, CreatedUtc = new DateTime(2030, 5, 5, 1, 2, 3, DateTimeKind.Local) });
                            await m.Log.FlushAsync(token).ConfigureAwait(false);

                            List<AuditLogEntry> received = wire.Select(j => Common.DeserializeJson<AuditLogEntry>(j)).ToList();
                            IntegrityVerificationResult result = AuditLogIntegrity.Verify(received, "k");
                            Assert(result.IsValid, "Chain should survive JSON transport: " + String.Join("; ", result.Issues));
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "chain_continues_after_restart", "The chain continues across a restart of the SQLite store", async token =>
                    {
                        string path = TempDatabase.CreatePath();
                        try
                        {
                            ConcurrentQueue<AuditLogEntry> got = new ConcurrentQueue<AuditLogEntry>();
                            for (int run = 0; run < 2; run++)
                            {
                                AuditLogOptions o = TestOptions.Manual();
                                o.DatabaseFilename = path;
                                o.Integrity.Enabled = true;
                                using (AuditLog log = new AuditLog(o))
                                {
                                    log.AddTarget(new AuditLogTarget("t", "t", e => { got.Enqueue(e); return true; }));
                                    log.AddEvent(new AuditLogEntry());
                                    log.AddEvent(new AuditLogEntry());
                                    await log.FlushAsync(token).ConfigureAwait(false);
                                }
                            }

                            Assert(got.Select(e => e.Sequence).SequenceEqual(new long[] { 1, 2, 3, 4 }), "Sequence should continue after restart.");
                            Assert(AuditLogIntegrity.Verify(got).IsValid, "Chain should verify across the restart.");
                        }
                        finally
                        {
                            TempDatabase.DeleteWithRetry(path);
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "argument_validation", "Integrity helpers validate arguments", _ =>
                    {
                        AssertThrows<ArgumentNullException>(() => AuditLogIntegrity.ComputeHash((AuditLogEntry)null), "Null entry.");
                        AssertThrows<ArgumentNullException>(() => AuditLogIntegrity.ComputeHash((AuditLogModel)null), "Null model.");
                        AssertThrows<ArgumentNullException>(() => AuditLogIntegrity.Verify(null), "Null list.");
                        Assert(AuditLogIntegrity.Verify(new List<AuditLogEntry>()).IsValid, "Empty list is valid.");
                        return Task.CompletedTask;
                    })
                });
        }

        private static List<AuditLogEntry> BuildChain(int count, string key)
        {
            List<AuditLogEntry> chain = new List<AuditLogEntry>();
            string previous = null;
            for (int i = 1; i <= count; i++)
            {
                AuditLogEntry e = new AuditLogEntry { Type = "E" + i, Sequence = i, PreviousHash = previous, Metadata = new { I = i } };
                e.Hash = AuditLogIntegrity.ComputeHash(e, key);
                previous = e.Hash;
                chain.Add(e);
            }

            return chain;
        }

        #endregion

        #region Redaction

        private static TestSuiteDescriptor RedactionSuite()
        {
            string suiteId = "redaction";
            return new TestSuiteDescriptor(
                suiteId,
                "Redaction of sensitive properties before persistence",
                new List<TestCaseDescriptor>
                {
                    new TestCaseDescriptor(suiteId, "masks_nested_properties", "PropertyRedactor masks named properties at any depth, case-insensitively", _ =>
                    {
                        PropertyRedactor r = new PropertyRedactor("password", "SSN");
                        object result = r.RedactObject(new
                        {
                            User = "alice",
                            Password = "hunter2",
                            Profile = new { ssn = "123-45-6789", City = "Austin" },
                            History = new[] { new { password = "old" } }
                        });
                        string json = Common.SerializeJson(result, false);
                        Assert(!json.Contains("hunter2") && !json.Contains("123-45-6789") && !json.Contains("old"), "Secrets should be masked: " + json);
                        Assert(json.Contains("alice") && json.Contains("Austin") && json.Contains("***"), "Other values remain and mask is applied: " + json);
                        Assert(r.PropertyNames.Count == 2, "Property names exposed.");
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "scalars_and_nulls_pass_through", "Scalars and null are returned unchanged", _ =>
                    {
                        PropertyRedactor r = new PropertyRedactor("x");
                        Assert(r.RedactObject(null) == null, "Null.");
                        Assert((string)r.RedactObject("plain") == "plain", "String.");
                        Assert((int)r.RedactObject(5) == 5, "Int.");
                        Assert((EventResult)r.RedactObject(EventResult.Denied) == EventResult.Denied, "Enum.");
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "json_node_input_is_not_mutated", "A JsonNode input is cloned rather than mutated", _ =>
                    {
                        JsonObject input = new JsonObject { ["token"] = "abc" };
                        PropertyRedactor r = new PropertyRedactor("token") { Mask = "[redacted]" };
                        JsonObject output = (JsonObject)r.RedactObject(input);
                        Assert((string)input["token"] == "abc", "Input should be untouched.");
                        Assert((string)output["token"] == "[redacted]", "Custom mask should be applied.");
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "secrets_never_reach_disk", "With a redactor configured, secrets are never written to the database or delivered", async token =>
                    {
                        string path = TempDatabase.CreatePath();
                        try
                        {
                            AuditLogOptions o = TestOptions.Manual();
                            o.DatabaseFilename = path;
                            o.RetainHistory = true;
                            o.Redactor = new PropertyRedactor("password").Redact;
                            string delivered = null;
                            using (AuditLog log = new AuditLog(o))
                            {
                                log.AddTarget(new AuditLogTarget("t", e => { delivered = Common.SerializeJson(e, false); return true; }));
                                log.AddEvent(new AuditLogEntry { Identity = new { User = "alice", Password = "Sup3rS3cretValue" } }, new[] { log.Targets[0].GUID });
                                log.AddEvent(new AuditLogEntry { Metadata = new { password = "Sup3rS3cretValue" } }, new[] { "not-registered" });
                                await log.FlushAsync(token).ConfigureAwait(false);
                                Assert(log.QueryHistory().Single().Identity.Contains("***"), "History should hold the redacted value.");
                            }

                            Assert(!delivered.Contains("Sup3rS3cretValue") && delivered.Contains("alice"), "Delivered entry should be redacted.");
                            foreach (string file in new[] { path, path + "-wal" }.Where(File.Exists))
                            {
                                Assert(!Encoding.UTF8.GetString(File.ReadAllBytes(file)).Contains("Sup3rS3cretValue"), "Secret found in " + Path.GetFileName(file) + ".");
                            }
                        }
                        finally
                        {
                            TempDatabase.DeleteWithRetry(path);
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "redactor_may_return_new_instance", "A redactor may return a new entry; GUID and attempts are preserved", async token =>
                    {
                        using (ManualAuditLog m = new ManualAuditLog(o => o.Redactor = e => new AuditLogEntry { Type = e.Type, Identity = "anonymous" }))
                        {
                            AuditLogEntry seen = null;
                            m.Log.AddTarget(new AuditLogTarget("t", e => { seen = e; return true; }));
                            string guid = m.Log.AddEvent(new AuditLogEntry { GUID = "keep-me", Type = "X", Identity = "bob" }, null, 4);
                            await m.Log.FlushAsync(token).ConfigureAwait(false);
                            Assert(guid == "keep-me", "AddEvent returns the redacted entry's GUID.");
                            Assert(seen.Identity.ToString() == "anonymous" && seen.MaxAttempts == 4, "Redacted entry should be delivered with the requested attempts.");
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "validation", "Redaction validates its inputs", _ =>
                    {
                        AssertThrows<ArgumentException>(() => new PropertyRedactor(), "No names.");
                        AssertThrows<ArgumentException>(() => new PropertyRedactor(null), "Null names.");
                        AssertThrows<ArgumentNullException>(() => new PropertyRedactor("x").Redact(null), "Null entry.");
                        using (ManualAuditLog m = new ManualAuditLog(o => o.Redactor = e => null))
                        {
                            m.Log.AddTarget(new AuditLogTarget("t", e => true));
                            AssertThrows<InvalidOperationException>(() => m.Log.AddEvent(new AuditLogEntry()), "Redactor returning null.");
                        }
                        return Task.CompletedTask;
                    })
                });
        }

        #endregion
    }
}
