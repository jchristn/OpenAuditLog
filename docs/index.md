---
_layout: landing
---

# OpenAuditLog

A durable audit log for .NET. OpenAuditLog writes events to SQLite (or a store you provide) before acknowledging them, then delivers them **at least once, in order**, to your own targets or to the built-in webhook, Splunk HEC, Elasticsearch/OpenSearch, JSON-file and syslog targets.

- **Reliable delivery:** retries with exponential backoff, per-target ordering, parallel targets, and a dead-letter table so nothing is silently dropped.
- **Tamper-evident:** optional SHA-256 / HMAC hash chaining, with a verifier for downstream systems.
- **Privacy:** a redaction hook masks sensitive fields before they reach disk.
- **Operable:** queryable delivery history with retention, OpenTelemetry-compatible metrics and traces, `ILogger`, and dependency injection.
- **SIEM-ready:** CEF and OCSF formatters.

[Get started](guides/getting-started.md) · [API reference](api/index.md) · [GitHub](https://github.com/jchristn/OpenAuditLog)
