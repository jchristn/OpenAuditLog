# Tamper-evident integrity

With integrity enabled, every event joins a hash chain. Each event records a sequence number, the hash of the previous event, and its own hash. Anyone holding the delivered events can then detect a modified, deleted, inserted or reordered event.

```csharp
options.Integrity.Enabled = true;
options.Integrity.Key = secretFromVault;   // optional but recommended
```

| Field | Meaning |
|---|---|
| `Sequence` | 1, 2, 3, … with no gaps, across restarts. The chain head is stored in the database. |
| `PreviousHash` | `Hash` of the event with `Sequence - 1` (null for the first event). |
| `Hash` | Lower-case hex SHA-256 of the event, or HMAC-SHA-256 when `Key` is set. |

The hash covers the sequence, previous hash, GUID, creation time (microsecond precision), type, result, content length, and the JSON of identity, source, target, resource and metadata. It does **not** cover delivery details (target, attempts), so every target receives an identical hash for the same event.

`AddEvent` also writes `Sequence`, `Hash` and `PreviousHash` back onto the entry you passed in.

## Verifying

Collect what a downstream system received, in any order, then verify:

```csharp
using OpenAuditLog.Integrity;

IntegrityVerificationResult result = AuditLogIntegrity.Verify(entries, key);
if (!result.IsValid)
{
    foreach (IntegrityIssue issue in result.Issues)
        Console.WriteLine(issue);   // e.g. "#42 3f2c…: Sequence gap: expected 41, entries are missing."
}
```

`Verify` de-duplicates per-target copies by GUID. It reports:

- **Hash mismatch.** The event's content changed, or the wrong key was used.
- **Sequence gap.** Events are missing.
- **Chain break.** `PreviousHash` doesn't match the preceding event.
- **Not part of an integrity chain.** The entry has no hash.

Entries survive JSON transport. For example, the body a `WebhookTarget` posts can be deserialized with `System.Text.Json` into `AuditLogEntry` and verified. To check a single entry, use `AuditLogIntegrity.ComputeHash(entry, key)`.

## Choosing SHA-256 or HMAC

- **SHA-256 (no key)** detects accidental corruption and tampering by anyone who cannot recompute the whole chain. Someone with write access to every copy can rebuild a consistent chain.
- **HMAC-SHA-256 (with key)** also prevents forgery by anyone without the key. Keep the key out of the audit destination and out of source control, and rotate it by starting a new database.

## Limits

- The chain proves the integrity of the events it contains. Verify a contiguous range, and compare the latest `Sequence` you hold with what the producer reports, to detect truncation of the tail.
- Events that are dead-lettered and later purged leave a gap for the affected target. Requeue dead letters rather than purging them when you need a complete chain at every destination.
- Integrity chaining assumes a single `AuditLog` instance writes to a database at a time.
