namespace OpenAuditLog.Storage
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Text;
    using Microsoft.Data.Sqlite;
    using OpenAuditLog.Integrity;

    /// <summary>
    /// SQLite-backed store.  Compatible with databases created by OpenAuditLog v1.x, which are migrated in place on first open.
    /// Uses WAL journaling with full synchronous commits so an acknowledged AddEvent survives a crash.
    /// </summary>
    public class SqliteAuditLogStore : IAuditLogStore
    {
        #region Public-Members

        /// <summary>
        /// Database filename.
        /// </summary>
        public string Filename { get; }

        /// <summary>
        /// Current schema version written to PRAGMA user_version.
        /// </summary>
        public const int SchemaVersion = 2;

        #endregion

        #region Private-Members

        private const string Columns = "guid, targetguid, identity, source, target, resource, type, result, len, md, attempts, maxattempts, createdutc, nextattemptutc, lasterror, seq, hash, prevhash";

        private const string RecordColumnDefinitions =
            "`guid` VARCHAR(64) COLLATE NOCASE NOT NULL, " +
            "`targetguid` VARCHAR(64) COLLATE NOCASE NOT NULL, " +
            "`identity` BLOB, `source` BLOB, `target` BLOB, `resource` BLOB, " +
            "`type` VARCHAR(64) COLLATE NOCASE, `result` VARCHAR(32) COLLATE NOCASE, `len` BIGINT, `md` BLOB, " +
            "`attempts` INTEGER NOT NULL, `maxattempts` INTEGER NOT NULL, `createdutc` TEXT NOT NULL, " +
            "`nextattemptutc` TEXT, `lasterror` TEXT, `seq` INTEGER NOT NULL DEFAULT 0, `hash` TEXT, `prevhash` TEXT";

        private static readonly KeyValuePair<string, string>[] _MigratedColumns = new KeyValuePair<string, string>[]
        {
            new KeyValuePair<string, string>("nextattemptutc", "TEXT"),
            new KeyValuePair<string, string>("lasterror", "TEXT"),
            new KeyValuePair<string, string>("seq", "INTEGER NOT NULL DEFAULT 0"),
            new KeyValuePair<string, string>("hash", "TEXT"),
            new KeyValuePair<string, string>("prevhash", "TEXT")
        };

        private readonly object _Lock = new object();
        private SqliteConnection _Connection = null;
        private bool _Disposed = false;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="filename">Database filename.</param>
        public SqliteAuditLogStore(string filename)
        {
            if (String.IsNullOrEmpty(filename)) throw new ArgumentNullException(nameof(filename));
            Filename = filename;
        }

        #endregion

        #region Public-Methods

        /// <inheritdoc />
        public void Initialize()
        {
            lock (_Lock)
            {
                ThrowIfDisposed();
                if (_Connection != null) return;

                SqliteConnectionStringBuilder csb = new SqliteConnectionStringBuilder
                {
                    DataSource = Filename,
                    Mode = SqliteOpenMode.ReadWriteCreate,
                    Pooling = false
                };

                _Connection = new SqliteConnection(csb.ToString());
                _Connection.Open();

                Execute("PRAGMA journal_mode=WAL;");
                Execute("PRAGMA synchronous=FULL;");
                Execute("PRAGMA busy_timeout=5000;");

                using (SqliteTransaction tx = _Connection.BeginTransaction())
                {
                    if (TableExists("entries", tx))
                    {
                        HashSet<string> existing = GetColumns("entries", tx);
                        foreach (KeyValuePair<string, string> col in _MigratedColumns)
                        {
                            if (!existing.Contains(col.Key)) Execute("ALTER TABLE `entries` ADD COLUMN `" + col.Key + "` " + col.Value + ";", tx);
                        }
                    }
                    else
                    {
                        Execute("CREATE TABLE `entries` (`id` INTEGER PRIMARY KEY AUTOINCREMENT NOT NULL, " + RecordColumnDefinitions + ");", tx);
                    }

                    Execute("CREATE TABLE IF NOT EXISTS `history` (`id` INTEGER PRIMARY KEY AUTOINCREMENT NOT NULL, " + RecordColumnDefinitions + ", `deliveredutc` TEXT NOT NULL);", tx);
                    Execute("CREATE TABLE IF NOT EXISTS `deadletter` (`id` INTEGER PRIMARY KEY AUTOINCREMENT NOT NULL, " + RecordColumnDefinitions + ", `evictedutc` TEXT NOT NULL);", tx);
                    Execute("CREATE TABLE IF NOT EXISTS `chain` (`id` INTEGER PRIMARY KEY CHECK (`id` = 1), `seq` INTEGER NOT NULL, `hash` TEXT);", tx);

                    Execute("CREATE INDEX IF NOT EXISTS `idx_entries_target_id` ON `entries` (`targetguid`, `id`);", tx);
                    Execute("CREATE INDEX IF NOT EXISTS `idx_entries_guid` ON `entries` (`guid`);", tx);
                    Execute("CREATE INDEX IF NOT EXISTS `idx_history_guid` ON `history` (`guid`);", tx);
                    Execute("CREATE INDEX IF NOT EXISTS `idx_history_created` ON `history` (`createdutc`);", tx);
                    Execute("CREATE INDEX IF NOT EXISTS `idx_history_delivered` ON `history` (`deliveredutc`);", tx);
                    Execute("CREATE INDEX IF NOT EXISTS `idx_deadletter_guid` ON `deadletter` (`guid`);", tx);
                    Execute("CREATE INDEX IF NOT EXISTS `idx_deadletter_target` ON `deadletter` (`targetguid`);", tx);

                    Execute("PRAGMA user_version=" + SchemaVersion.ToString(CultureInfo.InvariantCulture) + ";", tx);
                    tx.Commit();
                }
            }
        }

        /// <inheritdoc />
        public ChainState GetChainHead()
        {
            lock (_Lock)
            {
                EnsureOpen();
                using (SqliteCommand cmd = Command("SELECT `seq`, `hash` FROM `chain` WHERE `id` = 1;"))
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    if (!reader.Read()) return null;
                    return new ChainState
                    {
                        Sequence = reader.GetInt64(0),
                        Hash = reader.IsDBNull(1) ? null : reader.GetString(1)
                    };
                }
            }
        }

        /// <inheritdoc />
        public void Insert(IReadOnlyList<AuditLogModel> records, ChainState chainHead)
        {
            if (records == null) throw new ArgumentNullException(nameof(records));

            lock (_Lock)
            {
                EnsureOpen();
                using (SqliteTransaction tx = _Connection.BeginTransaction())
                {
                    foreach (AuditLogModel record in records)
                    {
                        record.Id = InsertRecord("entries", record, null, null, tx);
                    }

                    if (chainHead != null)
                    {
                        using (SqliteCommand cmd = Command(
                            "INSERT INTO `chain` (`id`, `seq`, `hash`) VALUES (1, @seq, @hash) " +
                            "ON CONFLICT(`id`) DO UPDATE SET `seq` = excluded.`seq`, `hash` = excluded.`hash`;", tx))
                        {
                            cmd.Parameters.AddWithValue("@seq", chainHead.Sequence);
                            cmd.Parameters.AddWithValue("@hash", (object)chainHead.Hash ?? DBNull.Value);
                            cmd.ExecuteNonQuery();
                        }
                    }

                    tx.Commit();
                }
            }
        }

        /// <inheritdoc />
        public List<AuditLogModel> SelectPending(string targetGuid, int max, DateTime? dueBy)
        {
            if (String.IsNullOrEmpty(targetGuid)) throw new ArgumentNullException(nameof(targetGuid));
            if (max < 1) throw new ArgumentOutOfRangeException(nameof(max));

            lock (_Lock)
            {
                EnsureOpen();
                string sql = "SELECT `id`, " + Columns + " FROM `entries` WHERE `targetguid` = @target";
                if (dueBy != null) sql += " AND (`nextattemptutc` IS NULL OR `nextattemptutc` <= @due)";
                sql += " ORDER BY `id` ASC LIMIT @max;";

                using (SqliteCommand cmd = Command(sql))
                {
                    cmd.Parameters.AddWithValue("@target", targetGuid);
                    if (dueBy != null) cmd.Parameters.AddWithValue("@due", Common.FormatDate(dueBy.Value));
                    cmd.Parameters.AddWithValue("@max", max);
                    return ReadRecords(cmd, null);
                }
            }
        }

        /// <inheritdoc />
        public void UpdateAttempt(AuditLogModel record)
        {
            if (record == null) throw new ArgumentNullException(nameof(record));

            lock (_Lock)
            {
                EnsureOpen();
                using (SqliteCommand cmd = Command("UPDATE `entries` SET `attempts` = @attempts, `nextattemptutc` = @next, `lasterror` = @err WHERE `id` = @id;"))
                {
                    cmd.Parameters.AddWithValue("@attempts", record.Attempts);
                    cmd.Parameters.AddWithValue("@next", record.NextAttemptUtc != null ? (object)Common.FormatDate(record.NextAttemptUtc.Value) : DBNull.Value);
                    cmd.Parameters.AddWithValue("@err", (object)record.LastError ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@id", record.Id);
                    cmd.ExecuteNonQuery();
                }
            }
        }

        /// <inheritdoc />
        public void CompleteDelivery(AuditLogModel record, DateTime deliveredUtc, bool retainHistory)
        {
            MoveRecord(record, retainHistory ? "history" : null, "deliveredutc", deliveredUtc);
        }

        /// <inheritdoc />
        public void Evict(AuditLogModel record, DateTime evictedUtc, bool deadLetter)
        {
            MoveRecord(record, deadLetter ? "deadletter" : null, "evictedutc", evictedUtc);
        }

        /// <inheritdoc />
        public int DeletePending(string guid, string targetGuid)
        {
            if (String.IsNullOrEmpty(guid)) throw new ArgumentNullException(nameof(guid));

            lock (_Lock)
            {
                EnsureOpen();
                string sql = "DELETE FROM `entries` WHERE `guid` = @guid";
                if (!String.IsNullOrEmpty(targetGuid)) sql += " AND `targetguid` = @target";
                using (SqliteCommand cmd = Command(sql + ";"))
                {
                    cmd.Parameters.AddWithValue("@guid", guid);
                    if (!String.IsNullOrEmpty(targetGuid)) cmd.Parameters.AddWithValue("@target", targetGuid);
                    return cmd.ExecuteNonQuery();
                }
            }
        }

        /// <inheritdoc />
        public int DeletePendingForTarget(string targetGuid)
        {
            if (String.IsNullOrEmpty(targetGuid)) throw new ArgumentNullException(nameof(targetGuid));

            lock (_Lock)
            {
                EnsureOpen();
                using (SqliteCommand cmd = Command("DELETE FROM `entries` WHERE `targetguid` = @target;"))
                {
                    cmd.Parameters.AddWithValue("@target", targetGuid);
                    return cmd.ExecuteNonQuery();
                }
            }
        }

        /// <inheritdoc />
        public int DeletePendingExcept(ICollection<string> knownTargetGuids)
        {
            if (knownTargetGuids == null) throw new ArgumentNullException(nameof(knownTargetGuids));

            lock (_Lock)
            {
                EnsureOpen();
                using (SqliteCommand cmd = Command(String.Empty))
                {
                    if (knownTargetGuids.Count == 0)
                    {
                        cmd.CommandText = "DELETE FROM `entries`;";
                    }
                    else
                    {
                        List<string> names = new List<string>();
                        int i = 0;
                        foreach (string guid in knownTargetGuids)
                        {
                            string name = "@t" + i.ToString(CultureInfo.InvariantCulture);
                            names.Add(name);
                            cmd.Parameters.AddWithValue(name, guid);
                            i++;
                        }

                        cmd.CommandText = "DELETE FROM `entries` WHERE `targetguid` NOT IN (" + String.Join(", ", names) + ");";
                    }

                    return cmd.ExecuteNonQuery();
                }
            }
        }

        /// <inheritdoc />
        public long CountPending(string targetGuid)
        {
            return Count("entries", targetGuid);
        }

        /// <inheritdoc />
        public List<string> GetPendingTargetGuids()
        {
            lock (_Lock)
            {
                EnsureOpen();
                List<string> ret = new List<string>();
                using (SqliteCommand cmd = Command("SELECT DISTINCT `targetguid` FROM `entries`;"))
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read()) ret.Add(reader.GetString(0));
                }

                return ret;
            }
        }

        /// <inheritdoc />
        public List<AuditLogModel> QueryHistory(AuditLogQuery query)
        {
            return Query("history", "deliveredutc", query);
        }

        /// <inheritdoc />
        public int PurgeHistory(DateTime olderThanUtc)
        {
            return Purge("history", "deliveredutc", olderThanUtc);
        }

        /// <inheritdoc />
        public List<AuditLogModel> QueryDeadLetters(AuditLogQuery query)
        {
            return Query("deadletter", "evictedutc", query);
        }

        /// <inheritdoc />
        public long CountDeadLetters(string targetGuid)
        {
            return Count("deadletter", targetGuid);
        }

        /// <inheritdoc />
        public int RequeueDeadLetters(string guid, string targetGuid, int maxAttempts)
        {
            if (String.IsNullOrEmpty(guid)) throw new ArgumentNullException(nameof(guid));
            if (maxAttempts < 1) throw new ArgumentOutOfRangeException(nameof(maxAttempts));

            lock (_Lock)
            {
                EnsureOpen();
                string where = " WHERE `guid` = @guid" + (String.IsNullOrEmpty(targetGuid) ? "" : " AND `targetguid` = @target");

                using (SqliteTransaction tx = _Connection.BeginTransaction())
                {
                    int count;
                    using (SqliteCommand cmd = Command(
                        "INSERT INTO `entries` (" + Columns + ") " +
                        "SELECT guid, targetguid, identity, source, target, resource, type, result, len, md, 0, @max, createdutc, NULL, lasterror, seq, hash, prevhash " +
                        "FROM `deadletter`" + where + " ORDER BY `id` ASC;", tx))
                    {
                        cmd.Parameters.AddWithValue("@guid", guid);
                        cmd.Parameters.AddWithValue("@max", maxAttempts);
                        if (!String.IsNullOrEmpty(targetGuid)) cmd.Parameters.AddWithValue("@target", targetGuid);
                        count = cmd.ExecuteNonQuery();
                    }

                    using (SqliteCommand cmd = Command("DELETE FROM `deadletter`" + where + ";", tx))
                    {
                        cmd.Parameters.AddWithValue("@guid", guid);
                        if (!String.IsNullOrEmpty(targetGuid)) cmd.Parameters.AddWithValue("@target", targetGuid);
                        cmd.ExecuteNonQuery();
                    }

                    tx.Commit();
                    return count;
                }
            }
        }

        /// <inheritdoc />
        public int PurgeDeadLetters(DateTime? olderThanUtc)
        {
            if (olderThanUtc != null) return Purge("deadletter", "evictedutc", olderThanUtc.Value);

            lock (_Lock)
            {
                EnsureOpen();
                using (SqliteCommand cmd = Command("DELETE FROM `deadletter`;"))
                {
                    return cmd.ExecuteNonQuery();
                }
            }
        }

        /// <summary>
        /// Close the database.
        /// </summary>
        public void Dispose()
        {
            lock (_Lock)
            {
                if (_Disposed) return;
                _Disposed = true;

                if (_Connection != null)
                {
                    _Connection.Close();
                    _Connection.Dispose();
                    _Connection = null;
                }
            }
        }

        #endregion

        #region Private-Methods

        private void ThrowIfDisposed()
        {
            if (_Disposed) throw new ObjectDisposedException(nameof(SqliteAuditLogStore));
        }

        private void EnsureOpen()
        {
            ThrowIfDisposed();
            if (_Connection == null) throw new InvalidOperationException("The store has not been initialized.");
        }

        private SqliteCommand Command(string sql, SqliteTransaction tx = null)
        {
            SqliteCommand cmd = _Connection.CreateCommand();
            cmd.CommandText = sql;
            if (tx != null) cmd.Transaction = tx;
            return cmd;
        }

        private void Execute(string sql, SqliteTransaction tx = null)
        {
            using (SqliteCommand cmd = Command(sql, tx))
            {
                cmd.ExecuteNonQuery();
            }
        }

        private bool TableExists(string table, SqliteTransaction tx)
        {
            using (SqliteCommand cmd = Command("SELECT COUNT(*) FROM `sqlite_master` WHERE `type` = 'table' AND `name` = @name;", tx))
            {
                cmd.Parameters.AddWithValue("@name", table);
                return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
            }
        }

        private HashSet<string> GetColumns(string table, SqliteTransaction tx)
        {
            HashSet<string> ret = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (SqliteCommand cmd = Command("PRAGMA table_info(`" + table + "`);", tx))
            using (SqliteDataReader reader = cmd.ExecuteReader())
            {
                while (reader.Read()) ret.Add(reader.GetString(reader.GetOrdinal("name")));
            }

            return ret;
        }

        private long InsertRecord(string table, AuditLogModel r, string extraColumn, DateTime? extraValue, SqliteTransaction tx)
        {
            string columns = Columns + (extraColumn != null ? ", " + extraColumn : "");
            string values = "@guid, @targetguid, @identity, @source, @target, @resource, @type, @result, @len, @md, @attempts, @maxattempts, @createdutc, @next, @err, @seq, @hash, @prevhash"
                + (extraColumn != null ? ", @extra" : "");

            using (SqliteCommand cmd = Command("INSERT INTO `" + table + "` (" + columns + ") VALUES (" + values + "); SELECT last_insert_rowid();", tx))
            {
                cmd.Parameters.AddWithValue("@guid", r.GUID);
                cmd.Parameters.AddWithValue("@targetguid", r.TargetGUID);
                cmd.Parameters.AddWithValue("@identity", (object)r.Identity ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@source", (object)r.Source ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@target", (object)r.Target ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@resource", (object)r.Resource ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@type", (object)r.Type ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@result", r.Result.ToString());
                cmd.Parameters.AddWithValue("@len", r.ContentLength);
                cmd.Parameters.AddWithValue("@md", (object)r.Metadata ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@attempts", r.Attempts);
                cmd.Parameters.AddWithValue("@maxattempts", r.MaxAttempts);
                cmd.Parameters.AddWithValue("@createdutc", Common.FormatDate(r.CreatedUtc));
                cmd.Parameters.AddWithValue("@next", r.NextAttemptUtc != null ? (object)Common.FormatDate(r.NextAttemptUtc.Value) : DBNull.Value);
                cmd.Parameters.AddWithValue("@err", (object)r.LastError ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@seq", r.Sequence);
                cmd.Parameters.AddWithValue("@hash", (object)r.Hash ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@prevhash", (object)r.PreviousHash ?? DBNull.Value);
                if (extraColumn != null) cmd.Parameters.AddWithValue("@extra", Common.FormatDate(extraValue.Value));
                return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            }
        }

        private void MoveRecord(AuditLogModel record, string destinationTable, string timestampColumn, DateTime timestamp)
        {
            if (record == null) throw new ArgumentNullException(nameof(record));

            lock (_Lock)
            {
                EnsureOpen();
                using (SqliteTransaction tx = _Connection.BeginTransaction())
                {
                    int removed;
                    using (SqliteCommand cmd = Command("DELETE FROM `entries` WHERE `id` = @id;", tx))
                    {
                        cmd.Parameters.AddWithValue("@id", record.Id);
                        removed = cmd.ExecuteNonQuery();
                    }

                    // If the pending row was deleted meanwhile (RemoveEvent / RemoveTarget), do not resurrect it.
                    if (removed > 0 && destinationTable != null) InsertRecord(destinationTable, record, timestampColumn, timestamp, tx);

                    tx.Commit();
                }
            }
        }

        private long Count(string table, string targetGuid)
        {
            lock (_Lock)
            {
                EnsureOpen();
                string sql = "SELECT COUNT(*) FROM `" + table + "`";
                if (!String.IsNullOrEmpty(targetGuid)) sql += " WHERE `targetguid` = @target";
                using (SqliteCommand cmd = Command(sql + ";"))
                {
                    if (!String.IsNullOrEmpty(targetGuid)) cmd.Parameters.AddWithValue("@target", targetGuid);
                    return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
                }
            }
        }

        private int Purge(string table, string timestampColumn, DateTime olderThanUtc)
        {
            lock (_Lock)
            {
                EnsureOpen();
                using (SqliteCommand cmd = Command("DELETE FROM `" + table + "` WHERE `" + timestampColumn + "` < @cutoff;"))
                {
                    cmd.Parameters.AddWithValue("@cutoff", Common.FormatDate(olderThanUtc));
                    return cmd.ExecuteNonQuery();
                }
            }
        }

        private List<AuditLogModel> Query(string table, string timestampColumn, AuditLogQuery query)
        {
            if (query == null) query = new AuditLogQuery();

            lock (_Lock)
            {
                EnsureOpen();
                using (SqliteCommand cmd = Command(String.Empty))
                {
                    List<string> where = new List<string>();

                    if (!String.IsNullOrEmpty(query.GUID))
                    {
                        where.Add("`guid` = @guid");
                        cmd.Parameters.AddWithValue("@guid", query.GUID);
                    }

                    if (!String.IsNullOrEmpty(query.TargetGUID))
                    {
                        where.Add("`targetguid` = @target");
                        cmd.Parameters.AddWithValue("@target", query.TargetGUID);
                    }

                    if (!String.IsNullOrEmpty(query.Type))
                    {
                        where.Add("`type` = @type");
                        cmd.Parameters.AddWithValue("@type", query.Type);
                    }

                    if (query.Result != null)
                    {
                        where.Add("`result` = @result");
                        cmd.Parameters.AddWithValue("@result", query.Result.Value.ToString());
                    }

                    if (query.CreatedAfterUtc != null)
                    {
                        where.Add("`createdutc` >= @after");
                        cmd.Parameters.AddWithValue("@after", Common.FormatDate(query.CreatedAfterUtc.Value));
                    }

                    if (query.CreatedBeforeUtc != null)
                    {
                        where.Add("`createdutc` < @before");
                        cmd.Parameters.AddWithValue("@before", Common.FormatDate(query.CreatedBeforeUtc.Value));
                    }

                    if (!String.IsNullOrEmpty(query.IdentityContains))
                    {
                        where.Add("`identity` LIKE @identity ESCAPE '\\'");
                        cmd.Parameters.AddWithValue("@identity", "%" + EscapeLike(query.IdentityContains) + "%");
                    }

                    if (!String.IsNullOrEmpty(query.MetadataContains))
                    {
                        where.Add("`md` LIKE @md ESCAPE '\\'");
                        cmd.Parameters.AddWithValue("@md", "%" + EscapeLike(query.MetadataContains) + "%");
                    }

                    StringBuilder sql = new StringBuilder();
                    sql.Append("SELECT `id`, ").Append(Columns).Append(", `").Append(timestampColumn).Append("` FROM `").Append(table).Append('`');
                    if (where.Count > 0) sql.Append(" WHERE ").Append(String.Join(" AND ", where));
                    sql.Append(" ORDER BY `id` DESC LIMIT @max OFFSET @skip;");

                    cmd.CommandText = sql.ToString();
                    cmd.Parameters.AddWithValue("@max", query.MaxResults);
                    cmd.Parameters.AddWithValue("@skip", query.Skip);
                    return ReadRecords(cmd, timestampColumn);
                }
            }
        }

        private static string EscapeLike(string value)
        {
            return value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
        }

        private static List<AuditLogModel> ReadRecords(SqliteCommand cmd, string timestampColumn)
        {
            List<AuditLogModel> ret = new List<AuditLogModel>();

            using (SqliteDataReader reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    AuditLogModel m = new AuditLogModel();
                    m.Id = reader.GetInt64(reader.GetOrdinal("id"));
                    m.GUID = GetString(reader, "guid");
                    m.TargetGUID = GetString(reader, "targetguid");
                    m.Identity = GetString(reader, "identity");
                    m.Source = GetString(reader, "source");
                    m.Target = GetString(reader, "target");
                    m.Resource = GetString(reader, "resource");
                    m.Type = GetString(reader, "type");
                    m.Result = ParseResult(GetString(reader, "result"));
                    m.ContentLength = GetInt64(reader, "len");
                    m.Metadata = GetString(reader, "md");
                    m.Attempts = (int)GetInt64(reader, "attempts");
                    m.MaxAttempts = (int)GetInt64(reader, "maxattempts");
                    m.CreatedUtc = Common.ParseDate(GetString(reader, "createdutc"));
                    string next = GetString(reader, "nextattemptutc");
                    m.NextAttemptUtc = String.IsNullOrEmpty(next) ? (DateTime?)null : Common.ParseDate(next);
                    m.LastError = GetString(reader, "lasterror");
                    m.Sequence = GetInt64(reader, "seq");
                    m.Hash = GetString(reader, "hash");
                    m.PreviousHash = GetString(reader, "prevhash");

                    if (timestampColumn != null)
                    {
                        DateTime ts = Common.ParseDate(GetString(reader, timestampColumn));
                        if (timestampColumn == "deliveredutc") m.DeliveredUtc = ts;
                        else m.EvictedUtc = ts;
                    }

                    ret.Add(m);
                }
            }

            return ret;
        }

        private static string GetString(SqliteDataReader reader, string column)
        {
            int ordinal = reader.GetOrdinal(column);
            if (reader.IsDBNull(ordinal)) return null;
            object value = reader.GetValue(ordinal);
            if (value is byte[] bytes) return Encoding.UTF8.GetString(bytes);
            return Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        private static long GetInt64(SqliteDataReader reader, string column)
        {
            int ordinal = reader.GetOrdinal(column);
            if (reader.IsDBNull(ordinal)) return 0;
            return reader.GetInt64(ordinal);
        }

        private static EventResult ParseResult(string value)
        {
            if (String.IsNullOrEmpty(value)) return EventResult.Unknown;
            if (Enum.TryParse(value, true, out EventResult result)) return result;
            return EventResult.Unknown;
        }

        #endregion
    }
}
