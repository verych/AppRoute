# Third-Party Notices

AppRoute includes or depends on the following third-party components:

## Wintun (`third_party/wintun/amd64/wintun.dll`)
- Project: WireGuard Wintun (<https://www.wintun.net/>)
- Copyright: WireGuard LLC
- License: WireGuard Prebuilt Binaries License (full text in `third_party/wintun/LICENSE.txt`)
- SHA-256 verification metadata: `third_party/wintun/SHA256.txt`
- Usage: AppRoute uses `wintun.dll` strictly through its published Permitted API (`wintun.h`) without modification.

## NuGet Dependencies (.NET 10)
- `Microsoft.Data.Sqlite` (MIT License)
- `SQLitePCLRaw` (Apache-2.0 License)
- `Microsoft.Extensions.Hosting.WindowsServices` (MIT License)
- `System.Security.Cryptography.ProtectedData` (MIT License)
- `WiX Toolset v4` / `WixToolset.UI.wixext` / `WixToolset.Util.wixext` (build-time MSI packaging, MS-RL License)
