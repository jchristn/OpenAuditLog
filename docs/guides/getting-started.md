# Getting started

## Install

```
dotnet add package OpenAuditLog
```

OpenAuditLog targets .NET Standard 2.1, .NET Framework 4.6.2, .NET 8 and .NET 10.

> **.NET Framework:** SQLite's native library does not support AnyCPU builds on .NET Framework. Build your application for a specific platform, for example `<RuntimeIdentifier>win-x64</RuntimeIdentifier>` (or `<PlatformTarget>x64</PlatformTarget>`), so the matching `e_sqlite3.dll` is copied to the output. Otherwise opening the database fails with `BadImageFormatException`. .NET 8+ applications are unaffected.

## Log your first event

```csharp
using OpenAuditLog;

using var log = new AuditLog("auditlog.db");
log.Logger = Console.WriteLine;

// Targets receive each event; return true when it has been accepted.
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

await log.FlushAsync();   // optional: deliver now rather than in the background
```

The event is written to `auditlog.db` before `AddEvent` returns. If the process stops before the target accepts it, it is delivered the next time the database is opened.

## Next steps

- Choose and configure [targets](targets.md): webhook, Splunk, Elasticsearch, files or syslog.
- Tune retries, ordering, history and redaction in [Configuration](configuration.md).
- Make the log tamper-evident with [Integrity](integrity.md).
- Monitor and manage it in production with [Operations](operations.md).
- Learn how delivery works in [Architecture](architecture.md).
- Coming from 1.x? Read [Upgrading to 2.0](upgrading-to-v2.md).

The `src/Sample` project in the repository is a runnable tour of every feature.
