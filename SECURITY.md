# Security Policy

## Supported versions

Security fixes are made in the latest release. Please upgrade to the newest version before reporting.

## Reporting a vulnerability

Please **do not** open a public issue for security problems. Report them privately through GitHub's
[private vulnerability reporting](https://github.com/jchristn/OpenAuditLog/security/advisories/new).
Include the affected version, a description of the issue and its impact, and steps or code to reproduce it.

Fixes are released as patch versions and announced in [CHANGELOG.md](CHANGELOG.md) and a GitHub security advisory.

## Hardening guidance

- The SQLite database (and its `-wal`/`-shm` files) holds event payloads until they are delivered, and longer if
  history or dead letters are retained. Restrict file permissions and use disk encryption where required.
- Use `AuditLogOptions.Redactor` (for example `PropertyRedactor`) to keep secrets and personal data out of storage.
- Enable `Integrity` with an HMAC `Key` held outside the audit destination to make tampering detectable.
- Prefer HTTPS endpoints for HTTP targets. The syslog target does not provide TLS; use a local TLS relay if logs
  cross untrusted networks.
- Dependencies are audited on every restore and in CI, and kept current by Dependabot.
