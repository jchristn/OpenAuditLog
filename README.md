![alt tag](https://github.com/jchristn/openauditlog/blob/main/assets/logo.ico)

# OpenAuditLog

[![NuGet Version](https://img.shields.io/nuget/v/OpenAuditLog.svg?style=flat)](https://www.nuget.org/packages/OpenAuditLog/) [![NuGet](https://img.shields.io/nuget/dt/OpenAuditLog.svg)](https://www.nuget.org/packages/OpenAuditLog) [![CI](https://github.com/jchristn/OpenAuditLog/actions/workflows/ci.yml/badge.svg)](https://github.com/jchristn/OpenAuditLog/actions/workflows/ci.yml)

A durable audit log for .NET. OpenAuditLog persists each event before acknowledging it, then delivers it **at least once, in order**, to your own targets or to built-in webhook, Splunk HEC, Elasticsearch/OpenSearch, JSON-file and syslog targets.

- **Reliable delivery:** SQLite persistence (or a store you provide), retries with exponential backoff, per-target ordering, parallel targets, timeouts, and a dead-letter table so nothing is silently dropped.
- **Tamper-evident:** optional SHA-256 or HMAC hash chaining, plus a verifier for downstream systems.
- **Privacy:** a redaction hook masks sensitive fields before they reach disk.
- **Operable:** queryable delivery history with retention, OpenTelemetry-compatible metrics and traces, `ILogger`, and `IServiceCollection` registration.
- **SIEM-ready:** CEF and OCSF formatters.

Targets .NET Standard 2.1, .NET Framework 4.6.2, .NET 8 and .NET 10.

## Install

```
dotnet add package OpenAuditLog
```

> **.NET Framework:** SQLite's native library does not support AnyCPU builds on .NET Framework. Build your application for a specific platform, for example `<RuntimeIdentifier>win-x64</RuntimeIdentifier>` (or `<PlatformTarget>x64</PlatformTarget>`), so the matching `e_sqlite3.dll` is copied to the output. Otherwise opening the database fails with `BadImageFormatException`. .NET 8+ applications are unaffected.

## Quick start

```csharp
using OpenAuditLog;

using var log = new AuditLog("auditlog.db");
log.Logger = Console.WriteLine;

// A target receives each event and returns true once it has accepted it.
log.AddTarget(new AuditLogTarget("console-guid", "console", entry =>
{
    Console.WriteLine(entry.ToJson());
    return true;
}));

log.AddEvent(new AuditLogEntry(
    identity: new { User = "alice", Role = "admin" },
    source: "10.0.0.15",
    resource: "/orders/42",
    eventType: "Delete",
    eventResult: EventResult.Denied));
```

`AddEvent` returns once the event is committed to `auditlog.db`. A background emitter delivers it, retrying with backoff if the target returns `false`, throws or times out. If the process stops first, delivery resumes the next time the database is opened, as long as the target is registered again with the **same GUID**.

## Configuration

```csharp
using OpenAuditLog;
using OpenAuditLog.Redaction;

var options = new AuditLogOptions
{
    DatabaseFilename = "audit.db",
    MaxAttempts = 10,                              // per target, before dead-lettering
    RetainHistory = true,                          // keep delivered events, queryable
    HistoryRetention = TimeSpan.FromDays(90),
    Redactor = new PropertyRedactor("password", "ssn").Redact
};
options.Retry.InitialDelayMs = 2000;               // 2s, 4s, 8s ... capped at Retry.MaxDelayMs
options.Integrity.Enabled = true;                  // hash-chain every event
options.Integrity.Key = Environment.GetEnvironmentVariable("AUDIT_HMAC_KEY");

using var log = new AuditLog(options);
```

See the [configuration guide](docs/guides/configuration.md) for every option.

### Dependency injection

```csharp
using OpenAuditLog.Targets;

builder.Services
    .AddOpenAuditLog(builder.Configuration.GetSection("OpenAuditLog"))
    .AddTarget(sp => new WebhookTarget("siem", new Uri("https://siem.example.com/ingest"), guid: "siem"));

// later: inject IAuditLog
```

## Targets

| Target | Description |
|---|---|
| `AuditLogTarget` | Your own function: `new AuditLogTarget(guid, name, entry => ...)` or `AuditLogTarget.FromAsync(guid, name, async (entry, token) => ...)`, or derive and override `SendAsync`. A per-target `Timeout` is optional. |
| `WebhookTarget` | POSTs JSON (or OCSF, or any serializer) to a URL. |
| `SplunkHecTarget` | Splunk HTTP Event Collector. |
| `ElasticsearchTarget` | Elasticsearch/OpenSearch; idempotent `_create` keyed by event GUID. |
| `JsonFileTarget` | JSON lines with size-based rotation and retention. |
| `SyslogTarget` | RFC 5424 over UDP or TCP, with a CEF body by default. |

See the [targets guide](docs/guides/targets.md).

## Delivery guarantees

- **Durable before acknowledged:** records for every target are inserted in one transaction before `AddEvent` returns.
- **At-least-once:** make targets idempotent with `entry.GUID`.
- **Ordered per target** (default): a failing event blocks only its own target. Set `PreserveOrder = false` to let later events overtake it.
- **Independent targets:** targets are processed in parallel.
- **Nothing silently dropped:** `AddEvent` throws if there is nowhere to deliver; exhausted events go to dead letters.

Details are in [Architecture](docs/guides/architecture.md).

## Operating it

```csharp
log.EntryDelivered   += (s, e) => { /* ... */ };
log.EntrySendFailure += (s, e) => Console.WriteLine($"{e.Target.Name}: {e.Exception?.Message}");
log.EntryEvicted     += (s, e) => Console.WriteLine($"dead-lettered {e.Entry.GUID} for {e.Target.Name}");

long pending = log.GetPendingCount();
var dead = log.GetDeadLetters(new AuditLogQuery { TargetGUID = "siem" });
log.RequeueDeadLetter(dead[0].GUID);

var denied = log.QueryHistory(new AuditLogQuery { Result = EventResult.Denied, IdentityContains = "alice" });

await log.FlushAsync();   // deliver everything due now, for example before shutdown
```

Verify a delivered chain downstream with `AuditLogIntegrity.Verify(entries, key)`. Metrics (`openauditlog.*`) and traces are published under the `OpenAuditLog` meter and activity source. See [Operations](docs/guides/operations.md) and [Integrity](docs/guides/integrity.md).

## Documentation

- [Getting started](docs/guides/getting-started.md)
- [Architecture and guarantees](docs/guides/architecture.md)
- [Configuration](docs/guides/configuration.md)
- [Targets](docs/guides/targets.md)
- [Integrity](docs/guides/integrity.md)
- [Operations](docs/guides/operations.md)
- [Upgrading from 1.x](docs/guides/upgrading-to-v2.md)
- API reference: build locally with `dotnet tool restore && dotnet docfx docs/docfx.json --serve`.
- A runnable tour of every feature: `dotnet run --project src/Sample -f net10.0`

## Upgrading from 1.x

Existing databases are migrated automatically and most code compiles unchanged. Note that `AddEvent` now throws when no targets are registered, that throwing targets are evicted after `MaxAttempts`, and that evicted events are dead-lettered rather than deleted. Read [Upgrading to 2.0](docs/guides/upgrading-to-v2.md).

## Building and testing

```
dotnet build src/OpenAuditLog.sln
dotnet run --project src/Test.Automated -f net10.0       # Touchstone console runner
dotnet test src/Test.Xunit                                # or src/Test.Nunit
```

All three runners execute the same shared suites in `src/Test.Shared`. See [CONTRIBUTING.md](CONTRIBUTING.md).

## Version history

Refer to [CHANGELOG.md](CHANGELOG.md).
