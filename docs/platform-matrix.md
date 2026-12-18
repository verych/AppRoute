# Матрица платформы AppRoute

Состояние на 09.12.2026. Канонические исходники: корень репозитория AppRoute. Любая сборка и исполнение AppRoute выполняются только внутри `AppRoute-Lab`.

| Компонент | Версия или состояние | Проверка |
|---|---|---|
| Хост | Windows 11 Pro x64, сборка 26100 | Hyper-V, исходники и образы на `S:`; код AppRoute не запускался |
| Гостевая ОС | Windows 11 Enterprise LTSC 2024 Evaluation x64, сборка 26100 | PowerShell Direct и перезагрузки проверены |
| .NET SDK & Runtimes | 10.0.404 / Runtime 10.0.15 (`NETCore`, `AspNetCore`, `WindowsDesktop`) | `dotnet build` (`0 Warning(s), 0 Error(s)`), `36/36` unit-тестов прошли в VM |
| .NET Target Framework | `net10.0-windows` | Все 12 проектов решения (`Contracts`, `Core`, `Dns`, `Proxy`, `DriverControl`, `Wintun`, `Storage`, `Service`, `Cli`, `UI`, `Tests`, `LabProbe`) |
| Visual Studio 2022 Community | 17.14.37906.3, C++ workload | Установлена в VM, MSBuild собрал Debug и Release `.sys` без ошибок |
| Windows SDK и WDK | SDK 26100, WDK 26100.6584 | `/W4 /WX`, Driver Verifier (`0x00000009`) пройден в VM |
| Основной backend `Wintun` | `wintun.dll` `0.14.1` amd64 (Microsoft WHQL-подписан) + `WfpDynamicTunnelGuard` | Проверен в `AppRoute-Lab` при **`SecureBoot=True`** и **`TestSigningOn=False`** (`WINTUN_E2E_PASS`, `INSTALLER_LIFECYCLE_PASS`) |
| Secure Boot / Test Mode | `AppRoute-Lab` переведена обратно в **`SecureBoot=True`**, **`testsigning off`** | Wintun работает штатно без Test Mode; для возврата к тестам собственного `.sys` сохранены чекпоинты VM |
| Лабораторный WFP-драйвер | `AppRouteLab`, x64 Debug & Release, ABI 1 (опциональный backend `WfpDriver`) | Проверены IPv4/IPv6 SOCKS5, UDP block, раннее сопоставление, наследование, abort, watchdog, persistent/boot guard (в Test Mode) |
| Служба, DNS, CLI и UI | `AppRoute.Service` (dual-backend, SQLite v3, DPAPI, IPC, DoH/Split DNS), `AppRoute.Cli`, `AppRoute.UI` WPF/MVVM | Пройдены `A01-A16` (WFP), `WINTUN_E2E_PASS` (Wintun + Secure Boot ON) и жизненный цикл пакета `0.9.0 -> 0.9.1` + сборка `0.9.2` |
