# Change Log

## Current Version

v2.0.0

Fixes

- Exceptions thrown by a target now count as failed attempts; such entries are evicted after `MaxAttempts` instead of being retried forever
- `AddEvent` throws when no targets are registered instead of silently dropping the event
- Entries for targets that are not registered (for example, during startup) are kept instead of deleted
- `Dispose` stops the emitter, waits for in-flight delivery and closes the database
- Exceptions from event handlers, the `Logger` callback or an `ILogger` provider no longer interrupt delivery or lose attempt counts

Reliability

- Asynchronous targets (`AuditLogTarget.FromAsync`, `AsyncAction`, derived targets) with a per-target `Timeout` that also applies to blocking targets; built-in network targets default to 30 seconds
- Each target has its own delivery worker, so a slow target never delays the others; order is preserved per target (`PreserveOrder`), even when a timed-out send keeps running (`HasAbandonedDelivery`)
- Exponential retry backoff with jitter (`RetryPolicy`)
- Dead-letter table with query, requeue, purge and retention
- Emitter wakes on `AddEvent` and drains backlogs without waiting; `ProcessPendingAsync`, `FlushAsync`, `DisposeAsync`
- Records for all targets are written in one transaction; SQLite uses WAL with full synchronous commits

Features

- Queryable delivery history with retention (`RetainHistory`, `QueryHistory`)
- Tamper-evident hash chaining with optional HMAC key and `AuditLogIntegrity.Verify`
- Redaction hook (`AuditLogOptions.Redactor`) and `PropertyRedactor`
- Built-in targets: `WebhookTarget`, `SplunkHecTarget`, `ElasticsearchTarget`, `JsonFileTarget`, `SyslogTarget` (UDP/TCP, RFC 5424)
- CEF and OCSF formatters (`AuditLogFormatters`)
- Pluggable storage (`IAuditLogStore`) with `SqliteAuditLogStore` and `InMemoryAuditLogStore`
- Metrics and tracing via `System.Diagnostics.Metrics` and `ActivitySource`
- `ILoggerFactory` support, `IAuditLog` interface, `AuditLogOptions`, and `services.AddOpenAuditLog(...)` with configuration binding
- Orphan management: `GetOrphanedTargetGuids`, `PurgeOrphanedEntries`, `GetPendingCount`

Breaking changes (see docs/guides/upgrading-to-v2.md)

- Removed the console input helpers from `Common`
- `AuditLogModel` no longer uses WatsonORM attributes; `Id` is `long`
- `AddEvent` takes `IEnumerable<string>` for target GUIDs (recompile required)
- Default retry behavior is now exponential backoff, ordering is preserved per target, and evicted entries are dead-lettered

Dependencies and maintenance

- .NET Framework applications must build for a specific platform (for example `RuntimeIdentifier` `win-x64`) because SQLite's native library does not support AnyCPU there

- Replaced WatsonORM with Microsoft.Data.Sqlite; v1 databases are migrated in place
- All dependencies updated to the latest versions: Microsoft 11.0.1 packages (10.0.16 on net8.0; Microsoft.Data.Sqlite 11.0.1 on net10.0), Touchstone 1.1.0, xUnit v3 4.0.4, NUnit 5.0.0, NUnit3TestAdapter 6.4.0, Microsoft.NET.Test.Sdk 18.13.0
- Central package management (`Directory.Packages.props`) and shared build settings (`Directory.Build.props`); library builds with warnings as errors and NuGet vulnerability auditing
- GitHub Actions CI (Linux, Windows including a net462 run, macOS), vulnerable-package audit, 90% line coverage gate, tag-based NuGet release, DocFX site, and Dependabot
- Test suite expanded from 83 to 201 cases (about 97% line coverage), each reported individually under xUnit and NUnit
- Sample project (`src/Sample`), DocFX documentation and guides, SECURITY.md

## Previous Versions

v1.0.5

- Security: updated System.Text.Json to 10.0.16 to address CVE-2026-136570 and CVE-2026-128145 (.NET denial of service)
- Updated Microsoft.Data.Sqlite and Microsoft.Extensions.Configuration.Binder to 10.0.16
- No public API changes

v1.0.4

- Updated SQLite dependency stack to Microsoft.Data.Sqlite 10.0.11 and SQLitePCLRaw.bundle_e_sqlite3 3.0.5
- No public API changes

v1.0.3

- Dependency updates and expanded tests

v1.0.1

- Removed Newtonsoft.Json dependency
 
v1.0.0

- Initial release
