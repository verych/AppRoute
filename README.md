# AppRoute

**Per-application proxy routing and fail-closed traffic protection for Windows 10/11 x64.**

AppRoute lets you route individual Windows applications (and their child processes) through SOCKS5 or HTTP/HTTPS CONNECT proxies with per-app TCP and UDP tunneling, TLS SNI domain whitelisting, automatic fallback proxy chains, optional host-wide encrypted DNS-over-HTTPS (HTTP/2 DoH), and WFP fail-closed leak protection.

## Key Features

- **System-Wide TUN & Per-Application Routing (Wintun + WFP):** Route all system traffic (`All Applications`: `Proxy` Global TUN, `Direct`, or `Block` full Kill Switch) and override individual `.exe` applications below with `Proxy`, `Direct`, or `Block` rules without an unsigned kernel driver (uses Microsoft WHQL-signed `wintun.dll` plus Windows Filtering Platform persistent guards).
- **Child Process Inheritance:** Subprocesses launched by a managed application automatically inherit the parent's routing policy.
- **TCP, UDP & ICMP Support:** Full IPv4/IPv6 TCP routing, SOCKS5 `UDP ASSOCIATE` (QUIC/HTTP3, voice, games), and native ICMPv4/ICMPv6 `ping` / `tracert` forwarding in `Direct` mode with zero-leak drop in `Proxy` / `Block` modes.
- **TLS SNI Domain Scope (Whitelist & Exclude) + Curated Presets:** Route all app traffic, only selected domains (`IncludeOnly`), or all traffic except listed domains (`Exclude`, e.g. `*.ru`), with built-in categorized service presets and 1-click remote catalog updates.
- **Live Telemetry Dashboard & Grouped Activity:** Real-time vector throughput chart (`Total ↓/↑` and `By Route` curves with hover crosshair), route distribution donut chart, top applications breakdown, and `By App` / `Live Flows` activity monitor with Today and All-Time totals persisted in SQLite.
- **Automatic Fallback Proxy Chains:** Assign ordered backup proxies per application rule for automatic failover if the primary proxy goes offline.
- **Encrypted DNS (HTTP/2 DoH):** Optional local DNS resolver (`127.0.0.1:53` / `[::1]:53`) forwarding over HTTP/2 DNS-over-HTTPS (Quad9, Cloudflare, Google, or custom DoH endpoints) through your chosen proxy, with WFP port `53`/`853` leak guards and split-DNS suffix exceptions.
- **Built-in Live Test Bench:** Standalone `AppRouteTestApp.exe` pinned as rule `#0` in the desktop UI to live-test egress IP, HTTP, System DNS, Raw UDP:53, QUIC/HTTP3, TCP+TLS, and child-process inheritance through the real routing stack.
- **Modern UI Themes & Live Localization:** Instant `Auto` / `Dark (Obsidian)` / `Light (Crystal)` theme switching and `EN | RU` live localization with 1-click Start/Stop service control.
- **DPAPI Credential Isolation & Proxy Auto-Discovery:** Proxy credentials are stored encrypted via Windows DPAPI outside policy JSON and automatically scrubbed from diagnostic exports; discovers localhost/LAN proxies and syncs live with StrangeVPN companion.

## Architecture

| Component | Path | Description |
|---|---|---|
| `AppRoute.Service` | `src/AppRoute.Service` | Windows Service (`LocalSystem`) owning policy enforcement, Wintun/WFP routing, local DoH resolver, persisted telemetry, and authenticated Named Pipe IPC. |
| `AppRoute.UI` | `src/AppRoute.UI` | WPF desktop management UI (Dark Obsidian & Light Crystal themes, EN/RU localization, custom vector charts, system tray controller). |
| `AppRoute.Cli` | `src/AppRoute.Cli` | Administrative CLI for status, dry-run validation, diagnostics export, DNS recovery, and WFP recovery. |
| `AppRoute.Wintun` | `src/AppRoute.Wintun` | User-mode IPv4/IPv6 packet NAT, TCP/UDP/ICMP relay, SNI/Host inspector, and process-tree resolver on top of Wintun. |
| `AppRoute.Proxy` | `src/AppRoute.Proxy` | SOCKS5 (TCP + UDP ASSOCIATE), HTTP/HTTPS CONNECT client, proxy discovery, and companion registry. |
| `AppRoute.Dns` | `src/AppRoute.Dns` | Local DNS server, HTTP/2 DoH client, DNS wire codec, and compare-and-restore Windows adapter DNS manager. |
| `AppRoute.Storage` | `src/AppRoute.Storage` | SQLite generation-versioned policy store + Windows DPAPI secret storage (`%ProgramData%\AppRoute\data\approute.db`). |
| `AppRoute.DriverControl` | `src/AppRoute.DriverControl` | Windows Filtering Platform (WFP) persistent, DNS leak, and boot-time guard management + lab driver control. |
| `AppRoute.Driver` | `src/AppRoute.Driver` | Optional laboratory WFP kernel callout driver (C++/WDK). |
| `AppRouteTestApp` | `test application/` | Standalone diagnostic test bench (GUI + headless `--run-suite-json` NDJSON mode). |
| `AppRoute.Installer` | `src/AppRoute.Installer` | WiX v6 MSI installer (`~4.2 MB`, fast `win-x64` package with preserved settings across upgrades). |

## Requirements

- Windows 10 or Windows 11 (64-bit / x64)
- [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0)
- Administrator privileges for installing the Windows Service and applying routing/DNS policies

## Building from Source

```powershell
# Build all managed projects (requires .NET 10 SDK)
dotnet build AppRoute.slnx -c Release

# Build standalone Test Bench
dotnet build "test application/AppRouteTestApp.csproj" -c Release

# Run unit tests (51 tests covering policy compiler, NAT, ICMP, SNI modes, SOCKS5/HTTP, DoH, SQLite/DPAPI, telemetry, IPC, companion sync)
dotnet run --project tests/AppRoute.Tests/AppRoute.Tests.csproj -c Release
```

### Packaging Release ZIP & MSI

Release scripts live in `tools/`:
- `tools/build-release-bundle.ps1`: Publishes framework-dependent `win-x64` binaries (`Service`, `UI`, `Cli`, `TestBench`, `Installer`), verifies `third_party/wintun/amd64/wintun.dll` Authenticode signature, generates `manifest.sha256.json`, and builds the release ZIP.
- `tools/build-release-msi.ps1`: Builds the WiX v4 `.msi` installer (`src/AppRoute.Installer/AppRoute.Installer.wixproj`).

## Recovery & Offline Reset

If you ever need to remove persistent WFP filters or restore system DNS manually (for example, if the service was stopped while fail-closed guards or Global Secure DNS were active), run as Administrator:

```powershell
& "C:\Program Files\AppRoute\Installer\Recover-AppRouteOffline.ps1"
```

See [docs/install-and-recovery.md](docs/install-and-recovery.md) for full installation, upgrade, and recovery documentation.

## Documentation

- [Installation & Recovery](docs/install-and-recovery.md)
- [Policy Semantics](docs/policy-semantics.md)
- [Platform Matrix](docs/platform-matrix.md)
- [Driver ABI](docs/driver-abi.md)
- [Signing Notes](docs/signing.md)
- [Security Policy](SECURITY.md)

## Third-Party Components

AppRoute redistributes the unmodified WHQL-signed `wintun.dll` under the WireGuard Prebuilt Binaries License. See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) and [third_party/wintun/LICENSE.txt](third_party/wintun/LICENSE.txt).

## License

Licensed under the [MIT License](LICENSE).
