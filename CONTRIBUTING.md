# Contributing to AppRoute

Thank you for your interest in contributing to AppRoute!

## Development Setup

1. Install the **.NET 10 SDK** on Windows 10/11 x64.
2. Clone the repository and verify the build and unit test suite:
   ```powershell
   dotnet build AppRoute.slnx -c Debug
   dotnet run --project tests/AppRoute.Tests/AppRoute.Tests.csproj -c Debug
   ```
3. For end-to-end tests that install Windows Services, Wintun adapters, WFP filters, or the optional kernel driver (`src/AppRoute.Driver`), always use an **isolated Windows VM** (see [docs/lab.md](docs/lab.md)) rather than your primary workstation.

## Guidelines

- Keep all 42+ unit tests passing with zero compiler warnings.
- Never commit secrets, credentials, certificates (`.pfx`, `.cer`, `.key`), local VM paths, or built binaries (`releases/`, `bin/`, `obj/`).
- Preserve fail-closed semantics: managed applications must never silently fall back to direct/unproxied traffic on relay or proxy failure.
- Update documentation and add unit tests in `tests/AppRoute.Tests` for new protocol, policy, DNS, or storage behavior.
