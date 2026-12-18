# Security Policy

## Security Model

AppRoute is designed with fail-closed security defaults:
- **Privilege Separation:** `AppRoute.Service` runs as `LocalSystem` and verifies caller privileges over Named Pipe IPC (`GetNamedPipeClientProcessId` / token impersonation). Standard users have read-only status access; policy, secret, DNS, and boot-guard mutations require Administrator elevation.
- **Credential Protection:** Proxy usernames and passwords are never written to `policy.json` or policy tables. They are encrypted at rest via Windows DPAPI (`ProtectedData`, `LocalSystem` scope) in `%ProgramData%\AppRoute\data\approute.db` (restricted ACL: `SYSTEM` and `Administrators` only).
- **Redacted Diagnostics:** Diagnostics ZIP exports explicitly exclude DPAPI blobs and scrub password/secret patterns.
- **DNS Leak Prevention:** When Global Secure DNS is enabled, upstream DoH servers require explicit literal bootstrap IPs (avoiding implicit system DNS lookups), and optional WFP filters block direct external TCP/UDP port `53` and TCP port `853`.

## Reporting a Vulnerability

Please do **not** open a public GitHub issue for security vulnerabilities (such as privilege escalation, traffic/DNS leak bypasses, or credential exposure).

Instead, report the issue privately via GitHub Security Advisories ("Report a vulnerability" in the repository's Security tab) with:
- A clear description of the issue and affected component
- Steps to reproduce or a minimal proof of concept
- Windows version, AppRoute version, and active backend (`Wintun` or `WfpDriver`)
