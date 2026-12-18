# Отчет о технической приемке AppRoute (P09)

Дата: 09.12.2026
Среда испытаний: Hyper-V VM `AppRoute-Lab`, `Microsoft Windows 11 Enterprise LTSC Evaluation 26100` (x64, `testsigning Yes`), .NET SDK / Runtime 10.0, WDK 26100.

## 1. Сводка прохождения матрицы сценариев (A01-A16)

Все автоматизированные проверки выполнены командой `tools/run-acceptance-matrix.ps1 -TestRoot C:\AppRoute\Work` (`ACCEPTANCE_MATRIX_PASS`, `C:\AppRoute\Work\acceptance-20261209-191448`), юнит-тестами (`AppRoute.Tests`: `32/32 passed`), тестом перезагрузки и Driver Verifier:

| ID | Сценарий | Способ проверки и артефакт | Результат |
|---|---|---|---|
| A01 | Два приложения через разные прокси + SystemDefault | `run-wfp-multiprocess.ps1`, `run-service-smoke.ps1` | Пройдено (`WFP_MULTIPROCESS_PASS`, `SERVICE_SMOKE_PASS`) |
| A02 | Отказ прокси / неверный пароль / недоверенный TLS -> Block без Direct | Unit-тесты (`Http407Async`, `HttpsTrustAsync`, `Socks5DowngradeAsync`) + live-прогон `A02` в `run-acceptance-matrix.ps1` | Пройдено (`PASS A02`, `DIRECT_NONE`) |
| A03 | Падение/зависание relay, `IRP_MJ_CLEANUP`, watchdog timeout | `run-watchdog-failclosed.ps1`, `run-persistent-guard.ps1`, `run-service-failclosed.ps1` (`Graceful` + `Crash`) | Пройдено (`WATCHDOG_FAILCLOSED_PASS`, `PERSISTENT_GUARD_PASS`, `SERVICE_FAILCLOSED_PASS`) |
| A04 | Boot-time защита `GlobalBootGuard` и сохранение при перезагрузке | `run-boot-guard.ps1` (`FWPM_FILTER_FLAG_BOOTTIME`, 7 фильтров) + реальная перезагрузка VM (`shutdown.exe /r /t 0 /f`) | Пройдено (`BOOT_GUARD_PASS`, `REBOOT_BOOT_GUARD_PASS`; ограничение: при жестком сбросе питания `Restart-VM -Force` до сброса реестра persistent-фильтры могут не сохраниться, при штатной перезагрузке сохраняются) |
| A05 | Смена сети / sleep-resume (повторный старт и реконнект) | Рестарт службы и проверка реконнекта UI/CLI; физический S3 sleep/resume на VM Hyper-V не тестировался | Частично (рестарт службы пройден, аппаратный S3 вне стенда) |
| A06 | Смена маршрута и разрыв старых потоков | `run-flow-abort.ps1` (`aborted_total=2`) + `run-service-ipc-and-storage.ps1` (`DisconnectConnection`) | Пройдено (`FLOW_ABORT_PASS`, `SERVICE_IPC_STORAGE_PASS`) |
| A07 | Ранняя защита / процессы до старта службы | `run-persistent-guard.ps1` (`AccessDenied` без службы/драйвера) + `ProtectionBadgeHelper` (`RestartRequired` статус в контрактах/UI) | Пройдено для persistent-guard и модели состояний |
| A08 | Launcher, наследование потомков, создание до сети, PID reuse | `run-kernel-early-match.ps1`, `run-child-inheritance.ps1`, `run-launcher-smoke.ps1`, `cli run --profile` | Пройдено (`KERNEL_EARLY_MATCH_PASS`, `CHILD_INHERITANCE_PASS`, `LAUNCHER_SMOKE_PASS`) |
| A09 | Блокировка UDP на IPv4 и IPv6 | `run-wfp-udp-block.ps1 -Family v4` и `-Family v6` | Пройдено (`WFP_UDP_BLOCK_PASS`) |
| A10 | Защита от обхода localhost relay и поддельного контекста | Unit-тесты (`OrdinarySocketAsync`, `ListenerRejectsDirectAsync`, `RedirectContextAsync`) + `run-service-smoke.ps1` | Пройдено |
| A11 | Global Secure DNS, DoH поверх SOCKS5, кэш, TCP fallback, split DNS, блокировка 53/853 | `run-dns-protection.ps1` + 5 unit-тестов DNS | Пройдено (`DNS_PROTECTION_PASS`) |
| A12 | Ручное изменение DNS администратором до отключения / удаления | `run-dns-protection.ps1` (сценарий 9.9.9.9) + `AdapterDnsCompareAndRestoreAsync` | Пройдено (`conflicts=1 actual=9.9.9.9`, DNS не перезаписан) |
| A13 | Обычный пользователь / подмена SID / malformed IPC | `run-service-ipc-and-storage.ps1` (`LogonUserW` стандартный пользователь -> `AccessDenied` на `ApplyPolicy`/`SetProxySecret`, запрет чтения `approute.db`, битые IPC-фреймы) | Пройдено |
| A14 | Прерванный commit (`Pending` в SQLite) -> `FailClosed` при старте до `ApplyPolicy` | Live-прогон `A14` в `run-acceptance-matrix.ps1` | Пройдено (`PASS A14`) |
| A15 | Параллельная нагрузка и отсутствие утечки хендлов/соединений | Live-прогон `A15` (8 параллельных auth-соединений + контроль `ActiveRelayConnections=0`) + `run-perf-benchmark.ps1` | Пройдено (`PASS A15 + pktmon`, `idle_handles=374`, `post_handles=374`) |
| A16 | Выход UI при работающей защите и повторный запуск UI | `run-ui-and-cli-smoke.ps1` (`AppRoute.UI.exe --smoke-test` до и после рестарта службы) | Пройдено (`UI_AND_CLI_SMOKE_PASS`) |

## 2. Проверка пакетов (`pktmon`)

- Инструмент: встроенный в Windows 11 `pktmon.exe` (`filter add AppRouteCheck -i 198.51.100.55 -t TCP -p 443`, `pktmon start --capture`, `pktmon etl2txt`) во время параллельного запуска 8 экземпляров `AppRoute.LabProbe.exe` на `198.51.100.55:443` через авторизованный SOCKS5.
- Результат: все 8 клиентов получили `TARGET_PROXIED`, mock-прокси зафиксировал 8 успешных `MOCK_AUTH_OK destination=198.51.100.55:443`, на сетевом адаптере `Ethernet` в захвате `pktmon` не зафиксировано ни одного ушедшего прямого пакета к `198.51.100.55:443`.

## 3. Проверка Driver Verifier

- Перед запуском в Hyper-V создан чекпоинт `Before Driver Verifier`.
- Активирован `verifier.exe /flags 0x00000009 /driver AppRoute.Driver.sys` (`Special Pool` + `Pool Tracking`), выполнена перезагрузка VM и повторный прогон `run-wfp-smoke.ps1`, `run-flow-abort.ps1` и `run-watchdog-failclosed.ps1`.
- Результат: `DRIVER_VERIFIER_PASS` (BSOD, утечек пула и нарушений IRQL не зафиксировано). После проверки выполнен `verifier.exe /reset` и перезагрузка в штатный режим.

## 4. Замеры производительности (`tools/run-perf-benchmark.ps1`)

- Оборудование и ОС: `13th Gen Intel(R) Core(TM) i7-13620H`, RAM `2 GB`, `Windows 11 Enterprise LTSC Evaluation 26100`, Debug/Release лабораторная сборка с включенным event-логированием.
- Измерения:
  - `idle_ws_mb = 56.39 MB` (целевой ориентир ТЗ `< 60 MB` выполнен); `idle_priv_mb = 24.94 MB`.
  - `idle_handles = 374`, после серии из 100 соединений `post_handles = 374` (`post_ws_mb = 56.40 MB`, утечек памяти/хендлов нет).
  - `idle_cpu_pct = 2.655%` (превышает ориентир `< 0.5%` в 2 ГБ VM из-за интервала опроса `DiscoverRoutes` в 250 мс в лабораторном цикле `ExecuteAsync`).
  - Baseline loopback TCP: `31952 Mbps`; скорость последовательных SOCKS5 handshake: `3365.9 conn/s`.

## 5. Что остается за пределами лабораторного стенда (честный список)

1. Непрерывный 24-часовой soak-тест (`24h soak`) с длительным фоновым переподключением.
2. Захват трафика внешним наблюдателем на физическом шлюзе/второй машине вне гостевой ОС.
3. Аппаратный тест `sleep/resume` (S3/Modern Standby) на физической рабочей станции.
4. Тест установки production-подписанного пакета (EV/WHQL attestation) на чистой Windows 11 со включенными **Secure Boot** и **HVCI** без Test Mode (`testsigning Off`), а также запуск **Static Driver Verifier / CodeQL** в полной производственной конфигурации.
