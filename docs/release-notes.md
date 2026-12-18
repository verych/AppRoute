# Release Notes: AppRoute 0.9.3 (Wintun Secure Boot + P11 Feature Complete)

Дата: 09.12.2026
Платформа: Windows 11 x64 (`backend=Wintun` на базе WHQL-подписанного `wintun.dll` 0.14.1, работает со включенным Secure Boot и без `testsigning`; альтернативный лабораторный `backend=WfpDriver` сохранен).

## Что добавлено в 0.9.3 (этап P11 и desktop-полировка)

1. **P11.1 Bypass TUN, привязка исходящего NIC и детект VPN Conflict**:
   - В `ProxyDefinition` добавлены `OutboundInterfaceId` (стабильный GUID или имя адаптера, см. `approute adapters`) и `StrictInterfaceBinding` (fail-closed `ProxyError.InterfaceUnavailable` без fallback при пропаже/падении интерфейса).
   - `IpHelperNative.DetectForeignVpnConflict` отслеживает конкурирующие маршруты `/0` и `/1` на сторонних TUN/VPN адаптерах (WireGuard, OpenVPN, NekoRay, Tailscale, Amnezia и т.п.) и выводит предупреждение `VpnConflict` в IPC, CLI и UI, не отключая чужой kill switch.
   - `WintunTunnelEngine` автоматически восстанавливает адреса и маршруты `AppRoute-TUN` после смены сети (`NetworkAddressChanged`/`NetworkAvailabilityChanged`) и выхода из сна.
2. **P11.2 Профили Docker Desktop и WSL2**:
   - В `PresetProfiles` и команде CLI `approute presets [docker-desktop|wsl2|brave|chrome|claude-code|codex] [proxy-guid]` добавлены готовые профили с исключениями `Direct` для локальных сетей и published ports (`127.0.0.0/8`, RFC1918, `::1/128`, `fc00::/7`, `fe80::/10`) и честным описанием границ области действия.
3. **P11.3 SOCKS5 UDP ASSOCIATE (RFC 1928)**:
   - Реализован `Socks5UdpAssociateSession` с удержанием и мониторингом TCP control channel (немедленное закрытие UDP при разрыве control channel без Direct fallback), проверкой источника ответных датаграмм (`BND.ADDR:BND.PORT`) и отклонением фрагментированных датаграмм (`FRAG != 0`).
   - Включается явно на уровне пары `RuleDefinition.AllowUdp = true` + `ProxyDefinition.EnableUdpAssociate = true`; при этом `WfpDynamicTunnelGuard` разрешает UDP только через LUID адаптера `AppRoute-TUN`. Без этих флагов UDP для управляемых приложений остается заблокированным fail-closed.
4. **P11.4 Failover-цепочки, доменные правила (TLS SNI / HTTP Host) и Per-App DNS**:
   - `RuleDefinition.FallbackProxyIds`: последовательный перебор резервных прокси в `ProxyConnector.ConnectChainAsync` с конечным `Block` (без Direct fallback).
   - `RuleDefinition.DestinationDomains` + `TlsSniInspector`: извлечение достоверного домена из TLS ClientHello SNI (RFC 6066) или HTTP/1.x `Host:` прямо из живого TCP-потока с воспроизведением считанных байтов в выбранный upstream (без использования глобального IP->domain кэша).
   - `DnsConfiguration.PerAppDnsRules`: атрибуция локальных DNS-запросов в `LocalDnsServer` по процессу-клиенту с изолированным кэшем по приложению (применяется к приложениям, обращающимся к `127.0.0.1:53`/`[::1]:53` напрямую; запросы через системный `Dnscache` идут через глобальный профиль DoH).
5. **CLI, UI и установщик**:
   - Новые команды CLI: `approute adapters`, `approute presets`.
   - В `AppRoute.UI` добавлены редактирование `AllowUdp`, `Domains (SNI/Host)`, `Fallback Proxy IDs`, `Outbound NIC`, `Strict NIC (fail-closed)`, `SOCKS5 UDP ASSOCIATE` и отображение `VPN CONFLICT` и `PerApp` DNS счетчика.
   - В `Install-AppRoute.ps1` добавлено создание ярлыка `AppRoute` в меню Пуск и опция `-RegisterUiAutostart` (автозапуск `AppRoute.UI.exe --minimized` в системный трей), а в `Uninstall-AppRoute.ps1` их удаление.

## Сборка и проверка

- Сборка решения в `AppRoute-Lab` (12 проектов): `0 Warning(s), 0 Error(s)`.
- Unit-тесты `AppRoute.Tests`: `39/39 passed` (включая `TlsSniInspector`, failover + domain + UDP allow, пресеты Docker/WSL2, фрейминг `Socks5UdpAssociateSession`).
- Собран пакет [releases/AppRoute-0.9.3-win-x64.zip](../releases/AppRoute-0.9.3-win-x64.zip) (`111` файлов, `backend=Wintun`, без `.sys` и тестового `.cer`).
- Примечание: по запросу пользователя дополнительные долгие E2E/soak/полевые тесты P11 (внешний VPN, Docker Desktop, реальный UDP ASSOCIATE сервер, 24h soak, внешний pcap) не запускались.
