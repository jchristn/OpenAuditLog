namespace OpenAuditLog.Integrity
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Security.Cryptography;
    using System.Text;

    /// <summary>
    /// Computes and verifies tamper-evident hash chains over audit log entries.
    /// </summary>
    public static class AuditLogIntegrity
    {
        #region Public-Methods

        /// <summary>
        /// Compute the integrity hash of an entry, using its <see cref="AuditLogEntry.Sequence"/> and <see cref="AuditLogEntry.PreviousHash"/>.
        /// </summary>
        /// <param name="entry">Entry.</param>
        /// <param name="key">Optional HMAC key; when null or empty plain SHA-256 is used.</param>
        /// <returns>Lower-case hexadecimal hash.</returns>
        public static string ComputeHash(AuditLogEntry entry, string key = null)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            return ComputeHash(new AuditLogModel(entry), key);
        }

        /// <summary>
        /// Compute the integrity hash of a persisted record, using its <see cref="AuditLogModel.Sequence"/> and <see cref="AuditLogModel.PreviousHash"/>.
        /// </summary>
        /// <param name="model">Record.</param>
        /// <param name="key">Optional HMAC key; when null or empty plain SHA-256 is used.</param>
        /// <returns>Lower-case hexadecimal hash.</returns>
        public static string ComputeHash(AuditLogModel model, string key = null)
        {
            if (model == null) throw new ArgumentNullException(nameof(model));

            byte[] data = Encoding.UTF8.GetBytes(Canonicalize(model));

            if (String.IsNullOrEmpty(key))
            {
                using (SHA256 sha = SHA256.Create())
                {
                    return Common.ToHex(sha.ComputeHash(data));
                }
            }

            using (HMACSHA256 hmac = new HMACSHA256(Encoding.UTF8.GetBytes(key)))
            {
                return Common.ToHex(hmac.ComputeHash(data));
            }
        }

        /// <summary>
        /// Verify a contiguous run of chained entries, for example everything a downstream system received.
        /// Per-target copies of the same event (same GUID) are de-duplicated.  Checks that every hash recomputes,
        /// that each entry links to its predecessor, and that no sequence numbers are missing.
        /// </summary>
        /// <param name="entries">Entries, in any order.</param>
        /// <param name="key">HMAC key used when the entries were written, if any.</param>
        /// <returns>Verification result.</returns>
        public static IntegrityVerificationResult Verify(IEnumerable<AuditLogEntry> entries, string key = null)
        {
            if (entries == null) throw new ArgumentNullException(nameof(entries));

            IntegrityVerificationResult result = new IntegrityVerificationResult();

            List<AuditLogEntry> ordered = entries
                .Where(e => e != null)
                .GroupBy(e => e.GUID)
                .Select(g => g.First())
                .OrderBy(e => e.Sequence)
                .ToList();

            AuditLogEntry previous = null;

            foreach (AuditLogEntry entry in ordered)
            {
                result.EntriesChecked++;

                if (String.IsNullOrEmpty(entry.Hash) || entry.Sequence < 1)
                {
                    result.Issues.Add(new IntegrityIssue(entry.Sequence, entry.GUID, "Entry is not part of an integrity chain."));
                    previous = entry;
                    continue;
                }

                string expected = ComputeHash(entry, key);
                if (!String.Equals(expected, entry.Hash, StringComparison.OrdinalIgnoreCase))
                {
                    result.Issues.Add(new IntegrityIssue(entry.Sequence, entry.GUID, "Hash mismatch: the entry was modified or the key is wrong."));
                }

                if (previous != null)
                {
                    if (entry.Sequence != previous.Sequence + 1)
                    {
                        result.Issues.Add(new IntegrityIssue(entry.Sequence, entry.GUID,
                            "Sequence gap: expected " + (previous.Sequence + 1).ToString(CultureInfo.InvariantCulture) + ", entries are missing."));
                    }
                    else if (!String.Equals(entry.PreviousHash, previous.Hash, StringComparison.OrdinalIgnoreCase))
                    {
                        result.Issues.Add(new IntegrityIssue(entry.Sequence, entry.GUID, "Chain break: previous hash does not match the preceding entry."));
                    }
                }

                previous = entry;
            }

            return result;
        }

        #endregion

        #region Private-Methods

        private static string Canonicalize(AuditLogModel m)
        {
            StringBuilder sb = new StringBuilder();
            Append(sb, "v1");
            Append(sb, m.Sequence.ToString(CultureInfo.InvariantCulture));
            Append(sb, m.PreviousHash);
            Append(sb, m.GUID);
            Append(sb, Common.FormatDate(m.CreatedUtc));
            Append(sb, m.Type);
            Append(sb, m.Result.ToString());
            Append(sb, m.ContentLength.ToString(CultureInfo.InvariantCulture));
            Append(sb, m.Identity);
            Append(sb, m.Source);
            Append(sb, m.Target);
            Append(sb, m.Resource);
            Append(sb, m.Metadata);
            return sb.ToString();
        }

        private static void Append(StringBuilder sb, string value)
        {
            // Length-prefix each field so field boundaries are unambiguous; -1 distinguishes null from empty.
            if (value == null)
            {
                sb.Append("-1:");
            }
            else
            {
                sb.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
            }

            sb.Append('|');
        }

        #endregion
    }

    /// <summary>
    /// The head of an integrity chain.
    /// </summary>
    public class ChainState
    {
        /// <summary>
        /// Sequence number of the most recent event.
        /// </summary>
        public long Sequence { get; set; } = 0;

        /// <summary>
        /// Hash of the most recent event.
        /// </summary>
        public string Hash { get; set; } = null;
    }

    /// <summary>
    /// Result of verifying an integrity chain.
    /// </summary>
    public class IntegrityVerificationResult
    {
        /// <summary>
        /// True when no issues were found.
        /// </summary>
        public bool IsValid
        {
            get { return Issues.Count == 0; }
        }

        /// <summary>
        /// Number of distinct events checked.
        /// </summary>
        public int EntriesChecked { get; set; } = 0;

        /// <summary>
        /// Problems found.
        /// </summary>
        public List<IntegrityIssue> Issues { get; } = new List<IntegrityIssue>();
    }

    /// <summary>
    /// A single integrity problem.
    /// </summary>
    public class IntegrityIssue
    {
        /// <summary>
        /// Sequence number of the affected entry.
        /// </summary>
        public long Sequence { get; }

        /// <summary>
        /// GUID of the affected entry.
        /// </summary>
        public string GUID { get; }

        /// <summary>
        /// Description.
        /// </summary>
        public string Reason { get; }

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="sequence">Sequence.</param>
        /// <param name="guid">GUID.</param>
        /// <param name="reason">Reason.</param>
        public IntegrityIssue(long sequence, string guid, string reason)
        {
            Sequence = sequence;
            GUID = guid;
            Reason = reason;
        }

        /// <inheritdoc />
        public override string ToString()
        {
            return "#" + Sequence.ToString(CultureInfo.InvariantCulture) + " " + GUID + ": " + Reason;
        }
    }
}
