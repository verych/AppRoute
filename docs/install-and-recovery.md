# Установка, обновление, восстановление и удаление AppRoute

Дата: 09.12.2026

## 1. Состав распространяемого пакета

Скрипт [tools/build-release-bundle.ps1](../tools/build-release-bundle.ps1) собирает внутри VM `AppRoute-Lab` архив `AppRoute-<version>-win-x64.zip`.

По умолчанию (`-Backend Wintun`, готов для обычной Windows 11 x64 с включенным Secure Boot и без `testsigning`) пакет содержит:

- `Service\AppRoute.Service.exe` (.NET 10 Release Windows Service) и WHQL-подписанный `Service\wintun.dll` (`0.14.1`, amd64).
- `UI\AppRoute.UI.exe` (.NET 10 Release WPF/MVVM клиент).
- `Cli\AppRoute.Cli.exe` (.NET 10 Release CLI).
- `Installer\Install-AppRoute.ps1`, `Uninstall-AppRoute.ps1`, `Repair-AppRoute.ps1`, `Recover-AppRouteOffline.ps1`.
- `version.json` (`Version`, `AbiVersion=1`, `DbSchemaVersion=3`, `DefaultBackend=Wintun`, `Signing=MicrosoftWhqlWintun`).
- `manifest.sha256.json` (контрольные суммы SHA-256 и размеры всех файлов пакета).

При сборке с `-Backend Dual` или `-Backend WfpDriver` дополнительно включается тестово подписанный лабораторный `Driver\AppRoute.Driver.sys` и `AppRoute-Lab-Test-Driver.cer` (требует Test Mode).

## 2. Установка и обновление (`Install-AppRoute.ps1`)

```powershell
powershell -ExecutionPolicy Bypass -File Installer\Install-AppRoute.ps1 -BundleDir <распакованный_пакет>
```

Поведение:
1. Preflight: проверяет права администратора, 64-разрядную ОС и работающую службу `BFE`.
2. Проверка целостности: проверяет каждый файл из `manifest.sha256.json` до остановки или перезаписи установленного ПО; при несовпадении SHA-256 установка прерывается без изменения системы.
3. Атомарная замена с откатом: сохраняет резервную копию предыдущих бинарников и SQLite БД (`Service\data`), обновляет файлы с сохранением `Service\data`, настраивает ACL только для `SYSTEM` и `Administrators`, проверяет Authenticode-подпись `wintun.dll` (в режиме `Wintun`) или `AppRoute.Driver.sys` (в режиме `WfpDriver`), регистрирует службу Windows (`depend= BFE`, `--backend wintun` или `--backend wfp`) и проверяет готовность по IPC (`AppRoute.Cli.exe service-status`). В режиме `Wintun` корневые сертификаты и kernel-драйверы не устанавливаются. При ошибке автоматически откатывается к резервной копии.

## 3. Восстановление и ремонт

- Ремонт пакета с сохранением конфигурации SQLite:
  ```powershell
  powershell -ExecutionPolicy Bypass -File Installer\Repair-AppRoute.ps1 -BundleDir <пакет>
  ```
- Offline recovery без работающей службы (если при отказе остались persistent или boot-time фильтры AppRoute):
  ```powershell
  powershell -ExecutionPolicy Bypass -File Installer\Recover-AppRouteOffline.ps1 -CliPath "C:\Program Files\AppRoute\Cli\AppRoute.Cli.exe"
  ```
  Опционально `-ResetAdapterDnsToDhcp` сбрасывает DNS активных адаптеров на DHCP. Скрипт удаляет только WFP-объекты AppRoute по `ProviderKey` и правило брандмауэра `AppRoute Wintun Relay Inbound`, не затрагивая сторонние фильтры Windows Firewall или VPN.

## 4. Удаление (`Uninstall-AppRoute.ps1`)

```powershell
powershell -ExecutionPolicy Bypass -File Installer\Uninstall-AppRoute.ps1
```

Перед остановкой службы вызывает `service-dns-restore` (сценарий A12 compare-and-restore: внешние настройки администратора, например `9.9.9.9`, не перезаписываются), затем останавливает и удаляет службы, снимает только фильтры AppRoute через `recover-wfp` и правило `AppRoute Wintun Relay Inbound`, проверяет `PersistentGuardFilters=0 BootGuardFilters=0` и удаляет каталог установки (флаг `-KeepData` сохраняет `Service\data`). Удаление продукта прекращает маршрутизацию и защиту процессов AppRoute.
