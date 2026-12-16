# Operations

## Monitoring the queue

```csharp
long pending = log.GetPendingCount();              // all targets
long forSiem = log.GetPendingCount("siem");        // one target
long dead = log.GetDeadLetterCount();
List<string> orphans = log.GetOrphanedTargetGuids();
```

Orphans are pending records whose target GUID is not registered. They usually mean a target was renamed or given a random GUID. Re-register the target with its old GUID to deliver them, or call `PurgeOrphanedEntries()` to delete them.

## Events

| Event | Raised |
|---|---|
| `EntryDelivered` | After a successful delivery. |
| `EntrySendFailure` | After each failed attempt. `Exception` is set when the target threw or timed out. |
| `EntryEvicted` | When a record exhausts its attempts. `Target` identifies the target that gave up. |

Handlers run on the emitter, so keep them fast. Exceptions thrown by handlers are logged and ignored.

## Dead letters

```csharp
foreach (AuditLogModel d in log.GetDeadLetters(new AuditLogQuery { TargetGUID = "siem", MaxResults = 50 }))
    Console.WriteLine($"{d.GUID} {d.Type} evicted {d.EvictedUtc:u}: {d.LastError}");

log.RequeueDeadLetter(guid);                   // every target's copy, attempts reset
log.RequeueDeadLetter(guid, "siem", 10);       // one target, custom attempts
log.PurgeDeadLetters(DateTime.UtcNow.AddDays(-30));
```

Requeued records go to the back of the target's queue. Set `DeadLetterRetention` to purge old dead letters automatically.

## History

With `RetainHistory = true`, delivered records are kept and can be queried:

```csharp
var denied = log.QueryHistory(new AuditLogQuery
{
    Result = EventResult.Denied,
    IdentityContains = "alice",
    CreatedAfterUtc = DateTime.UtcNow.AddDays(-1),
    MaxResults = 100
});
```

Filters are combined with AND. Results are newest first; page through them with `Skip` and `MaxResults`. History has one row per event per target. `ToAuditLogEntry()` converts a record back into an entry. Set `HistoryRetention` to bound the table's size.

## Metrics and tracing

OpenAuditLog publishes through `System.Diagnostics.Metrics` and `ActivitySource`, so it works with OpenTelemetry without extra dependencies:

```csharp
builder.Services.AddOpenTelemetry()
    .WithMetrics(m => m.AddMeter(AuditLogTelemetry.MeterName))
    .WithTracing(t => t.AddSource(AuditLogTelemetry.ActivitySourceName));
```

| Instrument | Type | Tags |
|---|---|---|
| `openauditlog.events.added` | Counter | |
| `openauditlog.deliveries.succeeded` | Counter | `target` |
| `openauditlog.deliveries.failed` | Counter | `target` |
| `openauditlog.entries.evicted` | Counter | `target` |
| `openauditlog.delivery.duration` | Histogram (ms) | `target`, `outcome` |
| `openauditlog.entries.pending` | Observable gauge | |

Each delivery produces an `OpenAuditLog.Deliver` activity tagged with `openauditlog.event.guid`, `openauditlog.target.name`, `openauditlog.target.guid` and `openauditlog.attempt`. Its status is `Error` when the attempt fails.

Useful alerts: sustained growth of `entries.pending`, any increase in `entries.evicted`, and a rising `deliveries.failed` rate for a single target.

## Running without the background emitter

For batch jobs, serverless functions or tests, set `StartEmitter = false` and drive delivery yourself:

```csharp
options.StartEmitter = false;
using var log = new AuditLog(options);
// ... AddEvent ...
await log.FlushAsync(cancellationToken);   // deliver everything that is due
```

## Database maintenance

- The SQLite database uses WAL journaling, so the `-wal` and `-shm` files next to it are normal. Back up all three, or use the SQLite backup API.
- Only one `AuditLog` instance should use a database file at a time.
- File permissions are your responsibility. The database contains event payloads, so restrict access and use full-disk encryption where required. Field-level encryption at rest is not built in. Use a `Redactor` to keep sensitive values out of the database entirely.
