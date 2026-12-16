# Configuration

All settings live on `AuditLogOptions`. Pass an instance to `new AuditLog(options)`, or configure it through dependency injection.

## Options reference

| Option | Default | Description |
|---|---|---|
| `DatabaseFilename` | `auditlog.db` | SQLite file used when no custom store is supplied. |
| `IntervalMs` | `5000` | Maximum time between emitter wake-ups. The emitter also wakes as soon as an event is added. |
| `BatchSize` | `100` | Maximum records a target processes per run. |
| `MaxAttempts` | `5` | Default delivery attempts per target before eviction. Override per event with `AddEvent(entry, targets, maxAttempts)`. |
| `Retry.InitialDelayMs` | `1000` | Delay after the first failure. `0` retries on the next run. |
| `Retry.Multiplier` | `2.0` | Growth factor applied after each further failure. |
| `Retry.MaxDelayMs` | `300000` | Upper bound on the delay. |
| `Retry.JitterRatio` | `0.2` | Random jitter as a fraction of the delay (±20%). |
| `PreserveOrder` | `true` | Deliver to each target strictly in insertion order. See [Architecture](architecture.md). |
| `EnableDeadLetter` | `true` | Move exhausted records to the dead-letter table instead of deleting them. |
| `DeadLetterRetention` | `null` | Delete dead letters older than this. `null` keeps them indefinitely. |
| `RetainHistory` | `false` | Copy delivered records to a queryable history table. |
| `HistoryRetention` | `null` | Delete history older than this. `null` keeps it indefinitely. |
| `Integrity.Enabled` | `false` | Enable tamper-evident hash chaining. See [Integrity](integrity.md). |
| `Integrity.Key` | `null` | Secret for HMAC-SHA-256. Without a key, plain SHA-256 is used. |
| `StartEmitter` | `true` | Start the background emitter. Set `false` to drive delivery with `ProcessPendingAsync` / `FlushAsync`. |
| `ShutdownTimeoutMs` | `30000` | Total time `Dispose` waits for in-flight deliveries. |
| `Redactor` | `null` | `Func<AuditLogEntry, AuditLogEntry>` applied before persistence. See [Redaction](#redaction). |
| `UtcNow` | `DateTime.UtcNow` | Clock used for retry scheduling and retention; override in tests. |

Retention is enforced by the emitter at most once a minute.

## In code

```csharp
var options = new AuditLogOptions
{
    DatabaseFilename = "audit.db",
    MaxAttempts = 10,
    RetainHistory = true,
    HistoryRetention = TimeSpan.FromDays(90),
};
options.Retry.InitialDelayMs = 2000;
options.Integrity.Enabled = true;
options.Integrity.Key = Environment.GetEnvironmentVariable("AUDIT_HMAC_KEY");

using var log = new AuditLog(options);
```

The original constructor, `new AuditLog("audit.db")`, still works and uses default options. `IntervalMs`, `BatchSize` and `MaxAttempts` are also exposed as properties on `AuditLog`.

## Dependency injection

```csharp
using Microsoft.Extensions.DependencyInjection;
using OpenAuditLog;
using OpenAuditLog.Redaction;
using OpenAuditLog.Targets;

builder.Services
    .AddOpenAuditLog(builder.Configuration.GetSection("OpenAuditLog"),
        options => options.Redactor = new PropertyRedactor("password").Redact)
    .AddTarget(sp => new WebhookTarget("siem", new Uri("https://siem.example.com/ingest"),
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("siem"), guid: "siem"));
```

```json
{
  "OpenAuditLog": {
    "DatabaseFilename": "/var/lib/myapp/audit.db",
    "MaxAttempts": 10,
    "RetainHistory": true,
    "HistoryRetention": "90.00:00:00",
    "Retry": { "InitialDelayMs": 2000, "MaxDelayMs": 600000 },
    "Integrity": { "Enabled": true }
  }
}
```

- `AuditLog` and `IAuditLog` resolve to the same singleton, which the container disposes on shutdown.
- If an `ILoggerFactory` is registered, OpenAuditLog logs to the `OpenAuditLog` category.
- `.UseStore(sp => ...)` registers a custom `IAuditLogStore`. The container owns that store.
- Delegate-typed options (`Redactor`, `UtcNow`) cannot come from configuration; set them in the callback.
- Keep secrets such as `Integrity.Key` in a secret store or environment variable, not in `appsettings.json`.

## Redaction

`PropertyRedactor` masks properties with the given names, case-insensitively and at any depth, in `Identity`, `Source`, `Target`, `Resource` and `Metadata`:

```csharp
options.Redactor = new PropertyRedactor("password", "ssn", "creditCard") { Mask = "[redacted]" }.Redact;
```

You can supply any function instead, for example to hash an email address or drop a field. The event's GUID and `MaxAttempts` are preserved even if your function returns a new instance.

## Logging

- `AuditLog.Logger` (`Action<string>`) receives every message prefixed with `[OpenAuditLog]`, for example `log.Logger = Console.WriteLine;`. It is also the logger of last resort: evicted entries are written to it in full.
- Pass an `ILoggerFactory` to the constructor (or register one in DI) for structured logging at the appropriate levels: Debug for each delivery, Information for target changes, Warning for failed attempts, and Error for evictions.
