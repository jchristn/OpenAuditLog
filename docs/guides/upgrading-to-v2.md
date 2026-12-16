# Upgrading from 1.x to 2.0

Most 1.x code compiles and runs unchanged. Existing databases are migrated in place on first open: pending events are kept, including their attempt counts. Review the behavior changes below.

## Behavior changes

| 1.x | 2.0 | What to do |
|---|---|---|
| `AddEvent` with no registered targets silently dropped the event. | Throws `InvalidOperationException`. | Register targets before adding events, or pass `targetGuids` explicitly to persist events for targets registered later. |
| A target that **threw** was retried forever and never evicted. | Exceptions count as failed attempts; the entry is evicted after `MaxAttempts`. | Nothing, unless you relied on infinite retries. Raise `MaxAttempts` if needed. |
| Evicted entries were deleted. | Moved to a dead-letter table. | Use `GetDeadLetters` / `RequeueDeadLetter` / `PurgeDeadLetters`, set `DeadLetterRetention`, or set `EnableDeadLetter = false` to keep the old behavior. |
| Pending entries for a target that wasn't registered were deleted on the next pass (this lost events at startup). | Kept until the target is registered. | Use `GetOrphanedTargetGuids` / `PurgeOrphanedEntries` to manage leftovers. Give targets stable GUIDs. |
| Failed entries were retried every `IntervalMs`. | Exponential backoff: 1s, 2s, 4s … up to 5 minutes, ±20% jitter. | Tune `AuditLogOptions.Retry`. `InitialDelayMs = 0` retries on the next run. |
| A failing entry did not stop later entries. | Per-target order is preserved; a failing entry blocks later entries **for that target** until it succeeds or is evicted. | Set `PreserveOrder = false` for the old behavior. |
| Targets were processed one after another. | Each target has its own worker; a slow target no longer delays the others. Built-in network targets default to a 30-second `Timeout`. | Make sure target delegates are thread-safe if they share state. |
| The emitter waited `IntervalMs` between every pass. | It wakes immediately on `AddEvent` and drains backlogs without waiting. | Nothing. |
| `Dispose` signalled the emitter and returned immediately, leaving the database open. | `Dispose` waits up to `ShutdownTimeoutMs` for in-flight delivery and closes the database. | Nothing. Call `FlushAsync` before disposing to drain the queue. |
| `EntryEvicted` had a null `Target`. | `Target` is the target that gave up. | Nothing. |

## API changes

- **Removed:** the console helpers `Common.InputBoolean`, `InputString`, `InputInteger` and `InputStringList`. They were unrelated to auditing. Copy them from the 1.x source if you used them.
- **Changed:** `AuditLogModel` no longer carries WatsonORM attributes; `Id` is `long`, and it has new fields (`NextAttemptUtc`, `LastError`, `Sequence`, `Hash`, `PreviousHash`, `DeliveredUtc`, `EvictedUtc`).
- **Changed:** `AddEvent(AuditLogEntry, List<string>, int?)` is now `AddEvent(AuditLogEntry, IEnumerable<string>, int?)`. This is source compatible but not binary compatible, so recompile.
- **Changed:** `RemoveTarget(string)` gained an optional `deletePending` parameter (default `true`, the old behavior).
- **Added:** `IAuditLog`, `AuditLogOptions`, async targets (`AuditLogTarget.FromAsync`, `AsyncAction`, `Timeout`), `ProcessPendingAsync`, `FlushAsync`, `DisposeAsync`, history, dead letters, integrity, redaction, built-in targets, formatters, pluggable stores, metrics and tracing, `ILoggerFactory`, and `AddOpenAuditLog` for dependency injection.

## Dependencies

- WatsonORM (and DatabaseWrapper and ExpressionTree, which it pulled in) has been removed; storage uses `Microsoft.Data.Sqlite` directly.
- New: `Microsoft.Extensions.Logging.Abstractions`, `Microsoft.Extensions.DependencyInjection.Abstractions`, `Microsoft.Extensions.Options` (+ `ConfigurationExtensions`), and `System.Diagnostics.DiagnosticSource` (netstandard2.1 and net462 only).
- Targets are unchanged: netstandard2.1, net462, net8.0 and net10.0. The net8.0 build uses the 10.x Microsoft packages, and the other targets use 11.x.
