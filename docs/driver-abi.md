# AppRoute: бинарный ABI драйвера и relay

Редакция 6, 09.12.2026. Канонический код лежит в корне репозитория AppRoute. Структуры ниже предназначены для обмена между WFP-драйвером и службой. Драйвер собран, тестово подписан и загружен в VM. Поддерживаются раннее сопоставление EXE в ядре через `ProcessNotify`, динамическая таблица слотов до 16384 записей (`APP_ROUTE_MAX_ROUTES = 4096`), прерывание несовместимых активных TCP-потоков через `FwpsFlowAbort0`, heartbeat/watchdog сессии relay и постоянный (persistent) provider/sublayer с точечными guard-фильтрами.

## Устройство и конфигурация

Устройство `\\.\AppRoute` доступно администраторам и SYSTEM. Все коды управления используют `METHOD_BUFFERED` и единое монотонное поколение `Generation`:

| IOCTL | Код | Доступ | Назначение |
|---|---|---|---|
| `IOCTL_APP_ROUTE_VERSION` | `0x00126000` | Read | 8 байт: magic `0x54525041`, version `1`, size `8` |
| `IOCTL_APP_ROUTE_CONFIG` | `0x0012A004` | Write | Запрос 80 байт для одного PID |
| `IOCTL_APP_ROUTE_SNAPSHOT` | `0x0012A008` | Write | Заголовок 24 байта + от 1 до 4096 записей по 64 байта |
| `IOCTL_APP_ROUTE_SET_RULES` | `0x0012A00C` | Write | Таблица правил EXE в форме NT device path (`APP_ROUTE_RULES_VERSION = 3`) |
| `IOCTL_APP_ROUTE_CLEAR` | `0x0012A010` | Write | Пустой входной буфер; сброс правил, маршрутов, watchdog и поколения с abort активных управляемых потоков |
| `IOCTL_APP_ROUTE_STATUS` | `0x00126014` | Read | Ответ 80 байт (`APP_ROUTE_STATUS_VERSION = 2`) со счетчиками, watchdog и текущим поколением |
| `IOCTL_APP_ROUTE_REGISTER_RELAY` | `0x0012A018` | Write | Регистрация сессии relay (40 байт, `APP_ROUTE_RELAY_VERSION = 1`), привязка к `FILE_OBJECT` и таймаут watchdog 1000..60000 мс |
| `IOCTL_APP_ROUTE_HEARTBEAT` | `0x0012A01C` | Write | Подтверждение живости relay (24 байта) по тому же handle (`FILE_OBJECT`) |

| Смещение | Размер | Поле |
|---:|---:|---|
| 0 | 4 | Magic `0x54525041` |
| 4 | 2 | Version `1` |
| 6 | 2 | Size `80` |
| 8 | 8 | Policy generation, строго возрастает |
| 16 | 16 | Rule GUID в формате памяти Windows |
| 32 | 16 | Proxy GUID; нули для Block |
| 48 | 4 | Target PID |
| 52 | 4 | Relay PID; ноль для Block |
| 56 | 8 | Target process creation FILETIME |
| 64 | 8 | Relay process creation FILETIME; ноль для Block |
| 72 | 2 | Relay TCP port, little endian; ноль для Block |
| 74 | 2 | Mode: `1` Block, `2` Proxy |
| 76 | 4 | Flags: бит 0 `IncludeChildren`, остальные биты нулевые |

Драйвер сверяет PID с временем создания процесса перед применением конфигурации и отслеживает завершение процессов. Исходный IOCTL покрывает один целевой PID и заменяет конфигурацию целиком. Для нескольких приложений добавлен snapshot IOCTL, который атомарно заменяет до 16 маршрутов. Лабораторная служба опрашивает обычные процессы раз в 250 мс, поэтому для них остается окно до регистрации. CLI launcher закрывает это окно для явно запущенного EXE.

При `IncludeChildren` драйвер регистрирует дочерний PID в callback создания процесса до выполнения его первого потока. Требуется совпадение PID указанного родителя и процесса, создавшего ребенка, а также совпадение времени создания родителя. Если нет свободного слота из 16, создание дочернего процесса отклоняется. Живые унаследованные записи сохраняются при замене snapshot; при изменении mode или proxy существующего правила переводятся в Block. Тест `tools/run-child-inheritance.ps1` проверил дочерний EXE вне политики и замену snapshot во время ожидания ребенка. Артефакты: `C:\AppRoute\TestRun9\child-inheritance-20261202-164955`.

## Снимок нескольких маршрутов

`IOCTL_APP_ROUTE_SNAPSHOT = 0x0012A008` принимает заголовок 24 байта и от 1 до 16 записей по 64 байта. Заголовок: magic на смещении 0, version `2` на смещении 4, size `24` на смещении 6, общее generation `uint64` на смещении 8, count `uint16` на смещении 16, затем 6 зарезервированных нулевых байт. Запись содержит поля исходного запроса со смещения 16 по 79: Rule GUID, Proxy GUID, target PID, relay PID, времена создания, порт, mode и reserved. Все маршруты публикуются одной заменой после проверки каждого процесса и уникальности target PID. Поколение должно строго возрастать. Исходный IOCTL версии 1 остается для однопроцессных лабораторных сценариев.

Сквозной тест `tools/run-wfp-multiprocess.ps1` в VM применил два маршрута одной операцией и одновременно направил IPv4 и IPv6 процессы на два разных mock SOCKS5 прокси. Артефакты: `C:\AppRoute\TestRun9\wfp-multiprocess-20261202-154246`.

Фильтры `ALE_CONNECT_REDIRECT_V4/V6` направляют выбранный PID к relay. Фильтры `ALE_AUTH_CONNECT_V4/V6` блокируют соединения этого PID, если relay завершился, включен режим Block либо нет метаданных перенаправления к указанному relay. Именно проверка на слое авторизации закрыла прямой локальный маршрут, выявленный лабораторным тестом.

## Правила ядра, статус и прерывание потоков

`IOCTL_APP_ROUTE_SET_RULES = 0x0012A00C` принимает заголовок 24 байта (`APP_ROUTE_RULES_HEADER`: magic, version `3`, size `24`, `Generation > 0`, `Count` от 0 до 4096, резервные нули) и `Count` записей переменной длины. Каждая запись начинается с 64-байтной структуры `APP_ROUTE_RULE_ENTRY` (`RuleId`, `ProxyId`, строго возрастающий `Priority`, `RelayPid`, `RelayCreationTime`, `RelayPort`, `Mode`, `Flags`, `PathCharLength`, `Reserved = 0`), за которой сразу следуют `PathCharLength` символов UTF-16LE NT device path (от 1 до 1024 символов, начинается с `\`, без NUL). Таблица правил защищена `ERESOURCE` на `PASSIVE_LEVEL`; при создании процесса `ProcessNotify` получает путь через `SeLocateProcessImageName` и регистрирует подходящий процесс до запуска первого потока, а живые записи `KernelMatched` и `Inherited` сохраняются при последующем `IOCTL_APP_ROUTE_SNAPSHOT`.

`IOCTL_APP_ROUTE_STATUS = 0x00126014` возвращает 80 байт (`APP_ROUTE_STATUS_REPLY`, version `2`): magic, version, size, `Generation`, `LiveRoutes`, `Rules`, `TrackedFlows`, `AbortedFlows`, `UntrackedFlows`, `KernelMatches`, `WatchdogTimeouts`, `RelayRevocations`, `RelayHealthy`, `Reserved`.

## Watchdog relay и persistent guard-фильтры

1. `IOCTL_APP_ROUTE_REGISTER_RELAY = 0x0012A018` принимает 40 байт (`Magic`, `Version = 1`, `Size = 40`, `RelayPid`, `RelayPort`, `Reserved0 = 0`, `RelayCreationTime`, `TimeoutMs` в диапазоне `1000..60000`, `Reserved1 = 0`, `Generation > 0`), проверяет процесс relay и привязывает сессию к `FILE_OBJECT` открытого handle.
2. `IOCTL_APP_ROUTE_HEARTBEAT = 0x0012A01C` принимает 24 байта (`Magic`, `Version = 1`, `Size = 24`, `RelayPid`, `Reserved = 0`, `RelayCreationTime`) по тому же `FILE_OBJECT` и обновляет отметку `KeQueryUnbiasedInterruptTime()`. При просрочке таймаута возвращает `STATUS_DEVICE_NOT_READY`.
3. Системный поток watchdog проверяет таймаут каждые 250 мс, а `FindConfiguration` дополнительно проверяет просрочку синхронно. Закрытие handle (`IRP_MJ_CLEANUP`) или истечение таймаута немедленно снимает `RelayAlive` во всех слотах и правилах, инкрементирует счетчики и прерывает активные потоки через `FwpsFlowAbort0`.
4. В `InstallWfp` постоянные `ProviderKey` (без `serviceName`) и `SublayerKey` (`weight = 0x7fff`) регистрируются с флагом `PERSISTENT`. Управляющая сторона (`WfpGuardManager`) добавляет для каждого защищаемого EXE точечные persistent `FWP_ACTION_BLOCK` фильтры (weight `5`, `FWPM_CONDITION_ALE_APP_ID`) на `ALE_AUTH_CONNECT_V4/V6`. Когда драйвер работает, `ClassifyAuthorization` (weight `15`) возвращает жесткий `FWP_ACTION_PERMIT` (со сбросом `FWPS_RIGHT_ACTION_WRITE`) только для подтвержденного перенаправленного трафика. При остановке драйвера остаются фильтры веса `5`, блокируя целевые EXE. Команда `approute recover-wfp` удаляет только persistent-объекты AppRoute по `ProviderKey`.

Инспекционные фильтры на слоях `ALE_FLOW_ESTABLISHED_V4/V6` (`FWP_ACTION_CALLOUT_INSPECTION`) учитывают исходящие TCP-потоки через `FwpsFlowAssociateContext0` и `flowDeleteFn` (лимит `65536` активных потоков). После каждого изменения конфигурации, очистки через `IOCTL_APP_ROUTE_CLEAR` или завершения процесса relay драйвер находит потоки, чей зафиксированный маршрут больше не соответствует текущей политике (Direct -> Proxy/Block, Proxy -> Block/другой прокси/выход relay, Proxy -> SystemDefault), и прерывает их через `FwpsFlowAbort0`. Смена одного лишь `Generation` при неизменном маршруте существующий поток не разрывает. При выгрузке драйвер снимает оставшиеся flow-контексты через `FwpsFlowRemoveContext0` и ожидает их освобождения до снятия callout.

## Контекст перенаправленного соединения

Драйвер передает ровно 96 байт через `FWPS_CONNECT_REQUEST0.localRedirectContext`. Relay получает их через `SIO_QUERY_WFP_CONNECTION_REDIRECT_CONTEXT` и отдельно получает непрозрачные redirect records. Records устанавливаются на сокет к прокси до `connect`. Данные без правильной длины, версии или идентификаторов отклоняются с закрытием локального соединения. Контекст не является источником учетных данных прокси.

| Смещение | Размер | Поле | Кодирование |
|---:|---:|---|---|
| 0 | 4 | Magic | `0x54525041`, little endian, байты `APRT` |
| 4 | 2 | Version | `1`, little endian |
| 6 | 2 | Size | `96`, little endian |
| 8 | 8 | Policy generation | ненулевой `uint64`, little endian |
| 16 | 8 | Connection ID | ненулевой `uint64`, little endian |
| 24 | 4 | Process ID | ненулевой `uint32`, little endian |
| 28 | 2 | Address family | `AF_INET=2` или `AF_INET6=23`, little endian |
| 30 | 2 | Destination port | network byte order |
| 32 | 8 | Process creation FILETIME | положительный `int64`, little endian |
| 40 | 16 | Rule GUID | Windows GUID memory layout |
| 56 | 16 | Proxy GUID | Windows GUID memory layout |
| 72 | 16 | Original destination IP | IPv4 в первых 4 байтах и 12 нулевых, либо 16 байт IPv6 |
| 88 | 4 | IPv6 scope ID | `uint32`, little endian; для IPv4 ноль |
| 92 | 4 | Reserved | ноль |

Структура не содержит указателей, строк, паролей и переменных массивов. В C/C++ требуется `static_assert(sizeof(...) == 96)` и проверка смещений. В .NET чтение реализовано в `RedirectContextCodec`. Максимальный размер контекста для этой версии равен 96 байтам, будущие версии требуют явного согласования ABI.

## Инварианты приема

1. Relay принимает только текущее подтвержденное поколение политики и существующий Proxy GUID. Отсутствие совпадения закрывает соединение.
2. Обычное соединение с локальным listener без WFP context и records закрывается.
3. До подключения к прокси records устанавливаются на новый сокет. Отказ установки закрывает соединение. Обход на прямой маршрут запрещен.
4. `Process ID` без `Process creation FILETIME` не определяет экземпляр процесса. Таблица процесса в драйвере должна подтверждать оба поля.
5. Для IPv4-mapped IPv6 сохраняется фактическое семейство WFP; преобразование для SOCKS5 выполняется только после проверки контекста.

Ссылка на контракт Microsoft: [Using Bind or Connect Redirection](https://learn.microsoft.com/en-us/windows-hardware/drivers/network/using-bind-or-connect-redirection).
