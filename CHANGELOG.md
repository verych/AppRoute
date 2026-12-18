# Журнал AppRoute

Порядок ведения: до начала каждого этапа записать его цель, исходное состояние и следующий шаг со статусом `в работе`. После этапа дополнить ту же запись итогом, проверкой, затруднениями и точкой возобновления. Это постоянное правило проекта, также закрепленное в `AGENTS.md`.

## 02.12.2026, 15:12 МСК, диагностика загрузки WFP-драйвера

- Статус: завершено.
- Цель: довести лабораторный WFP-драйвер до загрузки и проверить сетевой маршрут в VM, затем продолжить MVP.
- Исходное состояние: код хранится в досье на `S:`, сборка managed-проектов и 15 тестов прошли в VM. Нативный `.sys` собран и подписан внутри VM, но запуск службы `AppRouteLab` вернул `0x8032001C` (`FWP_E_NULL_POINTER`) при регистрации WFP. Фильтры не активны. VM работает, контрольная точка `Toolchain ready before WFP driver` есть. Пароль гостя: `docs/lab-credentials.txt`.
- Следующий шаг: определить конкретный вызов WFP, возвращающий ошибку, исправить исходник в досье, пересобрать и перепроверить только в VM.
- Промежуточный результат: в драйвер добавлен обязательный callback уведомлений WFP, вес фильтра приведен к допустимому диапазону, ошибки регистрации пишутся в системный журнал с номером этапа. Сборка и тестовая подпись в VM успешны; служба запущена, `driver-version` подтвердил ABI 1. Первый сквозной прогон реально дошел до mock SOCKS5: он увидел адрес `198.51.100.10:443`, а целевой процесс вывел `TARGET_PROXIED`. Сам скрипт проверки завершился ошибкой на оценке `ExitCode`; сейчас выясняю причину и повторяю проверку.
- Итог: скрипт исправлен, он проверяет завершение процессов, их stderr и фактические маркеры обмена вместо недоступного в данном запуске свойства `ExitCode`. Повторный запуск в VM завершился `WFP_SMOKE_PASS`, `SMOKE_EXIT=0`; логи: `C:\AppRoute\TestRun9\wfp-smoke-20261202-151826`. Целевой процесс получил `PROXIED`, mock SOCKS5 увидел исходный адрес `198.51.100.10:443`.
- Точка возобновления: подтвердить блокировку при отказе relay, затем обновить документацию лаборатории и продолжить MVP. VM `AppRoute-Lab` оставлена запущенной, драйвер `AppRouteLab` загружен.

## 02.12.2026, 15:19 МСК, отказ relay и актуализация досье

- Статус: завершено.
- Цель: проверить блокировку целевого соединения при отсутствии relay, затем привести `INFO.md`, `docs/lab.md` и матрицу платформы к подтвержденному состоянию.
- Исходное состояние: WFP smoke в VM прошел, контрольная точка перед загрузкой драйвера есть. Текущая конфигурация драйвера относится к завершившемуся тестовому процессу.
- Следующий шаг: провести отдельный тест отказа в VM, записать его артефакты и обновить досье.
- Промежуточный результат: первый негативный тест завершился таймаутом целевого соединения через 15 секунд после остановки relay. Это не доказывает блокировку, потому что тестовый внешний адрес может быть недоступен сам по себе. Следующий шаг уточнен: запустить в VM доступный локальный сервер и проверить, что прямое соединение до него не доходит после остановки relay.
- Обнаруженный дефект: после остановки relay целевой процесс смог подключиться напрямую к локальному серверу, сначала через loopback, затем через IPv4 гостя. `DIRECT_ACCEPT` в логах подтверждает обход. Текущий callout на слое перенаправления недостаточен для гарантии блокировки. Добавляю отдельный callout на `ALE_AUTH_CONNECT_V4/V6`, который разрешает для целевого PID только соединения с проверенными метаданными перенаправления к relay.
- Итог: новые фильтры авторизации собраны и загружены в VM. Положительный SOCKS5 тест прошел: `C:\AppRoute\TestRun9\wfp-smoke-20261202-152722`. Тест после остановки relay прошел: `C:\AppRoute\TestRun9\wfp-failclosed-20261202-152741`; целевой процесс получил `SocketException socket_error=AccessDenied`, локальный сервер записал `DIRECT_NONE`. Документы лаборатории, ABI, матрица платформы и вводная страница обновлены. Это лабораторная проверка одного PID на IPv4, не полная гарантия для MVP.
- Точка возобновления: проверить IPv6 тем же сквозным сценарием и фиксировать результат в журнале; продолжить остальные требования P02/P03.

## 02.12.2026, 15:30 МСК, сквозной IPv6 тест

- Статус: завершено.
- Цель: проверить, что тот же драйвер и relay перенаправляют IPv6 цель через mock SOCKS5.
- Исходное состояние: IPv4 SOCKS5 и блокировка после отказа relay прошли в VM. IPv6 путь в драйвере реализован, но не проверен.
- Следующий шаг: параметризовать лабораторный smoke-тест адресом назначения, запустить его с `2001:db8::10` внутри VM, записать логи и исправить выявленные ошибки.
- Промежуточный результат: первый IPv6 запуск дошел до probe, но тот создавал только IPv4 socket. Исправлен выбор семейства сокета по адресу назначения; повторная сборка и проверка идут только в VM.
- Итог: повторный запуск с `2001:db8::10` завершился `WFP_SMOKE_PASS`, `SMOKE_V6_EXIT=0`. Логи: `C:\AppRoute\TestRun9\wfp-smoke-20261202-153214`. Mock SOCKS5 получил IPv6 адрес назначения, целевой процесс получил `PROXIED`.
- Точка возобновления: проверить блокировку UDP и расширить конфигурацию драйвера с одного PID на несколько целевых процессов.

## 02.12.2026, 15:33 МСК, проверка UDP

- Статус: завершено.
- Цель: проверить, блокирует ли слой авторизации неподдерживаемый UDP выбранного процесса на IPv4 и IPv6.
- Исходное состояние: IPv4 и IPv6 TCP маршруты через SOCKS5 прошли, а локальный IPv4 обход после отказа relay закрыт.
- Следующий шаг: добавить в лабораторный probe UDP sender и локальный listener, проверить отсутствие доставки датаграммы для выбранного PID в VM.
- Итог: добавлены `udp-listen` и `udp-target`, а также `tools/run-wfp-udp-block.ps1`. В VM прошли IPv4 и IPv6 запуски: `WFP_UDP_BLOCK_PASS`, логи `C:\AppRoute\TestRun9\wfp-udp-block-v4-20261202-153502` и `C:\AppRoute\TestRun9\wfp-udp-block-v6-20261202-153530`. В каждом случае listener получил контрольную датаграмму от обычного процесса и записал `MANAGED_NONE` для выбранного PID.
- Точка возобновления: расширить конфигурацию драйвера с одного PID на несколько одновременно защищаемых процессов; сохранить защиту при отказе relay.

## 02.12.2026, 15:37 МСК, несколько целевых процессов

- Статус: завершено.
- Цель: поддержать несколько независимых целевых PID и маршрутов одновременно, сохранив проверку времени создания и отказ без прямого соединения.
- Исходное состояние: ABI 1 содержит одну конфигурацию на PID, `SetConfiguration` целиком заменяет ее; отдельные IPv4/IPv6 TCP и UDP тесты прошли.
- Следующий шаг: изучить текущие контракт драйвера и управляемый клиент, выбрать минимальное расширение ABI и написать сквозной тест двух одновременных процессов внутри VM.
- Промежуточный результат: добавлен snapshot ABI версии 2 с максимум 16 маршрутами и одной общей версией поколения; старый IOCTL на один PID сохранен для лабораторных сценариев. Драйвер собирается в VM. Управляемый codec, клиент и CLI `driver-snapshot` собраны без предупреждений, 16 из 16 managed-тестов прошли. Следующий шаг: перезагрузить драйвер в VM, перепроверить старые сценарии и запустить два процесса одновременно через новый snapshot IOCTL.
- Итог: новая версия драйвера тестово подписана и загружена в VM. Старый IPv4 SOCKS5 тест прошел. Новый `tools/run-wfp-multiprocess.ps1` применил один snapshot для двух одновременно работающих целевых PID, один подключился к `198.51.100.10:443` через mock SOCKS5 A, второй к `2001:db8::10:443` через mock SOCKS5 B. Оба получили `PROXIED`. Логи: `C:\AppRoute\TestRun9\wfp-multiprocess-20261202-154246`, результат `WFP_MULTIPROCESS_PASS`.
- Точка возобновления: довести управление snapshot до работающей службы и проверить отказ при двух активных процессах; текущая конфигурация драйвера относится к завершившимся тестовым PID.

## 02.12.2026, 15:44 МСК, управление snapshot службой

- Статус: завершено.
- Цель: начать перенос лабораторного relay и применения snapshot под управление Windows Service, сохранив код в досье и все запуски в VM.
- Исходное состояние: CLI вручную поднимает relay и применяет snapshot; двухпроцессный тест прошел. Автоматического запуска службы, отслеживания процессов и жизненного цикла relay пока нет.
- Следующий шаг: изучить текущие интерфейсы policy/relay и спроектировать минимальную службу для запуска, регистрации процессов и корректного fail-closed при остановке.
- Промежуточный результат: добавлен проект `AppRoute.Service` на .NET 10 с Windows Service hosting. Служба использует только точные пути EXE, 1-16 правил Proxy/Block без дополнительных условий, сканирует процессы и публикует snapshot для нескольких PID. Relay живет в процессе службы; при остановке служба пытается переключить активные PID в Block, а при аварийном завершении драйвер отслеживает выход PID relay. Это лабораторный механизм, поскольку опрос процессов оставляет окно до первой регистрации и не дает гарантию защиты первого соединения. Следующий шаг: собрать и запустить службу в VM, исправить ошибки компиляции и проверить управление двумя процессами.
- Промежуточный результат: служба собрана без предупреждений, опубликована только в VM и зарегистрирована как `AppRouteLabService` с зависимостью от BFE и ручным запуском. `tools/run-service-smoke.ps1` прошел: SCM запустил службу, она зарегистрировала два PID, оба одновременно прошли через разные SOCKS5 прокси. Логи: `C:\AppRoute\TestRun9\service-smoke-20261202-154918`. Следующий шаг: проверить остановку службы при живом целевом процессе и состояние блокировки.
- Итог: `tools/run-service-failclosed.ps1` прошел в VM. После остановки `AppRouteLabService` живой целевой процесс получил `AccessDenied`, локальный listener записал `DIRECT_NONE`, а `C:\AppRoute\Service\lab-state.json` содержит mode `1` (Block). Логи: `C:\AppRoute\TestRun9\service-failclosed-20261202-155037`. Служба остановлена, драйвер остается запущенным. Автоматический старт службы не включен: текущий опрос процессов не закрывает окно до регистрации и не дает оснований объявлять MVP защищенным.
- Точка возобновления: заменить опрос безопасной регистрацией до первого соединения, затем провести тесты загрузки и отказов, добавить управление конфигурацией и UI.

## 02.12.2026, 15:56 МСК, запуск процесса до первого соединения

- Статус: завершено.
- Цель: добавить лабораторный launcher, который создает EXE приостановленным и возобновляет главный поток только после подтверждения службой регистрации точного экземпляра PID + creation time.
- Исходное состояние: служба опрашивает процессы и записывает примененный snapshot в `lab-state.json`; в VM она прошла два маршрута и остановку с Block. Запуск обычного EXE до первого опроса может выйти напрямую.
- Следующий шаг: включить creation time в статус службы, ограничить доступ к файлу состояния в VM, реализовать CLI launcher и проверить его на процессе, который начинает соединение сразу после возобновления.
- Промежуточный результат: CLI launcher создан и собирается в VM. Служба пишет creation time в статус, каталог `C:\AppRoute\Service` и его содержимое в VM ограничены правами SYSTEM/Administrators на запись, Users имеют только чтение. Первый тест launcher завершился таймаутом регистрации: обычный опрос через `Process.MainModule` не нашел приостановленный EXE. Служба переведена на `QueryFullProcessImageNameW` с правом `PROCESS_QUERY_LIMITED_INFORMATION`; повторная проверка впереди.
- Итог: повторный `tools/run-launcher-smoke.ps1` прошел в VM. Launcher создал EXE приостановленным, дождался записи того же PID и creation time в подтвержденном службой snapshot, затем возобновил главный поток. Mock SOCKS5 увидел исходный адрес `198.51.100.10:443` сразу после возобновления. Логи: `C:\AppRoute\TestRun9\launcher-smoke-20261202-155851`. Отдельный механизм для дочерних процессов и автоматического запуска сторонних приложений еще нужен.
- Точка возобновления: проверить аварийное завершение службы при живом целевом PID; затем учесть наследование и раннюю регистрацию потомков.

## 02.12.2026, 16:00 МСК, аварийное завершение службы

- Статус: завершено.
- Цель: проверить, что драйвер блокирует новые соединения зарегистрированного PID после принудительного завершения процесса relay-службы.
- Исходное состояние: штатная остановка службы с Block прошла, launcher проверен, служба сейчас остановлена; драйвер загружен.
- Следующий шаг: расширить лабораторный сценарий отказа режимом принудительного завершения службы и проверить `AccessDenied` и отсутствие входящего соединения на контрольном сервере.
- Итог: `tools/run-service-failclosed.ps1 -StopMode Crash` прошел в VM. После принудительного завершения `AppRouteLabService` целевой процесс получил `AccessDenied`, контрольный сервер записал `DIRECT_NONE`, служба перешла в `STOPPED` с кодом 1067. Логи: `C:\AppRoute\TestRun9\service-failclosed-crash-20261202-160016`. Драйвер остался запущенным.
- Точка возобновления: довести наследование потомков и ранний guard, затем проверять длительные потоки и внешние pcap.

## 02.12.2026, 16:03 МСК, сверка артефактов и состояния

- Статус: завершено.
- Цель: завершить текущую серию работ повторной сборкой и тестами в VM, сверить документацию с фактическим состоянием и оставить точную точку возобновления.
- Исходное состояние: VM запущена, `AppRouteLab` работает, `AppRouteLabService` остановлена после аварийного теста. Код находится в досье на `S:`; копии в VM служат тестам.
- Следующий шаг: обновить документы о службе и launcher, проверить все managed-тесты в VM и зафиксировать ограничения MVP.
- Итог: последняя managed-сборка в VM завершилась без предупреждений и ошибок, 16 из 16 тестов прошли. Проверены запреты на длинное тире и русские кавычки в измененных документах. После аварийного теста службу один раз штатно запустили и остановили, ее SCM код выхода снова `0`. VM корректно выключена, потребление памяти стало `0`; создана контрольная точка `WFP lab and service verified 2026-12-02` от 16:04 МСК. На `S:` оставалось около 144 ГБ свободного места перед созданием точки. Исходники и журнал находятся в досье, пароль только в `docs/lab-credentials.txt`.
- Точка возобновления: включить `AppRoute-Lab`, запустить `AppRouteLab` вручную в госте и продолжить наследование дочерних процессов, защиту до первого соединения без launcher, внешний pcap, release-подпись, UI и установщик. Лабораторная служба оставлена с ручным запуском, поскольку общий MVP еще не выполняет раннюю защиту.
- Ограничения: на основной Windows AppRoute не запускать. Очистка временных файлов установки и каталога частей EWDK ранее отклонена автоматической проверкой с причиной `blocked by policy`; повторного обхода не предпринимать.

## 02.12.2026, 16:37 МСК, раннее наследование дочерних процессов

- Статус: завершено для лабораторного сценария.
- Цель: наследовать маршрут защищенного родителя в callback создания процесса до выполнения первой инструкции ребенка и закрыть прямой выход дочерних процессов.
- Исходное состояние: VM выключена с проверенной контрольной точкой. Драйвер хранит максимум 16 маршрутов в snapshot; служба регистрирует точные пути EXE, launcher защищает только явно запущенный корневой процесс. Автоматический потомок сейчас не защищен.
- Решение для лабораторного среза: передавать бит IncludeChildren в ABI, наследовать только при совпадении PID родителя и фактического создателя, проверять экземпляр родителя по creation time. Если нет свободного слота, отклонять создание ребенка. При смене snapshot сохранять живые унаследованные записи, чтобы служба не снимала защиту с потомков.
- План на момент начала: изменить драйвер и managed codec в досье, собрать в VM, испытать дочерний EXE с иным путем, который служба сама не регистрирует. При крахе VM откатить к `WFP lab and service verified 2026-12-02`.
- Результат на 16:50 МСК: драйвер регистрирует ребенка в callback создания процесса до запуска первого потока, проверяет PID и время создания родителя, а при исчерпании 16 слотов отклоняет создание. Флаг `IncludeChildren` передается в ABI через бит 0 поля flags. При обновлении snapshot живые унаследованные записи сохраняются; изменение mode или proxy правила переводит их в Block. Служба передает флаг из политики, тестовый probe умеет запускать дочерний EXE с другим путем.
- Проверка: внутри `AppRoute-Lab` сборка managed-проекта без предупреждений и ошибок, 16 из 16 тестов, нативная сборка и тестовая подпись драйвера, запуск драйвера, повторный IPv4 SOCKS5 smoke. `tools/run-child-inheritance.ps1` дважды прошел: сначала простой запуск, затем запуск дочернего EXE вне политики после обновления snapshot другим защищенным процессом. Логи: `C:\AppRoute\TestRun9\child-inheritance-20261202-164955`. На хосте AppRoute не собирался и не запускался.
- Ограничения: обычный EXE, запущенный без launcher, все еще может открыть сеть до регистрации службой; внешний pcap, boot guard, UI и установщик не готовы. Лимит в 16 слотов общий для корневых и дочерних процессов; емкость и поведение при исчерпании требуют отдельного теста.
- Точка возобновления: подтвердить поведение при заполнении таблицы, затем реализовать раннюю защиту обычных процессов и загрузки, сохраняя блокировку при отказах. VM штатно выключена, память освобождена, создана контрольная точка `Child inheritance verified 2026-12-02`.

## 09.12.2026, 14:22 МСК, проверка лимита 16 слотов и масштабирование таблицы драйвера

- Статус: завершено.
- Цель: подтвердить поведение драйвера при заполнении 16 слотов таблицы маршрутов, затем заменить статический массив на динамически расширяемую таблицу в NonPagedPool с безопасным верхним пределом.
- Исходное состояние: VM `AppRoute-Lab` запущена (StartupBytes снижено до 2 ГБ при максимуме 4 ГБ из-за нехватки памяти хоста 0x800705AA), сборка managed-кода и драйвера прошла без ошибок, 16/16 тестов и `run-child-inheritance.ps1` пройдены (`C:\AppRoute\Work\child-inheritance-20261209-142130`).
- Проверка прежнего лимита 16 слотов: при заполнении 16 слотов в VM попытка 16-го защищенного процесса создать потомка завершилась `SPAWN1_FAIL` (`Insufficient system resources exist to complete the requested service`, `STATUS_INSUFFICIENT_RESOURCES`). После убийства одного процесса слот освободился и новый потомок запустился (`SPAWN2_OK=5960`).
- Реализация масштабирования: `APP_ROUTE_MAX_ROUTES` увеличен до 4096, начальная емкость `ConfigSlots` в `NonPagedPool` задана 64 с автоматическим удвоением при необходимости до `APP_ROUTE_HARD_MAX_SLOTS` (16384) на уровне `PASSIVE_LEVEL` вне spinlock; стековые массивы в `SetSnapshot` и `PublishConfigurations` перенесены в `NonPagedPool`; в `DriverSnapshotCodec` и `AppRoute.Service` лимит обновлен до 4096.
- Итог: сборка managed-кода и драйвера в VM без предупреждений, 16/16 unit-тестов (включая проверку snapshot на 200 маршрутов и отказ на 4097) прошли. В VM успешно применен snapshot на 70 процессов с ростом таблицы за пределы начальных 64 слотов и запущен 71-й потомок (`SPAWN71_OK=10184`), затем прошли `run-child-inheritance.ps1` (`C:\AppRoute\Work\child-inheritance-20261209-143846`), `run-service-smoke.ps1` (`C:\AppRoute\Work\service-smoke-20261209-143857`) и `run-service-failclosed.ps1` (`C:\AppRoute\Work\service-failclosed-graceful-20261209-143909`).
- Точка возобновления: реализовать раннее сопоставление обычных EXE в ядре без окна опроса 250 мс и принудительное прерывание старых потоков при смене политики (P04).

## 09.12.2026, 14:40 МСК, ранняя защита обычных процессов в ядре и abort старых потоков

- Статус: завершено.
- Цель: убрать окно опроса 250 мс за счет передачи правил EXE в драйвер и регистрации процессов в `ProcessNotify` до первого потока, а также добавить учет активных TCP-потоков на `ALE_FLOW_ESTABLISHED` и их прерывание через `FwpsFlowAbort0` при смене маршрута.
- Исходное состояние: таблица процессов драйвера масштабируется до 16384 слотов, но новые обычные процессы без launcher регистрируются службой только раз в 250 мс, а уже открытые потоки продолжают жить после смены политики.
- Следующий шаг: расширить ABI (`IOCTL_APP_ROUTE_SET_RULES`), реализовать сопоставление `ImageFileName` в `ProcessNotify`, добавить callout `ALE_FLOW_ESTABLISHED_V4/V6` с `FwpsFlowAbort0`, обновить `DriverClient` и `AppRoute.Service`, затем проверить оба сценария в VM `AppRoute-Lab`.
- Состояние при прерывании (14:45): в `DriverAbi.h` добавлены `IOCTL_APP_ROUTE_SET_RULES`, `IOCTL_APP_ROUTE_CLEAR` и структуры правил. В `Driver.cpp` объявлены таблица правил и структуры учета потоков, `ProcessNotify` частично сопоставляет путь EXE. Не написаны обработчики IOCTL, callout потоков, `FwpsFlowAbort0`, регистрация и очистка новых объектов; managed-код и тесты не обновлены. Сборка не выполнялась.
- Промежуточный итог (16:20-17:41): уточнен и выполнен план: (1) таблица правил защищена `ERESOURCE` на `PASSIVE_LEVEL` (отдельно от spinlock `ConfigLock` и `FlowLock`); (2) путь EXE сопоставляется в форме NT device path (`GetFinalPathNameByHandleW(VOLUME_NAME_NT)` в `NtPathResolver`), а в `ProcessNotify` приоритет отдан `SeLocateProcessImageName` вместо `creationInfo->ImageFileName`, поскольку последний для Win32-запусков содержит префикс `\??\C:\...`; (3) при публикации snapshot сохраняются живые записи `KernelMatched` и `Inherited`, используется единое монотонное поколение `CurrentGeneration`; (4) добавлены inspection-callout на `ALE_FLOW_ESTABLISHED_V4/V6` с контекстом `FLOW_ENTRY`, `FlowDeleteNotify`, `FwpsFlowRemoveContext0` при выгрузке и пакетным `FwpsFlowAbort0` при изменении маршрута, очистке или выходе relay; (5) обновлены `DriverClient`, `DriverRulesCodec`, `DriverStatusCodec`, `AppRoute.Service`, `AppRoute.Cli` (`driver-rules`, `driver-clear`, `driver-status`) и `AppRoute.LabProbe`.
- Итог проверки в VM `AppRoute-Lab`:
  - Managed-сборка (`dotnet build C:\AppRoute\Work\AppRoute.slnx`): 0 предупреждений, 0 ошибок.
  - Unit-тесты (`AppRoute.Tests`): 19 из 19 пройдены (включая `DriverRulesCodec`, `DriverStatusCodec` и `NtPathResolver`).
  - Нативная сборка драйвера (`/W4 /WX`) и тестовая подпись: успешно, без предупреждений.
  - Служба `AppRoute.Service` опубликована в `C:\AppRoute\Service` и при старте/остановке передает правила в ядро.
  - `tools/run-kernel-early-match.ps1`: `KERNEL_EARLY_MATCH_PASS matches=1` (`C:\AppRoute\Work\kernel-early-match-20261209-174131`). Обычный процесс без `run-lab` и без службы перенаправлен через SOCKS5 до первого соединения.
  - `tools/run-flow-abort.ps1`: `FLOW_ABORT_PASS aborted_total=2` (`C:\AppRoute\Work\flow-abort-20261209-174206`). Оба активных исходящих TCP-потока (Direct -> Block и Proxy -> Block) прерваны через `FwpsFlowAbort0`.
  - Регрессия: `run-wfp-smoke.ps1` (`C:\AppRoute\Work\wfp-smoke-20261209-174224`), `run-child-inheritance.ps1` (`C:\AppRoute\Work\child-inheritance-20261209-174225`), `run-service-smoke.ps1` (`C:\AppRoute\Work\service-smoke-20261209-174230`), `run-service-failclosed.ps1 -StopMode Graceful` (`C:\AppRoute\Work\service-failclosed-graceful-20261209-174232`), `run-service-failclosed.ps1 -StopMode Crash` (`C:\AppRoute\Work\service-failclosed-crash-20261209-174242`) пройдены.
  - Цикл остановки и повторного запуска драйвера `AppRouteLab` (`DRIVER_RESTART_PASS`): выгрузка с очисткой flow-контекстов прошла чисто.
- Ограничения: `AppRouteLabService` оставлена в ручном запуске; автоматический старт службы, persistent guard-фильтры до загрузки службы (P03), внешний pcap (P00/P09), SQLite/DPAPI/IPC в службе (P06), DNS (P07), UI (P08) и release-подпись (P10) еще не выполнены.
- Точка возобновления: перейти к persistent guard-фильтрам и политике ранней загрузки (P03) либо интеграции службы с SQLite/DPAPI/Named Pipes (P06). VM `AppRoute-Lab` работает, драйвер `AppRouteLab` загружен с очищенными правилами, `AppRouteLabService` остановлена.

## 09.12.2026, 17:48 МСК, непрерывная защита: watchdog relay и persistent guard-фильтры (P03)

- Статус: завершено.
- Цель: реализовать отзыв готовности relay по закрытию handle (`IRP_MJ_CLEANUP`) и heartbeat/watchdog в ядре, а также постоянный (persistent) provider/sublayer и точечные persistent Block-фильтры по `ALE_APP_ID` с административным восстановлением `recover-wfp`.
- Исходное состояние: раннее сопоставление EXE в `ProcessNotify` и `FwpsFlowAbort0` на `ALE_FLOW_ESTABLISHED` проверены. При зависании relay-службы без завершения процесса драйвер не узнает о проблеме, а при выгрузке драйвера фильтры динамической сессии исчезают.
- Следующий шаг: расширить `DriverAbi.h`, добавить watchdog, `IRP_MJ_CLEANUP`, `IOCTL_APP_ROUTE_REGISTER_RELAY` / `IOCTL_APP_ROUTE_HEARTBEAT` и persistent provider/sublayer в `Driver.cpp`, добавить `WfpGuardManager` и обновить службу, CLI, тесты и сценарии проверки в `AppRoute-Lab`.
- Итог реализации:
  - В `DriverAbi.h` и `Driver.cpp` добавлены `IOCTL_APP_ROUTE_REGISTER_RELAY` (`0x0012A018`), `IOCTL_APP_ROUTE_HEARTBEAT` (`0x0012A01C`), статус ABI v2 (`APP_ROUTE_STATUS_REPLY`, 80 байт со счетчиками `WatchdogTimeouts`, `RelayRevocations`, `RelayHealthy`), привязка сессии relay к `FILE_OBJECT`, синхронный отзыв готовности на `IRP_MJ_CLEANUP`, рабочий системный поток watchdog (опрос 250 мс) и немедленный отказ в `FindConfiguration` при просроченном heartbeat.
  - В `InstallWfp` постоянные `ProviderKey` (без `serviceName`) и `SublayerKey` (`weight = 0x7fff`) регистрируются в неподключенной к динамике сессии до динамических фильтров. `ClassifyAuthorization` (weight 15) возвращает жесткое разрешение `FWP_ACTION_PERMIT` со сбросом `FWPS_RIGHT_ACTION_WRITE` для корректно перенаправленных соединений, чтобы persistent Block-фильтры (weight 5) не блокировали штатный трафик через relay.
  - Добавлен [WfpGuardManager.cs](src/AppRoute.DriverControl/WfpGuardManager.cs) с P/Invoke `fwpuclnt.dll` (`SyncPersistentGuards`, `RemoveAllPersistentGuards`, `CountPersistentGuards`) и compile-time проверками размеров/смещений WFP-структур x64.
  - Обновлены `AppRoute.Service` (синхронизация persistent guard, `RegisterRelay`, фоновый heartbeat), `AppRoute.Cli` (`guard-sync`, `guard-status`, `recover-wfp`, `relay-supervised`, расширенный `driver-status`) и `AppRoute.Tests`.
- Итог проверки в VM `AppRoute-Lab`:
  - Managed-сборка (`dotnet build C:\AppRoute\Work\AppRoute.slnx`): 0 предупреждений, 0 ошибок.
  - Unit-тесты (`AppRoute.Tests`): 21 из 21 пройдены (включая `DriverRelayAsync`, `DriverStatusAsync` v2 и `WfpStructLayoutAsync`).
  - Нативная сборка драйвера (`/W4 /WX`) и тестовая подпись: успешно, без предупреждений.
  - `tools/run-watchdog-failclosed.ps1`: `WATCHDOG_FAILCLOSED_PASS timeouts=1 revocations=1` (`C:\AppRoute\Work\watchdog-failclosed-20261209-175328`). При заморозке `AppRouteLabService` через `NtSuspendProcess` watchdog прервал активный проксированный поток и заблокировал новое соединение (`AccessDenied`); при закрытии handle в `relay-supervised` без завершения PID отзыв и abort сработали через `IRP_MJ_CLEANUP`.
  - `tools/run-persistent-guard.ps1`: `PERSISTENT_GUARD_PASS` (`C:\AppRoute\Work\persistent-guard-20261209-175343`). После остановки драйвера `AppRouteLab` и службы целевой EXE остался заблокированным persistent-фильтрами (`AccessDenied`), неуправляемый EXE прошел (`DIRECT_ACCEPT`), а `recover-wfp` снял только объекты AppRoute и восстановил доступ.
  - Полная регрессия пройдена: `run-kernel-early-match.ps1` (`C:\AppRoute\Work\kernel-early-match-20261209-175412`), `run-flow-abort.ps1` (`C:\AppRoute\Work\flow-abort-20261209-175414`), `run-wfp-smoke.ps1` (`C:\AppRoute\Work\wfp-smoke-20261209-175417`), `run-child-inheritance.ps1` (`C:\AppRoute\Work\child-inheritance-20261209-175418`), `run-service-smoke.ps1` (`C:\AppRoute\Work\service-smoke-20261209-175421`), `run-service-failclosed.ps1` (`Graceful` `C:\AppRoute\Work\service-failclosed-graceful-20261209-175423` и `Crash` `C:\AppRoute\Work\service-failclosed-crash-20261209-175433`).
  - Очистка выполнена (`driver-clear`, `recover-wfp`, `PersistentGuardFilters=0`).
- Ограничения: `AppRouteLabService` остается с ручным запуском; еще не реализованы boot-time защита до старта BFE (P03.7-P03.8), SQLite/DPAPI/Named Pipes IPC и роли в службе (P06), прокси с паролями/HTTP/HTTPS в живом relay (P05), DNS (P07), UI (P08), внешний pcap и приемка (P00/P09).
- Точка возобновления: перейти к интеграции `PolicyStore` (SQLite + DPAPI) и Named Pipes IPC с проверкой прав клиента в `AppRoute.Service` (P06) либо к boot-time фильтрам (P03.7-P03.8). VM `AppRoute-Lab` работает, драйвер `AppRouteLab` загружен без правил и persistent-фильтров, `AppRouteLabService` остановлена.

## 09.12.2026, 17:58 МСК, интеграция SQLite/DPAPI, Named Pipes IPC и горячее переключение политики в службе (P06)

- Статус: завершено.
- Цель: перевести `AppRoute.Service` на постоянное хранение поколений политики и DPAPI-секретов в SQLite (`PolicyStore`), добавить горячее применение политики (prepare/commit/recover) без перезапуска службы, поддержку авторизованных прокси в живом relay, отслеживание/разрыв соединений и локальный Named Pipes IPC с проверкой токена/SID клиента.
- Исходное состояние: служба читает один статический `policy.json` при старте, не принимает команды по IPC, не использует `PolicyStore` и не поддерживает пароли прокси.
- Следующий шаг: добавить `IpcModels.cs` и `IpcTransport.cs`, расширить `PolicyStore.cs` и `WfpRelayServer.cs`, интегрировать их с `IpcServer.cs` в `AppRoute.Service`, добавить команды в `AppRoute.Cli` и провести сквозной тест в `AppRoute-Lab`.
- Итог реализации:
  - Добавлены [IpcModels.cs](src/AppRoute.Contracts/IpcModels.cs) (`ServiceProtectionState`, `ProtectionLevel`, `ServiceStatusDto`, `ActiveConnectionDto`, `ProxyTestResultDto`, `IpcRequest`, `IpcResponse`) и [IpcTransport.cs](src/AppRoute.Core/IpcTransport.cs) (длинный префикс 4 байта до 1 МБ, `TokenImpersonationLevel.Identification`).
  - Расширен [PolicyStore.cs](src/AppRoute.Storage/PolicyStore.cs): добавлены `AbortPendingAsync`, `GetMaxGenerationAsync`, `DeleteCredentialsAsync`, `LoadCredentialsMapAsync` и `EnsureRestrictedDirectory` (ACL SYSTEM/Administrators без доступа для Users).
  - Обновлены [RelayPump.cs](src/AppRoute.Proxy/RelayPump.cs) и [WfpRelayServer.cs](src/AppRoute.Proxy/WfpRelayServer.cs): атомарный `UpdatePolicy` без перезапуска слушателей, учет активных соединений по `ConnectionId` со счетчиками `BytesSent`/`BytesReceived`, `TryDisconnect` и `DisconnectStaleConnections`.
  - Добавлен [IpcServer.cs](src/AppRoute.Service/IpcServer.cs) (`\\.\pipe\AppRouteControl` с запретом `NetworkSid`, захватом токена через `RunAsClient` и проверкой `WindowsPrincipal` вне имперсонации, чтобы не загружать `System.Security.Claims` под `Identification`-токеном) и интегрирован в [AppRoute.Service/Program.cs](src/AppRoute.Service/Program.cs) с prepare/commit/recover, восстановлением из SQLite при рестарте без `policy.json` и `TestProxy`.
  - Добавлены команды `service-status`, `service-apply`, `service-set-secret`, `service-delete-secret`, `service-test-proxy`, `service-connections`, `service-disconnect` в [AppRoute.Cli/Program.cs](src/AppRoute.Cli/Program.cs), `mock-socks-auth` в [AppRoute.LabProbe/Program.cs](tests/AppRoute.LabProbe/Program.cs) и 3 новых unit-теста в [AppRoute.Tests/Program.cs](tests/AppRoute.Tests/Program.cs).
- Итог проверки в VM `AppRoute-Lab`:
  - Managed-сборка (`dotnet build C:\AppRoute\Work\AppRoute.slnx`): 0 предупреждений, 0 ошибок.
  - Unit-тесты (`AppRoute.Tests`): 24 из 24 пройдены.
  - `tools/run-service-ipc-and-storage.ps1`: `SERVICE_IPC_STORAGE_PASS` (`C:\AppRoute\Work\service-ipc-20261209-180730`). Проверены: старт с Policy A, сохранение DPAPI-секрета через IPC, горячее переключение на Policy B с авторизацией SOCKS5, `service-test-proxy`, перезапуск службы без `policy.json` с восстановлением поколения и DPAPI-секрета из SQLite, `service-connections` + `service-disconnect`, отказ обычному пользователю (`AccessDenied` для `ApplyPolicy`/`SetProxySecret` и запрет чтения `approute.db` через `LogonUserW`), устойчивость к битым и слишком длинным IPC-фреймам (`InvalidRequest`).
  - Полная регрессия (все 9 сценариев) пройдена: `run-watchdog-failclosed.ps1` (`C:\AppRoute\Work\watchdog-failclosed-20261209-180759`), `run-persistent-guard.ps1` (`C:\AppRoute\Work\persistent-guard-20261209-180811`), `run-kernel-early-match.ps1` (`C:\AppRoute\Work\kernel-early-match-20261209-180823`), `run-flow-abort.ps1` (`C:\AppRoute\Work\flow-abort-20261209-180825`), `run-wfp-smoke.ps1` (`C:\AppRoute\Work\wfp-smoke-20261209-180828`), `run-child-inheritance.ps1` (`C:\AppRoute\Work\child-inheritance-20261209-180830`), `run-service-smoke.ps1` (`C:\AppRoute\Work\service-smoke-20261209-180832`), `run-service-failclosed.ps1` (`Graceful` `C:\AppRoute\Work\service-failclosed-graceful-20261209-180834` и `Crash` `C:\AppRoute\Work\service-failclosed-crash-20261209-180844`).
  - После очистки (`driver-clear`, `recover-wfp`, удаление тестовой БД): `PersistentGuardFilters=0`.
- Ограничения: `AppRouteLabService` остается с ручным запуском; еще не реализованы Global Secure DNS (P07), WPF-интерфейс поверх IPC (P08), boot-time guard до старта BFE (P03.7-P03.8), внешний pcap и приемка P09, release-подпись и MSI (P10).
- Точка возобновления: перейти к P07 (Global Secure DNS), P08 (WPF/MVVM интерфейс поверх проверенного Named Pipes IPC) либо к P03.7-P03.8 (boot-time фильтры). VM `AppRoute-Lab` работает, драйвер `AppRouteLab` загружен без правил и persistent-фильтров, `AppRouteLabService` остановлена.

## 09.12.2026, 18:15 МСК, Global Secure DNS: DoH через прокси, split DNS, WFP-защита 53/853 и compare-and-restore (P07)

- Статус: завершено.
- Цель: реализовать режим Global Secure DNS с локальным UDP/TCP-резолвером на loopback, DoH поверх `ProxyConnector`, split DNS по суффиксам без fallback на публичный резолвер, WFP-блокировкой внешних портов 53/853 и безопасным восстановлением DNS адаптеров (compare-and-restore, сценарий A12).
- Исходное состояние: `AppRoute.Service` поддерживает SQLite/DPAPI и Named Pipes IPC в режиме `SystemDns`.
- Следующий шаг: добавить `DnsModels.cs` и миграцию SQLite v2 в `PolicyStore`, реализовать проект `AppRoute.Dns` (`DnsMessageCodec`, `DohClient`, `LocalDnsServer`, `AdapterDnsManager`), расширить `WfpGuardManager` фильтрами DNS 53/853, интегрировать в службу/CLI/тесты и проверить в `AppRoute-Lab`.
- Итог реализации:
  - Расширены [DnsModels.cs](src/AppRoute.Contracts/DnsModels.cs), [IpcModels.cs](src/AppRoute.Contracts/IpcModels.cs) и [PolicyStore.cs](src/AppRoute.Storage/PolicyStore.cs) (миграция SQLite v1 -> v2 с таблицами `dns_config` и `dns_snapshots`, сохранение и чтение конфигурации DNS и снимков адаптеров).
  - Добавлен проект [AppRoute.Dns](src/AppRoute.Dns/AppRoute.Dns.csproj) и включен в `AppRoute.slnx`: [DnsMessageCodec.cs](src/AppRoute.Dns/DnsMessageCodec.cs), [DohClient.cs](src/AppRoute.Dns/DohClient.cs) (DoH поверх `ProxyConnector` с проверкой TLS-имени `Host` при подключении по `BootstrapIp`), [LocalDnsServer.cs](src/AppRoute.Dns/LocalDnsServer.cs) (loopback UDP/TCP, кэш с учетом TTL и ограничением размера, усечение UDP `TC=1` + TCP fallback, split DNS по суффиксам без fallback в DoH/DNS провайдера с ответом `SERVFAIL`) и [AdapterDnsManager.cs](src/AppRoute.Dns/AdapterDnsManager.cs) (`ApplyLoopbackDns`, `CompareAndRestore` с детекцией конфликтов).
  - В [WfpGuardManager.cs](src/AppRoute.DriverControl/WfpGuardManager.cs) добавлены `SyncDnsLeakGuards` / `CountDnsLeakGuards` и отдельный persistent sublayer `DnsSublayerKey` (`weight = 0x7ffe`) для 8 фильтров на `ALE_AUTH_CONNECT_V4/V6` (permit `AppRoute.Service.exe` на 53/853 с `weight = 12`, block внешних 53/853 с `weight = 10` и исключением loopback для порта 53).
  - В [Driver.cpp](src/AppRoute.Driver/Driver.cpp) (`RegisterCallout`) тип действия callout-фильтров `ALE_CONNECT_REDIRECT_V4/V6` и `ALE_AUTH_CONNECT_V4/V6` заменен с `FWP_ACTION_CALLOUT_TERMINATING` на `FWP_ACTION_CALLOUT_UNKNOWN`: поскольку `ClassifyConnect`/`ClassifyAuthorization` возвращают `FWP_ACTION_CONTINUE` для неуправляемых процессов, прежнее значение нарушало контракт WFP и мешало срабатыванию `DnsSublayerKey` при активном драйвере.
  - Обновлены [AppRoute.Service/IpcServer.cs](src/AppRoute.Service/IpcServer.cs), [AppRoute.Service/Program.cs](src/AppRoute.Service/Program.cs) (IPC `GetDnsStatus`/`SetDnsConfig`/`RestoreDns` и авто-восстановление `GlobalSecureDns` при старте), [AppRoute.Cli/Program.cs](src/AppRoute.Cli/Program.cs) (`service-dns-set`, `service-dns-status`, `service-dns-restore`, `dns-query`), [AppRoute.LabProbe/Program.cs](tests/AppRoute.LabProbe/Program.cs) (`mock-socks-forward`, `mock-doh`, `mock-split-dns`), [AppRoute.Tests/Program.cs](tests/AppRoute.Tests/Program.cs) и [tools/run-dns-protection.ps1](tools/run-dns-protection.ps1).
- Итог проверки в VM `AppRoute-Lab`:
  - Managed-сборка (`dotnet build C:\AppRoute\Work\AppRoute.slnx -c Debug`): `0 Warning(s), 0 Error(s)`.
  - Unit-тесты (`AppRoute.Tests`): `29/29 passed` (включая 5 новых DNS/Storage v2 тестов).
  - Нативная пересборка драйвера `AppRoute.Driver.vcxproj` (`Debug|x64`), тестовая подпись (`0 warnings, 0 errors`) и запуск `AppRouteLab`: успешно.
  - `tools/run-dns-protection.ps1`: `DNS_PROTECTION_PASS` (`C:\AppRoute\Work\dns-protection-20261209-184243`, `Mode=GlobalSecureDns ResolverRunning=True ListenPort=53 WfpDnsGuardFilters=8 TotalQueries=6 CacheHits=2 DohQueries=2 SplitDnsQueries=2 TruncatedUdpReplies=1 TcpQueries=1 FailedQueries=1 SnapshotCount=1`). Подтверждены: блокировка `8.8.8.8:53` TCP (`AccessDenied`), `8.8.8.8:853` TCP (`AccessDenied`) и `8.8.8.8:53` UDP (таймаут без ответа DNS), DoH через SOCKS5 и кэш, UDP `TC=1` с TCP fallback, split DNS без утечки отказа `fail.corp.local` в DoH, а также сценарий A12 (после ручной смены DNS на `9.9.9.9` переход в `SystemDns` вернул `conflicts=1` и `actual=9.9.9.9`, сохранив `9.9.9.9`).
  - Регрессия в VM `AppRoute-Lab` (все 7 сценариев завершились с кодом 0): `run-wfp-smoke.ps1` (`C:\AppRoute\Work\wfp-smoke-20261209-184331`), `run-wfp-udp-block.ps1` (`C:\AppRoute\Work\wfp-udp-block-v4-20261209-184332`), `run-wfp-failclosed.ps1` (`C:\AppRoute\Work\wfp-failclosed-20261209-184340`), `run-persistent-guard.ps1` (`C:\AppRoute\Work\persistent-guard-20261209-184349`), `run-watchdog-failclosed.ps1` (`C:\AppRoute\Work\watchdog-failclosed-20261209-184401`), `run-service-ipc-and-storage.ps1` (`C:\AppRoute\Work\service-ipc-20261209-184414`), `run-service-smoke.ps1` (`C:\AppRoute\Work\service-smoke-20261209-184423`).
  - Финальная очистка VM выполнена: `AppRouteLab` работает, `AppRouteLabService` остановлена, `C:\AppRoute\Service\data` удален, DNS интерфейса `Ethernet` переведен на DHCP, `PersistentGuardFilters=0`.
- Ограничения: `AppRouteLabService` остается с ручным запуском; не реализованы WPF/MVVM-интерфейс поверх IPC (P08), boot-time guard до старта BFE (P03.7-P03.8), внешняя pcap-проверка и приемка P09, release-подпись и MSI (P10).
- Точка возобновления: перейти к P08 (WPF/MVVM-интерфейс поверх Named Pipes IPC) либо к P03.7-P03.8 (boot-time фильтры). VM `AppRoute-Lab` работает, драйвер `AppRouteLab` загружен без правил и persistent-фильтров, `AppRouteLabService` остановлена.

## 09.12.2026, 18:50 МСК, ранняя защита загрузки GlobalBootGuard и проверка после перезагрузки (P03.7-P03.8)

- Статус: завершено.
- Цель: реализовать явный режим `GlobalBootGuard` на базе `FWPM_FILTER_FLAG_BOOTTIME` (исключения loopback/DHCP/NDP, блокировка прочего исходящего трафика до старта BFE), сохранение настройки в SQLite (схема v3), IPC-команду службы, команды CLI и проверку выживаемости persistent/boot-фильтров через реальную перезагрузку `AppRoute-Lab`.
- Исходное состояние: P07 (`Global Secure DNS`) завершен, `AppRoute.Service` хранит политику и DNS-конфигурацию в SQLite (v2), `BootProtection` в `ServiceStatusDto` всегда равен `Inactive`.
- Следующий шаг: добавить `SyncBootGuard`/`CountBootGuards` в `WfpGuardManager`, миграцию SQLite v3 в `PolicyStore`, IPC `SetBootGuard` в `AppRoute.Service`, команды `boot-guard-set` и `service-boot-guard` в `AppRoute.Cli`, unit-тест и live-проверку с перезагрузкой VM.
- Итог реализации:
  - В [WfpGuardManager.cs](src/AppRoute.DriverControl/WfpGuardManager.cs) добавлены `BootSublayerKey` (`weight = 0x7ffd`), `ConditionIpProtocol`, `SyncBootGuard` и `CountBootGuards`: устанавливаются 7 `FWPM_FILTER_FLAG_BOOTTIME`-фильтров на `ALE_AUTH_CONNECT_V4/V6` (разрешение loopback V4/V6, DHCPv4 UDP/67, DHCPv6 UDP/547, ICMPv6/NDP с `weight = 12` и блокировка прочего исходящего трафика V4/V6 с `weight = 10`). `EnumerateFilterIds` и `RemoveAllPersistentGuards` поддерживают очистку как `FWPM_FILTER_FLAG_PERSISTENT`, так и `FWPM_FILTER_FLAG_BOOTTIME` фильтров AppRoute.
  - В [IpcModels.cs](src/AppRoute.Contracts/IpcModels.cs) добавлено поле `GlobalBootGuard`; в [PolicyStore.cs](src/AppRoute.Storage/PolicyStore.cs) выполнена миграция SQLite v2 -> v3 (`app_settings`, `SetSettingAsync`, `GetSettingAsync`).
  - В [AppRoute.Service/Program.cs](src/AppRoute.Service/Program.cs) добавлена команда IPC `SetBootGuard`, восстановление `global_boot_guard` при старте и реальный расчет `BootProtection` в `BuildStatusDto`.
  - В [AppRoute.Cli/Program.cs](src/AppRoute.Cli/Program.cs) добавлены `boot-guard-set <on|off>`, `service-boot-guard <on|off>` и вывод `BootProtection=...` в `service-status` / `BootGuardFilters=...` в `guard-status`.
  - Добавлен unit-тест `PolicyStoreV3SettingsAsync` в [AppRoute.Tests/Program.cs](tests/AppRoute.Tests/Program.cs) и сценарий [tools/run-boot-guard.ps1](tools/run-boot-guard.ps1).
- Итог проверки в VM `AppRoute-Lab`:
  - Managed-сборка (`dotnet build C:\AppRoute\Work\AppRoute.slnx -c Debug`): `0 Warning(s), 0 Error(s)`.
  - Unit-тесты (`AppRoute.Tests`): `30/30 passed`.
  - `tools/run-boot-guard.ps1`: `BOOT_GUARD_PASS` (`C:\AppRoute\Work\boot-guard-20261209-185127`). Подтверждена установка 7 фильтров `FWPM_FILTER_FLAG_BOOTTIME` в `netsh wfp show filters`, отсутствие блокировки обычного трафика при работающем BFE, сохранение `BootProtection=Active` после рестарта службы и чистое удаление при выключении.
  - Тест с реальной перезагрузкой `AppRoute-Lab` (`shutdown.exe /r /t 0 /f`): `REBOOT_BOOT_GUARD_PASS`. После перезагрузки (до старта службы `AppRouteLabService` и драйвера `AppRouteLab`) сохранились `PersistentGuardFilters=2` и `BootGuardFilters=7`, а целевой `AppRoute.LabProbe.exe` был заблокирован с `SocketException socket_error=AccessDenied` (`DIRECT_NONE`). Жесткий сброс питания Hyper-V (`Restart-VM -Force`) без ожидания сброса кэша реестра потерял только что записанные persistent-фильтры, тогда как штатная перезагрузка ОС надежно их сохранила; после очистки `PersistentGuardFilters=0 BootGuardFilters=0`.
- Ограничения: внешний pcap на физическом коммутаторе до запуска сети Windows внутри гостя отсутствует; до BFE проверена конфигурация boot-time фильтров через `netsh wfp` и выживаемость через перезагрузку.
- Точка возобновления: перейти к P08 (WPF/MVVM-интерфейс `AppRoute.UI` и команды CLI `status`, `validate`, `diagnostics`, `run`).

## 09.12.2026, 18:54 МСК, WPF/MVVM-интерфейс AppRoute.UI и пользовательские команды CLI (P08)

- Статус: завершено.
- Цель: реализовать графический клиент [AppRoute.UI](src/AppRoute.UI/AppRoute.UI.csproj) (WPF/MVVM на .NET 10, Windows 11, трей, работа без повышения прав, reconnect при рестарте службы, раздельные индикаторы Driver/Service/Transport/DNS/Boot/FailClosed) и недостающие команды CLI (`status`, `validate`, `diagnostics`, `run`).
- Исходное состояние: `AppRoute.Service` предоставляет полный Named Pipes IPC (политика, секреты, `TestProxy`, `GetConnections`, `DisconnectConnection`, DNS, `SetBootGuard`); CLI имеет низкоуровневые `service-*` и `run-lab` команды.
- Следующий шаг: проверить права чтения `GetPolicy`/`GetConnections` для обычного пользователя в `IpcServer`, создать `src/AppRoute.UI` и подключить к `AppRoute.slnx`, расширить `AppRoute.Cli`, добавить unit-тесты и провести live-проверку UI `--smoke-test` и CLI в `AppRoute-Lab`.
- Итог реализации:
  - В [IpcServer.cs](src/AppRoute.Service/IpcServer.cs) обычному локальному пользователю разрешены только безопасные команды чтения (`GetStatus`, `GetDnsStatus`, `GetPolicy`, `GetConnections`); все мутирующие команды и работа с секретами/разрывом соединений по-прежнему требуют прав администратора.
  - В [UiSupport.cs](src/AppRoute.Core/UiSupport.cs) добавлены `ProtectionBadgeHelper` (статус `Protected` выдается только при `State=Ready` и `TransportProtection=Active` и не маскирует `Applying`/`FailClosed`/`RestartRequired`/`Degraded` или `SystemDns`), `RulePreviewHelper` (объяснение выбора правила по приоритету) и `DiagnosticsPackager` (ZIP-архив с автоматическим редактированием секретов/полей `password`).
  - Создан проект [AppRoute.UI](src/AppRoute.UI/AppRoute.UI.csproj) и добавлен в `AppRoute.slnx`: [MainViewModel.cs](src/AppRoute.UI/ViewModels/MainViewModel.cs), [RelayCommand.cs](src/AppRoute.UI/ViewModels/RelayCommand.cs), [MainWindow.xaml](src/AppRoute.UI/MainWindow.xaml), [MainWindow.xaml.cs](src/AppRoute.UI/MainWindow.xaml.cs), [App.xaml](src/AppRoute.UI/App.xaml), [App.xaml.cs](src/AppRoute.UI/App.xaml.cs). Реализованы вкладки `Dashboard`, `Applications` (подбор EXE и процессов, приоритеты, предпросмотр маршрута), `Proxies` (CRUD, DPAPI-секреты, `Test Proxy`, отметка недоступности UDP relay и Bypass TUN в MVP), `DNS` (`SystemDns`/`GlobalSecureDns`, DoH, split DNS, отчет конфликтов восстановления), `Activity` (с пометкой `Unknown` для прямого трафика) и `Settings & Boot` (`GlobalBootGuard`, экспорт диагностики, трей с `Exit UI` без остановки службы и `--smoke-test`).
  - В [AppRoute.Cli/Program.cs](src/AppRoute.Cli/Program.cs) добавлены команды `status`, `validate`, `diagnostics` (через `wevtutil.exe` + `DiagnosticsPackager`) и `run --profile <policy.json> -- <exe> [args...]`.
  - Добавлены 2 unit-теста в [AppRoute.Tests/Program.cs](tests/AppRoute.Tests/Program.cs) и сценарий [tools/run-ui-and-cli-smoke.ps1](tools/run-ui-and-cli-smoke.ps1).
- Итог проверки в VM `AppRoute-Lab`:
  - Managed-сборка (`dotnet build C:\AppRoute\Work\AppRoute.slnx -c Debug`): `0 Warning(s), 0 Error(s)` (все 11 проектов).
  - Unit-тесты (`AppRoute.Tests`): `32/32 passed`.
  - Публикация Release: `AppRoute.Service` (`C:\AppRoute\Service`) и `AppRoute.UI` (`C:\AppRoute\UI`) успешно.
  - `tools/run-ui-and-cli-smoke.ps1`: `UI_AND_CLI_SMOKE_PASS` (`C:\AppRoute\Work\ui-cli-smoke-20261209-190134`). Проверены `cli validate` (валидный и с дубликатом приоритета), `cli status`, `cli diagnostics`, реальный запуск `AppRoute.UI.exe --smoke-test` (`ServiceState=Ready`, `BadgeKind=ProtectedWithDnsNotice`), повторное подключение UI после рестарта службы и `cli run --profile ... -- ...` (`RUN_LAB_REGISTERED`, `TARGET_PROXIED`).
  - Регрессия `tools/run-service-ipc-and-storage.ps1`: `SERVICE_IPC_STORAGE_PASS` (`C:\AppRoute\Work\service-ipc-20261209-190142`).
- Ограничения: `AppRouteLabService` остается с ручным запуском; еще не выполнены формальная приемка A01-A16/Driver Verifier/нагрузочные замеры (P09) и пакет установки/обновления/удаления (P10).
- Точка возобновления: выполнить P09 (`run-acceptance-matrix.ps1` с `pktmon`, `run-perf-benchmark.ps1`, Driver Verifier под чекпоинтом VM и `docs/acceptance-report.md`).

## 09.12.2026, 19:03 МСК, техническая приемка A01-A16, pktmon, замеры производительности и Driver Verifier (P09)

- Статус: завершено.
- Цель: автоматизировать и прогнать в `AppRoute-Lab` матрицу приемки `A01-A16` (включая `A02`, `A14`, `A15` и захват пакетов `pktmon`), измерить idle CPU/RAM и пропускную способность/поток соединений (`run-perf-benchmark.ps1`), проверить драйвер под Windows Driver Verifier с контрольной точкой VM и зафиксировать честный отчет в `docs/acceptance-report.md`.
- Исходное состояние: все этапы P01-P08 и P03.7-P03.8 реализованы и проходят лабораторные тесты в `AppRoute-Lab`; собраны и опубликованы драйвер, служба, CLI и WPF UI.
- Следующий шаг: добавить `tools/run-acceptance-matrix.ps1` и `tools/run-perf-benchmark.ps1`, прогнать оба в `AppRoute-Lab`, затем создать чекпоинт `Before Driver Verifier`, прогнать ключевые сценарии под `verifier.exe` и записать `docs/acceptance-report.md`.
- Итог реализации и найденные дефекты:
  - Исправлена гонка поколений между ранним сопоставлением ядра (`ProcessNotify` с `driverGen`) и периодическим обновлением snapshot (`DiscoverRoutes` с `snapGen`): в [WfpRelayServer.cs](src/AppRoute.Proxy/WfpRelayServer.cs) разрешено окно поколений активной политики `[state.ActiveGeneration, maxGeneration]`, а в [AppRoute.Service/Program.cs](src/AppRoute.Service/Program.cs) убран лишний подъем нижней границы поколения `relay.UpdatePolicy` при обновлении live-списка PID той же политики (ошибки `StaleOrUnknownPolicy` устранены).
  - Исправлена проверка вывода `guard-status` в [tools/run-persistent-guard.ps1](tools/run-persistent-guard.ps1) после добавления `BootGuardFilters=...`.
  - Созданы [tools/run-acceptance-matrix.ps1](tools/run-acceptance-matrix.ps1) (19 прогонов из существующих скриптов + `A02` + `A14` + `A15` + `pktmon`), [tools/run-perf-benchmark.ps1](tools/run-perf-benchmark.ps1) и [docs/acceptance-report.md](docs/acceptance-report.md).
- Итог проверки в VM `AppRoute-Lab`:
  - Managed-сборка: `0 Warning(s), 0 Error(s)`; unit-тесты `AppRoute.Tests`: `32/32 passed`.
  - `tools/run-acceptance-matrix.ps1`: `ACCEPTANCE_MATRIX_PASS` (`C:\AppRoute\Work\acceptance-20261209-191448`), включая все 19 регрессионных и целевых скриптов, `PASS A02`, `PASS A14` и `PASS A15 + pktmon` (8 параллельных auth-соединений, 0 ушедших прямых пакетов на `Ethernet`, `ActiveRelayConnections=0`).
  - `tools/run-perf-benchmark.ps1`: `PERF_BENCH_PASS` (`idle_ws_mb=56.39`, `idle_priv_mb=24.94`, `idle_handles=374`, `post_handles=374`, `direct_loopback_mbps=31952`, `socks5_handshakes_per_sec=3365.9`, `idle_cpu_pct=2.655` при опросе 250 мс в 2 ГБ VM).
  - Driver Verifier (`verifier.exe /flags 0x00000009 /driver AppRoute.Driver.sys` под чекпоинтом `Before Driver Verifier`): `DRIVER_VERIFIER_PASS` (`run-wfp-smoke.ps1`, `run-flow-abort.ps1`, `run-watchdog-failclosed.ps1` пройдены без BSOD/утечек, затем `verifier /reset` и возврат в штатный режим).
- Ограничения (честно вынесены в `docs/acceptance-report.md`): 24-часовой soak, внешний pcap за пределами VM, аппаратный S3 sleep/resume, production EV/WHQL-подпись и проверка на хосте с включенным Secure Boot/HVCI без Test Mode.
- Точка возобновления: перейти к P10 (сборка версионированного пакета, скрипты установки/обновления N->N+1/ремонта/удаления/offline-восстановления и финальная актуализация документации).

## 09.12.2026, 19:20 МСК, пакет распространения, жизненный цикл Install/Upgrade/Uninstall и итоговая документация (P10)

- Статус: завершено.
- Цель: создать воспроизводимый сборочный скрипт версионированного пакета `tools/build-release-bundle.ps1` (`manifest.sha256.json`), административные скрипты жизненного цикла (`Install-AppRoute.ps1`, `Uninstall-AppRoute.ps1`, `Repair-AppRoute.ps1`, `Recover-AppRouteOffline.ps1`), прогнать автоматический тест жизненного цикла `tools/run-installer-lifecycle.ps1` в `AppRoute-Lab` (чистая установка -> обновление N -> N+1 -> отказ на битом SHA-256 -> удаление с DNS compare-and-restore -> возврат лабораторной среды), и актуализировать документацию (`docs/install-and-recovery.md`, `docs/release-notes.md`, `docs/platform-matrix.md`, `docs/signing.md`, `docs/driver-abi.md`, `INFO.md`, `PLAN.md`).
- Исходное состояние: этап P09 завершен и зафиксирован в `docs/acceptance-report.md`; код в досье проверен в `AppRoute-Lab`.
- Следующий шаг: проверить конфигурацию Release для `AppRoute.Driver.vcxproj`, написать скрипты пакета и жизненного цикла, выполнить `run-installer-lifecycle.ps1` в VM и обновить документацию проекта.
- Итог реализации:
  - Добавлен [tools/build-release-bundle.ps1](tools/build-release-bundle.ps1): собирает Release-драйвер (`AppRoute.Driver.vcxproj`), подписывает тестовым сертификатом, публикует Release `AppRoute.Service`, `AppRoute.UI`, `AppRoute.Cli`, включает скрипты `tools/installer/*`, формирует `version.json` и `manifest.sha256.json` и упаковывает `AppRoute-<Version>-win-x64.zip`.
  - Созданы административные скрипты [Install-AppRoute.ps1](tools/installer/Install-AppRoute.ps1) (preflight, проверка всех SHA-256 до изменения системы, резервная копия и автооткат, ACL `SYSTEM`/`Administrators`, SCM `depend= BFE`), [Uninstall-AppRoute.ps1](tools/installer/Uninstall-AppRoute.ps1) (`service-dns-restore` с сохранением ручных изменений DNS, снятие только объектов AppRoute, удаление служб и бинарников), [Repair-AppRoute.ps1](tools/installer/Repair-AppRoute.ps1) и [Recover-AppRouteOffline.ps1](tools/installer/Recover-AppRouteOffline.ps1).
  - Добавлен e2e-тест жизненного цикла [tools/run-installer-lifecycle.ps1](tools/run-installer-lifecycle.ps1).
  - Написаны [docs/install-and-recovery.md](docs/install-and-recovery.md) и [docs/release-notes.md](docs/release-notes.md); актуализированы [docs/platform-matrix.md](docs/platform-matrix.md), [docs/signing.md](docs/signing.md), [INFO.md](INFO.md) и [PLAN.md](PLAN.md) (честно отмечены только выполненные в `AppRoute-Lab` критерии; production EV/WHQL-подпись, тест на чистой ОС с Secure Boot/HVCI, 24h soak и P11 оставлены открытыми).
- Итог проверки в VM `AppRoute-Lab`:
  - `tools/run-installer-lifecycle.ps1`: `INSTALLER_LIFECYCLE_PASS version=0.9.0->0.9.1 root=C:\AppRoute\PkgTest`. Проверены: сборка Release-пакетов `0.9.0` и `0.9.1` (по 108 файлов), чистая установка `0.9.0` с применением политики, отказ битого пакета с несовпадением SHA-256 без порчи работающей `0.9.0`, обновление `0.9.0 -> 0.9.1` с сохранением поколения политики в SQLite и проверкой `AppRoute.UI.exe --smoke-test`, ремонт `Repair-AppRoute.ps1` и удаление `Uninstall-AppRoute.ps1` с сохранением ручной настройки DNS `9.9.9.9` (`conflicts=1`, `PersistentGuardFilters=0 BootGuardFilters=0`).
  - После возврата стенда проверено чистое состояние `AppRoute-Lab`: `SERVICE=Stopped DRIVER=Running PersistentGuardFilters=0 BootGuardFilters=0`, DNS интерфейса `Ethernet` сброшен на DHCP.
- Ограничения: публичный релиз за пределами `AppRoute-Lab` требует EV-сертификата, attestation/WHQL-подписи Microsoft, сборки MSI под выбранный инсталлятор, проверки на чистой Windows 11 без Test Mode с Secure Boot/HVCI, 24h soak-теста и внешнего pcap.
- Точка возобновления: лабораторный MVP P01-P10 завершен полностью; дальнейшие шаги: производственная подпись Microsoft / MSI для релиза либо пост-MVP расширения P11 (`Bypass TUN`, `Docker/WSL`, `UDP ASSOCIATE`).

## 09.12.2026, 22:00 МСК, добавление второго backend перехвата на базе WHQL-подписанного Wintun (Secure Boot / HVCI без testsigning)

- Статус: завершено.
- Цель: добавить в AppRoute полноценный второй backend перехвата на базе официально подписанного Microsoft WHQL драйвера Wintun (`wintun.dll` 0.14.1, amd64) с системным L3/L4 NAT-стеком (IPv4/IPv6 TCP + UDP NAT для `SystemDefault`, блокировка UDP для `Proxy`, наследование потомков, привязка исходящих сокетов к физическому NIC через `IP_UNICAST_IF`/`IPV6_UNICAST_IF`, динамическая WFP-сессия `FWPM_SESSION_FLAG_DYNAMIC` поверх persistent-фильтров `WfpGuardManager` для fail-closed при остановке и падении службы). Обеспечить работу AppRoute на обычной Windows 11 x64 со включенными Secure Boot и HVCI без `testsigning` и без собственной EV/WHQL-подписи ядра, сохранив полную обратную совместимость с лабораторным WFP-драйвером.
- Исходное состояние: этап P10 завершен, `AppRoute-Lab` работает, все 19 регрессионных сценариев WFP и `run-installer-lifecycle.ps1` пройдены.
- Итог реализации:
  - Скачан и проверен в `AppRoute-Lab` официальный `wintun-0.14.1.zip` (SHA-256 `07C256185D6EE3652E09FA55C0B673E2624B565E02C4B9091C79CA7D2F24EF51`), `amd64/wintun.dll` (SHA-256 `E5DA8447DC2C320EDC0FC52FA01885C103DE8C118481F683643CACC3220DAFCE`, Authenticode `Valid`, `CN=WireGuard LLC`, встроенный драйвер WHQL-подписан Microsoft); артефакты сохранены в `third_party/wintun/`.
  - Создан проект [src/AppRoute.Wintun](src/AppRoute.Wintun/AppRoute.Wintun.csproj):
    - [WintunNative.cs](src/AppRoute.Wintun/WintunNative.cs): загрузка `wintun.dll`, адаптер `AppRoute-TUN`, ring-сессия 4 MiB.
    - [IpHelperNative.cs](src/AppRoute.Wintun/IpHelperNative.cs): настройка IPv4 (`172.19.0.1/30`) и IPv6 (`fdfe:dcba:9876::1/126`), маршрутов `/1`, поиск физического egress NIC (`GetIpForwardTable2`), привязка исходящих сокетов (`IP_UNICAST_IF` в network byte order / `IPV6_UNICAST_IF` в host byte order) и определение PID владельца сокета (`GetExtendedTcpTable` / `GetExtendedUdpTable`).
    - [ProcessTreeResolver.cs](src/AppRoute.Wintun/ProcessTreeResolver.cs): получение `ProcessIdentity` и проверенной по монотонности `CreationTime` цепочки предков с коротким кешем.
    - [PacketNatEngine.cs](src/AppRoute.Wintun/PacketNatEngine.cs): stateless L3/L4 NAT для IPv4/IPv6 TCP (перенаправление в нативный стек ОС на локальный listener, обратная трансляция, пересчет контрольных сумм RFC 1071, синтез TCP RST, статус `Revoked` для корректной доставки `FIN`/`RST` при горячей смене политики) и UDP (блокировка `Proxy`/`Block`, проброс `SystemDefault`).
    - [WintunTunnelEngine.cs](src/AppRoute.Wintun/WintunTunnelEngine.cs): цикл приема/отправки пакетов по `WintunGetReadWaitEvent` (без 250 мс опроса процессов), dual-stack TCP relay через `ProxyConnector` + `RelayPump` + прямой TCP/UDP NAT для `SystemDefault`, правило Windows Firewall `AppRoute Wintun Relay Inbound` и интеграция с `WfpDynamicTunnelGuard`.
  - В [WfpGuardManager.cs](src/AppRoute.DriverControl/WfpGuardManager.cs) добавлен `WfpDynamicTunnelGuard` (`FWPM_SESSION_FLAG_DYNAMIC`): динамические `PERMIT` (вес 10) поверх persistent `BLOCK` (вес 5) только для TCP через LUID Wintun, loopback TCP и loopback порт 53; при остановке или аварийном завершении службы динамические фильтры мгновенно удаляются BFE.
  - Реализован dual-backend (`Wintun` и `WfpDriver`) в [RoutingBackends.cs](src/AppRoute.Service/RoutingBackends.cs) и [Program.cs](src/AppRoute.Service/Program.cs), добавлен `InterceptBackend` в `ServiceStatusDto`, вывод `Backend=...` в CLI и WPF UI, проброс `beforeUpstreamConnect` в `DohClient` и `LocalDnsServer`, исключение `AppRoute-TUN` в `AdapterDnsManager`, 4 новых unit-теста в `AppRoute.Tests`.
  - Обновлены [tools/build-release-bundle.ps1](tools/build-release-bundle.ps1) (`-Backend Wintun|Dual|WfpDriver`, по умолчанию `Wintun` без `.sys` и тестового `.cer`), [tools/installer/Install-AppRoute.ps1](tools/installer/Install-AppRoute.ps1), `Uninstall-AppRoute.ps1`, `Repair-AppRoute.ps1`, `Recover-AppRouteOffline.ps1`; создан e2e-тест [tools/run-wintun-e2e.ps1](tools/run-wintun-e2e.ps1).
- Найденные и исправленные в ходе проверки дефекты:
  - Узкое правило loopback в `WfpDynamicTunnelGuard`: исходное разрешение `FWP_CONDITION_FLAG_IS_LOOPBACK` без фильтра протокола пропускало UDP на локальный IP хоста (`UDP_LEAK`); сужено до loopback TCP и loopback порт 53, после чего тест UDP подтвердил `MANAGED_NONE`.
  - Гонка при горячем обрыве потока в `PacketNatEngine`: немедленное удаление записи NAT до прохождения `FIN`/`RST` от локального relay мешало доставке обрыва клиенту; заменено флагом `Revoked` (пропускает только `FIN`/`RST` от relay в сторону клиента и шлет RST на любые исходящие пакеты клиента).
- Итог проверки в VM `AppRoute-Lab`:
  - Managed-сборка решения (`12` проектов): `0 Warning(s), 0 Error(s)`; `AppRoute.Tests`: `36/36 passed`.
  - `tools/run-installer-lifecycle.ps1` на backend `Wintun`: `INSTALLER_LIFECYCLE_PASS version=0.9.0->0.9.1 root=C:\AppRoute\PkgTest` (целостность SHA-256, обновление с сохранением SQLite, `AppRoute.UI.exe --smoke-test`, ремонт, Global Secure DNS + сохранение ручного DNS `9.9.9.9` при удалении).
  - Переключение `AppRoute-Lab` в **`bcdedit /set testsigning off`** и Hyper-V **`SecureBoot = On`**, перезагрузка и прогон `tools/run-wintun-e2e.ps1`:
    - `SECURITY_POSTURE SecureBoot=True TestSigningOn=False`.
    - `WINTUN_E2E_PASS` (`C:\AppRoute\Work\wintun-e2e-20261209-221347`): все 8 сценариев пройдены без загрузки `AppRoute.Driver.sys`.
  - Собран готовый пакет `releases/AppRoute-0.9.2-win-x64.zip` (`109` файлов, `backend=Wintun`, без `.sys` и без тестового `.cer`).
  - Финальное состояние `AppRoute-Lab`: `SecureBoot=True TestSigningOn=False Service=Absent Driver=Absent PersistentGuardFilters=0 BootGuardFilters=0`, DNS на Ethernet в DHCP.
- Ограничения: при одновременной работе другого VPN с default-route TUN возможен конфликт маршрутов `/1` (сосуществование / `Bypass TUN` относится к P11); 24h soak, внешний pcap и аппаратный S3 sleep/resume остаются за пределами лабораторного прогона.
- Точка возобновления: пакет `releases/AppRoute-0.9.2-win-x64.zip` готов к установке на обычную Windows 11 x64 со включенными Secure Boot и HVCI без Test Mode; далее по желанию пользователя можно установить пакет на рабочий ПК (после явного согласия) или перейти к P11 (`Bypass TUN`, `Docker/WSL`, `UDP ASSOCIATE`).

## 09.12.2026, 22:20 МСК, реализация пост-MVP расширений P11 и desktop-полировки (версия 0.9.3)

- Статус: завершено.
- Цель: реализовать все оставшиеся задачи разработки за один проход: P11.1 (`Bypass TUN`, привязка к стабильному GUID интерфейса `OutboundInterfaceId` с `StrictInterfaceBinding` без fallback, детект конфликта стороннего VPN `VpnConflictDetected`, восстановление после сна/смены сети), P11.2 (профили и пресеты Docker Desktop / WSL2 с явным разграничением области действия и сохранением published ports), P11.3 (`SOCKS5 UDP ASSOCIATE` RFC 1928 с удержанием TCP control channel, проверкой источника и fail-closed при обрыве), P11.4 (резервные proxy-группы `FallbackProxyIds`, доменные условия `DestinationDomains` на базе достоверного TLS SNI / HTTP Host без глобального IP->domain кэша, per-app DNS правила `PerAppDnsRules`), а также ярлык в меню Пуск, режим `--minimized` в трей и опцию автозапуска UI в инсталляторе.
- Исходное состояние: версия `0.9.2` с backend `Wintun` проверена при `SecureBoot=True` и `TestSigningOn=False`.
- Итог реализации:
  - `AppRoute.Contracts`: расширены `ProxyDefinition` (`OutboundInterfaceId`, `StrictInterfaceBinding`, `EnableUdpAssociate`), `RuleDefinition` (`FallbackProxyIds`, `DestinationDomains`, `AllowUdp`), `ConnectionRequest` (`DestinationDomain`), `PolicyDecision` (`FallbackProxyIds`), `DnsConfiguration` (`PerAppDnsRules`), `DnsStatsDto` (`PerAppDnsQueries`), `ServiceStatusDto` (`VpnConflictDetected`, `VpnConflictDetail`) и `NetworkAdapterDto`.
  - `AppRoute.Core`: добавлены [TlsSniInspector.cs](src/AppRoute.Core/TlsSniInspector.cs) (RFC 6066 TLS ClientHello SNI + HTTP Host) и [PresetProfiles.cs](src/AppRoute.Core/PresetProfiles.cs) (`docker-desktop`, `wsl2`, `brave`, `chrome`, `claude-code`, `codex`); расширен `PolicyCompiler` (валидация и вычисление `FallbackProxyIds`, `DestinationDomains`, `AllowUdp` + `EnableUdpAssociate`).
  - `AppRoute.Proxy`: добавлен [Socks5UdpAssociateSession.cs](src/AppRoute.Proxy/Socks5UdpAssociateSession.cs), `ProxyConnector.ConnectChainAsync`, `ProxyError.InterfaceUnavailable` и параметр `initialClientBytes` в `RelayPump.RunAsync` для воспроизведения считанных SNI/Host байтов.
  - `AppRoute.Wintun` и `AppRoute.DriverControl`: добавлены `BindSocketForProxy`, `EnumerateAdapters`, `DetectForeignVpnConflict`, восстановление маршрутов при `NetworkAddressChanged`/`NetworkAvailabilityChanged` и выходе из сна (без зависимости от `SystemEvents`), `ProxyUdpNatSession` (SOCKS5 UDP ASSOCIATE), динамическое разрешение UDP через LUID Wintun при `AllowUdp`, SNI/Host инспекция и failover-цепочки в `WintunTunnelEngine`.
  - `AppRoute.Dns`, `AppRoute.Service`, `AppRoute.Cli`, `AppRoute.UI`, `tools/installer/*`: реализован `PerAppDnsRules` в `LocalDnsServer` с изолированным кэшем, IPC `GetAdapters`, команды CLI `approute adapters` и `approute presets`, новые поля и индикация `VPN CONFLICT` в WPF UI, ярлык `AppRoute.lnk` в меню Пуск и опция `-RegisterUiAutostart` (`--minimized` в трей) в `Install-AppRoute.ps1` и очистка в `Uninstall-AppRoute.ps1`.
- Итог сборки в `AppRoute-Lab`:
  - `dotnet build AppRoute.slnx -c Debug`: `0 Warning(s), 0 Error(s)` (12 проектов).
  - `AppRoute.Tests`: `39/39 passed`.
  - Собран Release-пакет `releases/AppRoute-0.9.3-win-x64.zip` (`111` файлов, `backend=Wintun`, без `.sys` и тестового `.cer`).
- Ограничения: по запросу пользователя дополнительные длительные E2E/полевые тесты (внешний VPN, Docker Desktop, реальный UDP ASSOCIATE сервер, 24h soak, внешний pcap) не запускались.
- Точка возобновления: разработка функционала MVP + P11 завершена; готовый пакет [releases/AppRoute-0.9.3-win-x64.zip](releases/AppRoute-0.9.3-win-x64.zip) готов к установке на Windows 11 x64 с Secure Boot и HVCI.

## 16.12.2026, 17:56 МСК, подготовка распакованной папки релиза 0.9.3 для установки

- Статус: завершено.
- Цель: подготовить готовую к установке папку релиза `releases/AppRoute-0.9.3-win-x64` из проверенного архива `releases/AppRoute-0.9.3-win-x64.zip`, проверить целостность всех файлов по `manifest.sha256.json` и подпись WHQL `wintun.dll`, добавить удобные `.cmd`-обертки для установки, удаления и аварийного восстановления, а также `README.txt` с инструкцией.
- Исходное состояние: архив `releases/AppRoute-0.9.3-win-x64.zip` собран 09.12.2026 в `AppRoute-Lab`, изменений в `src/`, `tools/` и `third_party/` после сборки нет; на основной Windows установлен `.NET 10.0.12` (`Microsoft.NETCore.App` и `Microsoft.WindowsDesktop.App`).
- Итог реализации и проверки:
  - Архив распакован в `releases/AppRoute-0.9.3-win-x64`.
  - Проверены размеры и SHA-256 всех `111` файлов по `manifest.sha256.json` (`VERIFY_OK files=111`).
  - Проверена цифровая подпись `Service\wintun.dll`: `Status=Valid` (`CN=WireGuard LLC`).
  - Добавлены обертки `Install-AppRoute.cmd`, `Uninstall-AppRoute.cmd`, `Recover-Offline.cmd` и инструкция `README.txt` (не затрагивают файлы из `manifest.sha256.json` и не копируются в `C:\Program Files\AppRoute`).
  - Сборка, тесты, служба и бинарники AppRoute на основной Windows не запускались.
- Точка возобновления: папка [releases/AppRoute-0.9.3-win-x64](releases/AppRoute-0.9.3-win-x64) готова к установке и тестированию пользователем на Windows 11 x64.

## 16.12.2026, 18:12 МСК, создание полноценного MSI-установщика (WiX v6) для AppRoute 0.9.3

- Статус: завершено.
- Цель: создать канонический проект WiX v6 MSI-установщика (`src/AppRoute.Installer`) с графическим мастером (выбор папки, дерево компонентов: автозапуск в трей, ярлыки, PATH, запуск после установки), фирменной иконкой и баннерами, нативной регистрацией службы `AppRouteLabService` (`--backend wintun`, зависимость от `BFE`, автоперезапуск при сбое), сохранением `Service\data` при обновлении и чистым удалением (восстановление DNS, `recover-wfp`, удаление правила брандмауэра). Собрать и проверить установку/удаление `AppRoute-0.9.3-win-x64.msi` внутри `AppRoute-Lab`.
- Исходное состояние: релизный бандл `AppRoute-0.9.3-win-x64` (`backend=Wintun`) собран и проверен; в `AppRoute-Lab` доступны `.NET 10.0.404` и `WixToolset.Sdk 6.0.2`.
- Итог реализации:
  - Созданы [src/AppRoute.Installer/AppRoute.Installer.wixproj](src/AppRoute.Installer/AppRoute.Installer.wixproj) (`WixToolset.Sdk 6.0.2`, `WixToolset.UI.wixext`, `WixToolset.Util.wixext`, x64, embedded CAB) и [src/AppRoute.Installer/Package.wxs](src/AppRoute.Installer/Package.wxs).
  - Добавлен генератор фирменных ресурсов [tools/generate-msi-assets.ps1](tools/generate-msi-assets.ps1) и сохранены ассеты `src/AppRoute.Installer/Assets/` (`AppRoute.ico`, `banner.bmp`, `dialog.bmp`).
  - Добавлен скрипт сборки [tools/build-release-msi.ps1](tools/build-release-msi.ps1) (ограничен VM `AppRoute-Lab`, проверяет подпись `wintun.dll`, добавляет `Service\backend.txt` и собирает `AppRoute-<version>-win-x64.msi`).
  - В мастере установки реализован поток без навязчивого экрана EULA (`WelcomeDlg -> CustomizeDlg -> VerifyReadyDlg -> ProgressDlg -> ExitDialog` с галочкой `Launch AppRoute`), дерево опций (ярлык на рабочем столе, CLI в системном `PATH`, автозапуск UI в трей), автоматическое закрытие `AppRoute.UI.exe` при обновлении/удалении и Custom Actions `WixQuietExec64` для `service-dns-restore`, `recover-wfp` и удаления правила брандмауэра при полном удалении.
- Итог сборки и проверки в `AppRoute-Lab`:
  - Сборка `AppRoute.Installer.wixproj`: `0 Warning(s), 0 Error(s)`.
  - Собран единый пакет [releases/AppRoute-0.9.3-win-x64.msi](releases/AppRoute-0.9.3-win-x64.msi) (`16 343 888` байт, SHA-256 `4E02789906DFDCD5F43949734CE23CB5062DED10F1EB97BA0A73C9B08C823568`).
  - Сквозной тест `MSI_LIFECYCLE_PASS` в `AppRoute-Lab`:
    - Установка `msiexec /i ... /qn`: `ExitCode=0`, служба `AppRouteLabService` (`AppRoute Routing Service`) запущена (`Automatic`), `AppRoute.Cli.exe service-status` вернул `State=Ready Backend=Wintun RelayHealthy=1`, `wintun.dll` `Valid`, ACL на `Service\data` защищен (`SYSTEM` и `Administrators`), созданы ярлыки (Пуск и Рабочий стол), автозапуск, системный `PATH` и запись в ARP (`AppRoute 0.9.3.0`).
    - Удаление `msiexec /x ... /qn`: `ExitCode=0`, служба, исполняемые файлы, ярлыки, автозапуск, `PATH`, ARP и правило брандмауэра удалены, `PersistentGuardFilters=0 BootGuardFilters=0`, база `Service\data\approute.db` сохранена (после теста папка данных в VM очищена).
  - Сборка, установка и бинарники AppRoute на основной Windows не запускались.
- Точка возобновления: готовый установщик [releases/AppRoute-0.9.3-win-x64.msi](releases/AppRoute-0.9.3-win-x64.msi) скопирован в досье и готов к установке на Windows 11 x64.

## 17.12.2026, 15:40 МСК, исправление цикла чтения Wintun после пропажи интернета на основной Windows

- Статус: исправлено и установлено на основной Windows, в лаборатории не проверено.
- Цель: устранить причину пропажи интернета после установки 0.9.3 на основной Windows.
- Исходное состояние: пользователь установил 0.9.3 в `<install-dir>` и запустил службу. Служба направляет весь трафик хоста в `AppRoute-TUN` (маршруты `0.0.0.0/1`, `128.0.0.0/1`, `::/1`, `8000::/1`). За 10 минут в журнал Application записано более 2000 событий `Wintun event WintunReceiveError:203`, в 15:07:53 служба аварийно завершилась (System 7031), браузер остался без сети. Интернет восстановлен: служба остановлена и переведена в `Disabled`, `Recover-AppRouteOffline.ps1` вернул `RemovedPersistentGuardFilters=0 PersistentGuardFilters=0 BootGuardFilters=0`.
- Причина: `WintunReceivePacket` вызывается через `delegate* unmanaged`, для таких вызовов среда .NET не сохраняет код ошибки, а `WintunSession.TryReceivePacket` читал `Marshal.GetLastWin32Error()`. Вместо `ERROR_NO_MORE_ITEMS (259)` при пустом кольце приходило устаревшее значение (203), поэтому цикл не ждал события чтения, а каждый раз писал ошибку в журнал и засыпал на 50 мс.
- Изменения: [src/AppRoute.Wintun/WintunNative.cs](src/AppRoute.Wintun/WintunNative.cs) читает код через `Marshal.SetLastSystemError(0)` и `Marshal.GetLastSystemError()` сразу после вызова (так же для `WintunCreateAdapter` и `WintunStartSession`); [src/AppRoute.Wintun/WintunTunnelEngine.cs](src/AppRoute.Wintun/WintunTunnelEngine.cs) пишет `WintunReceiveError` не чаще раза в 5 секунд со счетчиком; в [tools/run-wintun-e2e.ps1](tools/run-wintun-e2e.ps1) добавлена проверка `PASS_T9_NO_WINTUN_RECEIVE_ERRORS`.
- Проверка: по решению пользователя прогон в `AppRoute-Lab` не выполнялся. Затем пользователь попросил сразу поставить исправление на основную Windows: `AppRoute.Wintun` собран на хосте (`dotnet build -c Release`, 0 предупреждений), DLL подменена в `<install-dir>\Service` и `Cli`, исходная копия сохранена в `<install-dir>\Installer\backup-0.9.3-Wintun`.
- Обнаружено на хосте после первого исправления: ошибки чтения пропали (0 за прогон), но со службой google.com грузился 5-12 с, github.com обрывался. Захват pktmon на `AppRoute Tunnel` показал задержку 0.5-1 с между входом пакета в туннель и выдачей переписанного пакета. Метрики цикла: поток занят 100% времени, около 1000 вычислений политики за 10 с по 10 мс каждое.
- Причины и исправления:
  - На каждый UDP-датаграмм и каждый SYN цикл заново выгружал таблицу сокетов (`GetExtendedTcpTable`/`GetExtendedUdpTable`, дважды: размер и данные) и дерево процессов. Владелец UDP-порта теперь кэшируется на 2 с (`udpOwnerCache`); таблицы сокетов берутся из снимка не старше 1 с (для TCP только точное совпадение 4-tuple, при промахе снимок обновляется), размер буфера запоминается без пробного вызова ([IpHelperNative.cs](src/AppRoute.Wintun/IpHelperNative.cs)).
  - Повторный SYN уже принятого потока снова проходил полный поиск владельца. Теперь он переиспользует решение потока, окно 30 с ([PacketNatEngine.cs](src/AppRoute.Wintun/PacketNatEngine.cs), `IsSynRetransmit`).
  - Multicast и broadcast UDP (mDNS, SSDP, LLMNR, NetBIOS, маршрут `224.0.0.0/4` на туннеле) пересылались как обычные датаграммы, `IP_UNICAST_IF` на них не действует, копия возвращалась в туннель от самой службы с новым портом: петля около 1300 вычислений в секунду. Такие пакеты на туннеле отбрасываются (IPv4 `>=224.0.0.0` и подсеть туннеля, IPv6 `ff00::/8`), датаграммы самой службы повторно не пересылаются.
  - Пересылка UDP вынесена из потока пакетов в отдельный обработчик (`RunUdpForwardLoopAsync`, очередь 4096), выбор физического интерфейса кэшируется на 2 с.
  - Добавлено событие `WintunSlowPacketLoop` (занятость цикла >= 50% за 10 с или пакет >= 250 мс) со счетчиками вычислений политики и ожиданий.
- Итог на основной Windows (служба запущена, политика пустая): google.com 0.31-0.36 с, github.com 0.46-0.56 с (532 КБ полностью), google.com по IPv6 0.46-0.50 с; без службы 0.40/0.57/0.55 с. Цикл занят около 59 мс из 10 с. Служба `AppRouteLabService` работает, запуск `Automatic`.
- 17.12.2026, около 16:10: пользователь применил политику (0 правил, 1 прокси), в Chrome пропал интернет при работающем curl. Причина: relay завершал TCP-рукопожатие с приложением до соединения с сервером, поэтому недоступный адрес (часто IPv6 у провайдера) выглядел для Chrome установленным соединением, затем обрывался (`ERR_CONNECTION_CLOSED`, сотни `WintunRelayIoError`), а переход Chrome с IPv6 на IPv4 не срабатывал. Исправление: для Direct/SystemDefault (кроме `DeferredForDomainInspection`) NAT возвращает `PacketAction.HoldSyn`, служба сначала соединяется с сервером (`StartDirectPreconnect`, таймаут 10 с) и только затем отдает SYN relay; повторные SYN в ожидании отбрасываются; при неудаче приложение сразу получает RST (`BuildRstForHeldSyn`). Relay берет готовый сокет из `TcpNatFlow.PreconnectedSocket`, неиспользованный закрывается. Проверка: net-log Chrome на wikipedia.org, TCP connect p50 66 мс, DNS до 27 мс, страница со всеми запросами около 0.8 с, сетевых ошибок нет. example.com не открывается и без службы (`ERR_CONNECTION_RESET`, блокировка у провайдера).
- UI: надпись `Service disconnected: ...` в строке статуса оставалась после перезапуска службы, хотя опрос раз в 2 с уже переподключился (значок становился нормальным). [MainViewModel.cs](src/AppRoute.UI/ViewModels/MainViewModel.cs) заменяет ее на `Service reconnected.` при первом успешном опросе. Новая `AppRoute.UI.dll` положена в `<install-dir>\UI`, старая переименована в `AppRoute.UI.dll.old`; действует после перезапуска окна. Замечено: у `<install-dir>\UI` право Modify для Authenticated Users, любой пользователь может подменить файлы UI; нужно проверить ACL в установщике.
- Не проверено: unit-тесты, `tools/run-wintun-e2e.ps1`, работа с реальными Proxy-правилами (в политике пользователя 0 правил). Релизные `zip`/`msi` не пересобраны, в них старая `AppRoute.Wintun.dll`.
- Точка возобновления: прогнать unit-тесты и e2e в `AppRoute-Lab`, пересобрать релиз 0.9.4.


## 17.12.2026, 17:05 МСК, реализация всех 6 пунктов BACKLOG.md (UI UX, поиск прокси, тест до добавления, UAC) и выпуск 0.9.4

- Статус: завершено.
- Цель: реализовать все 6 пунктов из `BACKLOG.md` и собрать релиз `0.9.4` (ZIP + MSI) в `AppRoute-Lab`.
- Что сделано:
  - `AppRoute.Contracts/IpcModels.cs`: добавлены `IpcRequest.TestProxyDraft` и `ProxyTestResultDto.ExternalIp`.
  - `AppRoute.Proxy/ProxyDiscovery.cs`: реализован сканер прокси без пароля (`SOCKS5` + `HTTP CONNECT`, отсев `407`/auth/не-прокси) для `localhost` (через `GetExtendedTcpTable` с определением имени процесса) и `LAN` (приоритет ARP-соседей через `GetIpNetTable` + `/24` подсети, настраиваемые порты, кэш JSON).
  - `AppRoute.Service/Program.cs`: обработчик `TestProxy` теперь тестирует черновик `TestProxyDraft` до добавления в политику, поддерживает inline credentials и `localhost`, а при проверке `1.1.1.1:443` / `api.ipify.org:443` дополнительно определяет внешний IP/страну через туннель.
  - `AppRoute.UI`:
    - 3-кнопочный переключатель режима правила прямо в таблице `Applications` (`Включено` / `Напрямую` / `Блок`) с мгновенным применением и запоминанием `PreferredProxyId` в `%LOCALAPPDATA%\AppRoute\ui-preferences.json`, плюс выбор прокси по имени вместо GUID.
    - Окно `ProcessPickerWindow` ("Выбрать процесс...") с поиском, группировкой дублей, заголовками окон и иконками EXE (`AppIconCache`), иконки в таблице правил.
    - Вкладка `Proxies`: режим черновика "+ Новый прокси" с проверкой до добавления ("Проверить прокси" + "Добавить и сохранить"), цветной баннер статуса, кнопка "Сохранить и применить", живой `Test Target` (`1.1.1.1:443`), а также панель "Найденные прокси без пароля" с карточками, фоновым автопоиском (`localhost` + `LAN`), кнопкой добавления в 1 клик и сохранением кэша в `%LOCALAPPDATA%\AppRoute\discovered-proxies.json`.
    - Добавлен `app.manifest` (`requireAdministrator`) для немедленного запроса UAC при запуске UI, обновлен текст `Architecture Guarantees`.
  - `tools/installer/Install-AppRoute.ps1`, `Uninstall-AppRoute.ps1`, `src/AppRoute.Installer/Package.wxs`: автозапуск UI переведен на задачу Планировщика заданий `AppRouteUI` (`/RL HIGHEST`) для совместимости с UAC.
  - `tests/AppRoute.Tests/Program.cs`: добавлены тесты `ProxyDiscoveryProbeAndCacheAsync` и `DraftProxyTestIpcRoundTripAsync`; обновлен `WintunNatIpv6TcpAsync` под актуальное поведение `PacketAction.HoldSyn` для `Direct`/`SystemDefault`.
- Проверка в `AppRoute-Lab`:
  - `dotnet build AppRoute.slnx -c Debug`: `0 Warning(s), 0 Error(s)` (все 12 проектов).
  - `AppRoute.Tests`: `41/41 passed`.
  - Проверен реальный запуск Release `AppRoute.UI.exe --smoke-test` в `AppRoute-Lab` (`SMOKE_EXIT=0`, `UI_SMOKE_PASS`; исправлена `OneWay`-привязка `ProgressBar.Value` к `DiscoveryProgressPercent` и добавлен `DispatcherUnhandledException` диалог).
  - Собран Release ZIP `releases/AppRoute-0.9.4-win-x64.zip` (`113` файлов, `backend=Wintun`).
  - Собран Release MSI `releases/AppRoute-0.9.4-win-x64.msi` (`16 389 461` байт, `0 Warning(s), 0 Error(s)`, SHA-256 `B3C8254AC4DCF69851CD1010CBCD6665CD12A4817CC56183243C5A21CA6C2AF4`).
- Точка возобновления: релиз `0.9.4` готов к установке на рабочую Windows через `releases/AppRoute-0.9.4-win-x64.msi` (обновление поверх `0.9.3` с сохранением данных службы).

## 17.12.2026, 23:36 МСК, AppRoute 0.9.5: Dark Hacker UI, English, UDP defaults, Activity history

- Статус: завершено.
- Цель: включить SOCKS5 UDP ASSOCIATE и UDP на правилах по умолчанию, оживить вкладку Activity (активные и недавние TCP/UDP потоки), полностью переработать UI AppRoute в тёмном хакерском стиле (единый стиль со StrangeVPN и Test Bench) на английском языке и добавить собственную иконку.
- Исходное состояние: AppRoute 0.9.4 установлен на ноутбуке, автопоиск прокси создавал SOCKS5 с `EnableUdpAssociate=false`, вкладка Activity показывала только мгновенно открытые TCP-соединения и не включала UDP-сессии и историю недавних потоков.
- Итог:
  - В `AppRoute.Contracts\IpcModels.cs` расширен `ActiveConnectionDto` (обратно совместимые поля `Protocol`, `Status`, `ProcessName`, `EndedUtc`).
  - В `AppRoute.Wintun\WintunTunnelEngine.cs` добавлен учёт активных UDP-сессий (`proxyUdpSessions`) и кольцевой буфер последних 150 завершённых TCP/UDP потоков (`recentConnections`), чтобы в Activity отображались и короткие запросы, и живые соединения с именем процесса, протоколом и байтами.
  - В `AppRoute.UI` включены по умолчанию `EnableUdpAssociate=true` для новых и найденных SOCKS5-прокси и `AllowUdp=true` / `IncludeChildren=true` для новых правил приложений.
  - Сгенерирована многоразмерная иконка `src\AppRoute.UI\app.ico` (вшита в EXE, окна и системный трей), добавлен тёмный DWM title bar (`DarkTitleBarHelper.cs`), создана тёмная WPF-тема в `App.xaml` (#0B0F17 / #121826 / #00E59B / #38BDF8), полностью переработаны и переведены на английский `MainWindow.xaml`, `ProcessPickerWindow.xaml` и `MainViewModel.cs`.
- Проверка в `AppRoute-Lab`:
  - `dotnet build AppRoute.slnx -c Debug`: `0` предупреждений, `0` ошибок.
  - `AppRoute.Tests.exe`: `41/41 passed`.
  - Release `AppRoute.UI.exe --smoke-test`: `SMOKE_EXIT=0` (`UI_SMOKE_PASS`).
  - Собраны и скопированы артефакты `releases\AppRoute-0.9.5-win-x64.zip` (`SHA-256: 72C592EC3C64720CB21CEB7DDE015D451F364F9812201BDF2575A18FDAAC08DC`) и `releases\AppRoute-0.9.5-win-x64.msi` (`SHA-256: 88CFDD06873E531A66285122938311E1C73308C2ACD78F7928BE12584D47B3C5`).
- Точка возобновления: AppRoute 0.9.5 установлен на ноутбуке в `<install-dir>`, служба `AppRouteLabService` запущена.

## 18.12.2026, 00:08 МСК, AppRoute 0.9.6 + StrangeVPN 0.2.6: железная интеграция компаньонов

- Статус: завершено.
- Цель: реализовать прямую интеграцию AppRoute со StrangeVPN без сканирования портов: автоматическое обнаружение активных маршрутов SVPN с короткими именами (`PG-FR1`, `INDIA-RN2`, `PG-RN1`, `PG-RN2`), автодобавление без возможности удаления, затемнение при выключении SVPN и автоматическую реактивацию или замену при повторном включении.
- Итог:
  - В StrangeVPN 0.2.6 добавлен `CompanionStateWriter.cs` (хуки в `ConnectionManager.cs`), который атомарно публикует активные SOCKS5-слушатели (как одиночный порт, так и мульти-порты `RoutePorts`) в `%LOCALAPPDATA%\StrangeVPN\companion.json` с короткими именами `ALIAS-EXIT` (например `PG-FR1`), `UiPid`/`EnginePid`, флагом `Connected` и `UdpAssociate=true`.
  - В `AppRoute.Contracts\Models.cs` добавлены обратно совместимые поля `ManagedBy` и `ManagedKey` в `ProxyDefinition`.
  - В `AppRoute.Proxy\CompanionRegistry.cs` реализованы чтение `companion.json` с проверкой живости PID, детерминированный стабильный `Guid` по `ManagedKey` и чистая сверка `Reconcile`:
    - При офлайне SVPN компаньон-прокси сохраняются в списке (в UI затемняются с бейджем `SVPN · OFF`, удалить нельзя).
    - При онлайне SVPN совпадающие маршруты активируются на месте с сохранением `ProxyId` (привязки правил приложений не ломаются) и обновлением порта, новые маршруты автодобавляются, устаревшие заменяются с автоматической перепривязкой правил к основному маршруту SVPN.
    - Ручные пользовательские прокси не затрагиваются; автопоиск портов игнорирует уже управляемые SVPN порты.
  - В `AppRoute.UI` добавлены мгновенный `FileSystemWatcher` на `companion.json` (+ 2-секундный опрос), статусы `SVPN: ONLINE / OFFLINE` на `Dashboard` и `Proxies`, колонка `SOURCE` (`SVPN · ON` / `SVPN · OFF` / `MANUAL`), затемнение офлайн-строк, блокировка удаления/редактирования управляемых прокси (с сохранением кнопки `Test Proxy`) и цветные индикаторы в выпадающем списке прокси на вкладке `Applications`.
- Проверка:
  - `VPN\StrangeVPN`: `StrangeVpn.Core.Tests` (`57/57`) и `StrangeVpn.WindowsClient.Tests` прошли; собраны `strange-vpn-client-win-0.2.6.zip` и `StrangeVPN-0.2.6-win-x64.msi` (`0` предупреждений, `0` ошибок).
  - `Projects\AppRoute` в `AppRoute-Lab`: Debug build `0` предупреждений / `0` ошибок; `AppRoute.Tests.exe` `42/42 passed` (включая новый тест `CompanionRegistryReconcileLifecycleAsync`); Release UI smoke-test с живым `companion.json` подтвердил `SMOKE_EXIT=0` и `ProxyCount=2` (`COMPANION_UI_SMOKE_PASS`); собраны `AppRoute-0.9.6-win-x64.zip` (`SHA-256: FC04479E1333C0C63A9486CA3BCD3905379B2718E1C9655DCC1F0CAF7B79E566`) и `AppRoute-0.9.6-win-x64.msi` (`SHA-256: DF8205426D583C37A34B705A85CE1974173337691A8D02699713B626209A357E`).
- Точка возобновления: оба MSI-установщика готовы в папках релизов; на ноутбуке запущен StrangeVPN 0.2.6 (без UAC), установка `AppRoute-0.9.6-win-x64.msi` ждёт подтверждения UAC пользователем.

## 18.12.2026, 10:15 МСК, крупное обновление UI/UX и интеграция Test Bench (v0.9.7)

- Статус: завершено и проверено в `AppRoute-Lab`, собран релиз `0.9.7` (ZIP + MSI).
- Цель: реализовать 8 пожеланий по UI/UX и архитектуре AppRoute:
  1. Интеграция отдельного приложения `AppRouteTestApp.exe` (Test Bench) в качестве закрепленного нулевого неудаляемого правила в `Applications` с 6 live-индикаторами проверок, компактным бейджем внешнего IP, кнопкой запуска проверок с иконкой тестилки и кнопкой открытия окна тестилки.
  2. Замена скрытого текстового поля `DOMAINS (SNI)` на компактный счетчик доменов и кнопку редактирования (модальное окно списка доменов с валидацией).
  3. Замена поля `FALLBACK IDS` на понятный выбор резервных прокси из списка (`FALLBACK`) с порядком переключения (модальное окно без ручного ввода GUID).
  4. Кастомный плавный попап-подсказка `RichHint` в темном стиле приложения с задержкой наведения 3 секунды для всех важных контролов.
  5. Понятный UX сохранения на вкладке `Proxies`: перенос `Save & Apply` / `Add & Apply` и индикатора несохраненных изменений в правую панель редактора.
  6. Подробные и спокойные описания под каждым контролом на вкладке `DNS` (+ явный выбор прокси для DoH).
  7. Проверка и оптимизация производительности `Activity`: лимит буфера истории (1000 закрытых соединений в сервисе и 1500 строк в UI), дифференциальное обновление строк без `Clear()`, опрос `GetConnections` только на активной вкладке `Activity` и виртуализация `DataGrid`.
  8. Устранение сброса пользовательских изменений до нажатия `Apply`/`Save` (защита `UseGlobalSecureDns`, `GlobalBootGuard` и редактируемых полей от перезаписи 2-секундным таймером, защита драфта нового прокси в `LoadPolicyIntoEditors`, принудительный коммит активного ввода перед сохранением).
- Изменения:
  - `test application\Program.cs`: добавлен headless-режим `--run-suite-json`, запускающий все 6 проверок (`http`, `sysdns`, `udpdns`, `quic`, `tcp`, `child`) внутри отдельного процесса `AppRouteTestApp.exe` и потоково отдающий результаты в формате NDJSON (включая внешний IP).
  - `src\AppRoute.UI\Controls\RichHint.cs`: реализован кастомный анимированный темный popup-хинт с задержкой наведения 3000 мс.
  - `src\AppRoute.UI\TestBenchLocator.cs`: поиск отдельного `AppRouteTestApp.exe` в установленном пакете (`TestBench\`) и рабочей папке проекта.
  - `src\AppRoute.UI\DomainsEditorWindow.xaml(.cs)` и `src\AppRoute.UI\FallbackProxiesWindow.xaml(.cs)`: темные модальные редакторы для белого списка доменов (SNI) и упорядоченного списка резервных прокси.
  - `src\AppRoute.UI\ViewModels\MainViewModel.cs`, `MainWindow.xaml(.cs)`, `App.xaml.cs`: закрепленная нулевая строка Test Bench с 6 индикаторами, бейджем IP, кнопками запуска/открытия; переработанный UX сохранения на вкладке `Proxies` с живым статусом `Saved & active` / `Unsaved changes` и кнопкой `Revert`; расширенные описания и выбор DoH-прокси на вкладке `DNS`; дифференциальное обновление, виртуализация и tab-aware опрос `Activity`; исправление сброса чекбоксов и редактируемых полей 2-секундным таймером и коммит активного ввода перед сохранением.
  - `src\AppRoute.Wintun\WintunTunnelEngine.cs`: увеличен лимит кольцевого буфера закрытых соединений `MaxRecentConnections` до `1000`.
  - `tools\build-release-bundle.ps1`, `tools\installer\Install-AppRoute.ps1`, `src\AppRoute.Installer\Package.wxs`: `AppRouteTestApp.exe` упакован в каталог `TestBench\` внутри релизного бандла и MSI-установщика.
- Проверка в `AppRoute-Lab`:
  - `AppRoute.slnx` (Debug): `0` предупреждений, `0` ошибок.
  - `AppRouteTestApp.csproj` (Release): `0` предупреждений, `0` ошибок.
  - `AppRoute.Tests.exe`: `42/42 passed`.
  - `TestBench\AppRouteTestApp.exe --run-suite-json`: `EXIT=0`, все 6 проверок (`6/6`) прошли с корректным NDJSON-выводом и определением внешнего IP.
  - Release `UI\AppRoute.UI.exe --smoke-test`: `EXIT=0`, `UI_SMOKE_OK`.
  - Собраны и перенесены в `releases\`:
    - `AppRoute-0.9.7-win-x64.zip` (`18.47 MB`, `SHA-256: 8B4A2F1842A5937E3A6F3062B4CDE0D42A4255D53F1EFA52CF66B68E37257128`)
    - `AppRoute-0.9.7-win-x64.msi` (`15.82 MB`, `SHA-256: FB208D4E3F293BAF78B2FF1D6F9B432EED73677D576ED0FB95C4A789139A39B2`)
- Проблемы: копирование `TestBench\*` поверх `test application\run\` на хосте пропущено, так как `AppRouteTestApp.dll` был открыт в запущенной копии тестилки на хосте; в MSI/ZIP-релизе `0.9.7` лежит обновленная сборка `TestBench\AppRouteTestApp.exe`.
- Точка возобновления: установщик `releases\AppRoute-0.9.7-win-x64.msi` готов к установке на рабочую Windows.

## 18.12.2026, 10:56 МСК, доработки v0.9.7: активация кнопок сохранения, сохранение настроек при переустановке, HTTP/2 DoH для Quad9

- Статус: завершено и проверено в `AppRoute-Lab`, пересобран релиз `0.9.7` (ZIP + MSI).
- Изменения:
  1. Активация `Apply Policy` (в `Applications`) и `Save & Apply` (в `Proxies`) только при наличии несохраненных изменений ([src/AppRoute.UI/ViewModels/MainViewModel.cs](src/AppRoute.UI/ViewModels/MainViewModel.cs), [src/AppRoute.UI/MainWindow.xaml](src/AppRoute.UI/MainWindow.xaml)), включая отслеживание правок закрепленного нулевого правила Test Bench.
  2. Сохранение настроек при переустановке и обновлении:
     - [src/AppRoute.Service/Program.cs](src/AppRoute.Service/Program.cs): постоянное хранилище базы перенесено в `C:\ProgramData\AppRoute\data\approute.db` (со строгим ACL `SYSTEM + Administrators` и сохранением изоляции `C:\AppRoute\...` для лабораторных скриптов) с автоматической однократной миграцией существующей `approute.db` из папки установки (`Service\data`) и прошлых путей установки.
     - [src/AppRoute.Installer/Package.wxs](src/AppRoute.Installer/Package.wxs): путь `INSTALLFOLDER` сохраняется в `HKLM\Software\AppRoute\InstallFolder` и восстанавливается при последующих обновлениях и переустановках.
  3. Исправление шифрования DNS (DoH):
     - Причина сбоя: дефолтный сервер Quad9 (`dns.quad9.net` / `9.9.9.9`) отклоняет HTTP/1.1 с кодом `505 HTTP Version Not Supported` (требует HTTP/2 по RFC 8484).
     - [src/AppRoute.Dns/DohClient.cs](src/AppRoute.Dns/DohClient.cs): переведен на `SocketsHttpHandler` + `ConnectCallback` поверх `ProxyConnector` с поддержкой `HTTP/2` (`ALPN h2`), автоматическим fallback на `HTTP/1.1` и переиспользованием соединения; [src/AppRoute.Dns/LocalDnsServer.cs](src/AppRoute.Dns/LocalDnsServer.cs) теперь логирует точный тип и текст ошибки DoH и закрывает пул `DohClient` при остановке.
  4. Исправлена ширина заголовка колонки `CHILDREN` (`Width="82"`) в `MainWindow.xaml`.
- Проверка в `AppRoute-Lab`:
  - `AppRoute.slnx` (Debug): `0` предупреждений, `0` ошибок; `AppRoute.Tests.exe`: `42/42 passed`.
  - Живой тест DoH по HTTP/2 через SOCKS5: `dns.quad9.net` (`9.9.9.9`) и `cloudflare-dns.com` (`1.1.1.1`) оба `LIVE_DOH_PASS` (`rcode=0`).
  - Release UI smoke-test: `UI_SMOKE_OK`.
  - Обновленные артефакты `0.9.7` в `releases\`:
    - `AppRoute-0.9.7-win-x64.zip` (`SHA-256: A2B386A7518A062556B44A5ADFA29AFE37659BDEB2F6F09641359AC750F82008`)
    - `AppRoute-0.9.7-win-x64.msi` (`SHA-256: 5FA2553F7A04C34967BB3EF9F6988796E2F310B4983029E0CB0401E44DEA8340`)
- Точка возобновления: обновленный [releases/AppRoute-0.9.7-win-x64.msi](releases/AppRoute-0.9.7-win-x64.msi) готов к переустановке с сохранением текущих правил и прокси.

## 18.12.2026, 11:00 МСК, ускорение MSI-установщика и in-place обновление (v0.9.7)

- Статус: завершено и проверено в `AppRoute-Lab`.
- Изменения:
  - [tools/build-release-bundle.ps1](tools/build-release-bundle.ps1): публикация переведена на `-r win-x64 --self-contained false` без `.pdb` (убраны ~32 МБ лишних нативных библиотек для Linux/macOS/ARM/x86/WASM) и добавлена автоматическая простановка `FileVersion` (`0.9.7.<rev>`) на сборки AppRoute для инкрементального сравнения файлов установщиком.
  - [src/AppRoute.Installer/Package.wxs](src/AppRoute.Installer/Package.wxs): `MajorUpgrade` переведен на `Schedule="afterInstallExecute"` (обновление на месте только изменившихся файлов), добавлено `MSIFASTINSTALL=7` (пропуск создания System Restore Point и ускорение UI-прогресса), `CompressionLevel="mszip"` для мгновенной распаковки.
- Проверка в `AppRoute-Lab`:
  - Число файлов в бандле сократилось со `118`/`145` до `75`; размер `AppRoute-0.9.7-win-x64.zip` уменьшился с `18.47 MB` до `3.05 MB`, размер `AppRoute-0.9.7-win-x64.msi` уменьшился с `15.82 MB` до `4.09 MB`.
  - Release UI smoke-test: `UI_SMOKE_OK`.
  - Живой бенчмарк MSI в `AppRoute-Lab`: чистая установка `4.05s` (`exit=0`, `AppRouteLabService=Running`, `ProgramData\AppRoute\data\approute.db` создана); повторный in-place апгрейд поверх `1.11s` (`exit=0`, `AppRouteLabService=Running`, `FileVersion=0.9.7.48621`, настройки сохранены); удаление `exit=0`, `dbSurvivedUninstall=True`.
  - Обновленные артефакты в `releases\`:
    - `AppRoute-0.9.7-win-x64.msi` (`4.09 MB`, `SHA-256: 5DDF53AB6B5EBC0B99BBD1DB13662AD157C6FF164221AD249EDEE8C019989B42`)
    - `AppRoute-0.9.7-win-x64.zip` (`3.05 MB`, `SHA-256: 1A3C9C9791BD4F1F91DD1359FEBB8D699CEEAE5B20EEEB616C7F74A5A064C8DB`)

## 18.12.2026, 11:31 МСК, релиз v0.9.8: исправление обновления с non-RID на win-x64 и ускорение без подвисаний RestartManager

- Статус: завершено и проверено в `AppRoute-Lab`, собран релиз `0.9.8` (ZIP + MSI).
- Причина инцидента в `0.9.7`: при переходе с ранних non-RID сборок (`FileVersion=1.0.0.0`, `runtimes\win\lib\net10.0\System.Diagnostics.EventLog.dll`) на `-r win-x64` с `FileVersion=0.9.7.x` и `Schedule="afterInstallExecute"` Windows Installer считал `0.9.7.x < 1.0.0.0`, пропускал перезапись файлов и оставлял platform-neutral заглушку `System.Diagnostics.EventLog.dll`, из-за чего `AppRoute.Service.exe` падал при старте с `PlatformNotSupportedException`.
- Изменения:
  - [tools/build-release-bundle.ps1](tools/build-release-bundle.ps1): `FileVersion` переведен на строго растущий формат `1.0.<major*1000+minor*10+patch>.<rev>` (для `0.9.8` это `1.0.98.<rev>`, строго выше `1.0.0.0`).
  - [src/AppRoute.Installer/Package.wxs](src/AppRoute.Installer/Package.wxs): `MajorUpgrade Schedule="afterInstallInitialize"` для чистого обновления при смене структуры файлов, `MSIFASTINSTALL=7`, `MSIRESTARTMANAGERCONTROL=Disable` (убрана 30-секундная задержка RestartManager), `CompressionLevel="mszip"`.
  - [src/AppRoute.UI/MainWindow.xaml](src/AppRoute.UI/MainWindow.xaml): версия в футере обновлена до `AppRoute v0.9.8`.
- Проверка в `AppRoute-Lab`:
  - Реальный апгрейд `0.9.6 (non-RID) -> 0.9.8 (win-x64)`: `exit=0`, `AppRouteLabService=Running`, `AppRoute.Cli.exe service-status` вернул `State=Ready Backend=Wintun RelayHealthy=1`, `svcVer=1.0.98.48651`, база `approute.db` (`45056` байт) автоматически мигрирована в `C:\ProgramData\AppRoute\data\approute.db`.
  - Повторная переустановка `0.9.8 -> 0.9.8`: `exit=0`, `elapsed=1.04s`, `AppRouteLabService=Running`.
  - Готовые артефакты `0.9.8` в `releases\`:
    - `AppRoute-0.9.8-win-x64.msi` (`4.09 MB`, `SHA-256: 2DE72019ECA51F20C29DE0AAC5CDA1E6B7D4779FBF7FFB4A200C13768BD202E1`)
    - `AppRoute-0.9.8-win-x64.zip` (`3.05 MB`, `SHA-256: 17A1D53F5F69022415B22DAE524604E451E65FF3B95EB20E9DBEA642D260D4E5`)

## 18.12.2026, 12:10 МСК, подготовка репозитория к open-source публикации на GitHub

- Статус: завершено и проверено в `AppRoute-Lab`.
- Изменения:
  - Проведен полный аудит репозитория на секреты, токены, приватные ключи, SID, имена хостов/пользователей и локальные пути. В исходном коде секретов не обнаружено.
  - [src/AppRoute.Cli/ProtectedLauncher.cs](src/AppRoute.Cli/ProtectedLauncher.cs): убран жестко зашитый путь `LabStatePath` (заменен на `APPROUTE_LAB_STATE_PATH` / относительный путь рядом с бинарником).
  - [tools/prepare-lab-answer.ps1](tools/prepare-lab-answer.ps1), [tools/capture-lab-screen.ps1](tools/capture-lab-screen.ps1), [tools/complete-lab-iso.ps1](tools/complete-lab-iso.ps1), [tools/resume-ewdk.ps1](tools/resume-ewdk.ps1): вычищены зашитые локальные пути и заменены на параметры/относительные пути.
  - [docs/lab.md](docs/lab.md), [docs/driver-abi.md](docs/driver-abi.md), [docs/platform-matrix.md](docs/platform-matrix.md), [INFO.md](INFO.md), [PLAN.md](PLAN.md), [CHANGELOG.md](CHANGELOG.md): удалены личные пути дисков, имя хоста и имя учетной записи.
  - Усилен [.gitignore](.gitignore) (исключены `releases/`, `test application/run/`, `docs/lab-credentials.txt`, `*.msi`, `*.zip`, `*.db*`, `*.pfx`, `*.cer`, `*.key`, `**/bin/`, `**/obj/`, `**/x64/`).
  - Добавлены стандартные open-source файлы: [README.md](README.md), [LICENSE](LICENSE) (MIT), [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) (лицензия Wintun и NuGet-зависимостей), [SECURITY.md](SECURITY.md), [CONTRIBUTING.md](CONTRIBUTING.md), [.gitattributes](.gitattributes).
- Проверка:
  - Финальный скан на личные пути, хосты, юзернеймы, токены и ключи: `0` реальных совпадений.
  - Сборка `AppRoute.slnx` в `AppRoute-Lab`: `0` предупреждений, `0` ошибок; `AppRoute.Tests.exe`: `42/42 passed`.

## 18.12.2026, 13:55 МСК, исправление 100% загрузки CPU и утечки памяти в Wintun-движке (ветка develop)

- Статус: завершено и проверено в `AppRoute-Lab`.
- Цель: устранить причины ~100% загрузки CPU и роста памяти в `AppRoute.Service` (`WintunSlowPacketLoop`, `evalMaxMs=139-247 ms`, `evals=15k-33k / 10s`, шторм `WintunRelayIoError`).
- Выявленные причины:
  1. [src/AppRoute.Wintun/IpHelperNative.cs](src/AppRoute.Wintun/IpHelperNative.cs): в `QueryExtendedTable` на каждом успешном вызове выполнялось `new byte[size + 4096]` и `sizeHint = (uint)buffer.Length`, из-за чего размер буфера монотонно рос на `+4 КБ` на каждом новом TCP SYN / UDP miss вплоть до десятков и сотен мегабайт в LOH с тяжелыми паузами GC (`evalMaxMs=139-247 ms`, WorkingSet `>300 MB`).
  2. [src/AppRoute.Wintun/WintunTunnelEngine.cs](src/AppRoute.Wintun/WintunTunnelEngine.cs) + [src/AppRoute.Wintun/IpHelperNative.cs](src/AppRoute.Wintun/IpHelperNative.cs): при отсутствии физического маршрута (например, IPv6 на IPv4-сети или кратковременный обрыв Wi-Fi) `BindSocketToPhysicalInterface` молча возвращался без `IP_UNICAST_IF`, сокет `AppRoute.Service` уходил обратно в `AppRoute-TUN`, а `EvaluatePacketPolicyCore` возвращал для собственного PID `RouteAction.Direct` вместо `Block` - это запускало бесконечную самоусиливающуюся петлю TCP SYN (`StartDirectPreconnect -> AppRoute-TUN -> SelfProcess -> Direct -> StartDirectPreconnect`).
  3. [src/AppRoute.Wintun/WintunTunnelEngine.cs](src/AppRoute.Wintun/WintunTunnelEngine.cs) + [src/AppRoute.Core/PolicyCompiler.cs](src/AppRoute.Core/PolicyCompiler.cs): `udpOwnerCache` целиком очищался (`Clear()`) при 4096 записях (при >4000 UDP-сокетов в системе кэш постоянно сбрасывался), а на каждом UDP-пакете вызывались `new IPAddress` и `Path.GetFullPath` для процесса и всех предков.
  4. [src/AppRoute.Wintun/WintunTunnelEngine.cs](src/AppRoute.Wintun/WintunTunnelEngine.cs): `WintunRelayIoError` / `WintunRelaySocketError` писались в Windows Event Log без ограничения частоты, включая обычные разрывы TCP (`ConnectionReset` / `ConnectionAborted`).
- Изменения:
  - [src/AppRoute.Wintun/IpHelperNative.cs](src/AppRoute.Wintun/IpHelperNative.cs): таблицы TCP/UDP переведены на переиспользуемый буфер под `snapshot.Gate` без аллокаций на обычных обновлениях, с ростом только при `ERROR_INSUFFICIENT_BUFFER` и автоматическим сжатием при снижении объема; таблица маршрутов `GetIpForwardTable2` кэшируется целиком на 2 секунды со сбросом при смене сети (`InvalidateRouteCache`) и zero-allocation сканированием; добавлен `TryBindSocketToPhysicalInterface`, а `BindSocketToPhysicalInterface` теперь бросает `SocketException(NetworkUnreachable)` вместо молчаливого возврата.
  - [src/AppRoute.Wintun/WintunTunnelEngine.cs](src/AppRoute.Wintun/WintunTunnelEngine.cs) и [src/AppRoute.Wintun/PacketNatEngine.cs](src/AppRoute.Wintun/PacketNatEngine.cs): трафик собственного PID службы в `EvaluatePacketPolicyCore` теперь всегда блокируется (`SelfProcessLoopGuard` -> мгновенный RST без создания NAT-потока); `ForwardUdpDirect` кэширует `LastBoundIfIndex` и отбрасывает немаршрутизируемые пакеты без петли; `udpOwnerCache` расширен до 16384 с периодической очисткой просроченных записей, коротким TTL (250 мс) для отрицательных записей и кэшированием `HasRuleMatch` по поколению политики (O(1) fast-path без `Policy.Evaluate` и `new IPAddress`); `RelayWorkerAsync` игнорирует штатные TCP reset/abort и ограничивает запись `WintunRelayIoError` / `WintunRelaySocketError` (не чаще раза в 10 секунд со счетчиком).
  - [src/AppRoute.Core/PolicyCompiler.cs](src/AppRoute.Core/PolicyCompiler.cs) и [src/AppRoute.Wintun/ProcessTreeResolver.cs](src/AppRoute.Wintun/ProcessTreeResolver.cs): добавлен `HashSet<string>` путей правил (`HasAnyRuleForProcess`), быстрая проверка уже канонических Windows EXE-путей без лишнего `Path.GetFullPath` и однократная нормализация пути при кэшировании процесса.
  - [tests/AppRoute.Tests/Program.cs](tests/AppRoute.Tests/Program.cs) и [src/AppRoute.Wintun/AppRoute.Wintun.csproj](src/AppRoute.Wintun/AppRoute.Wintun.csproj): добавлены 3 регрессионных unit-теста (`WintunTableBufferSizingAndRouteMatchAsync`, `WintunSelfProcessLoopGuardAsync`, `CompiledPolicyFastPathAndNormalizationAsync`).
- Проверка в `AppRoute-Lab`:
  - `dotnet build AppRoute.slnx`: `0` предупреждений, `0` ошибок.
  - `AppRoute.Tests.exe`: `45/45 passed`.
  - Живой стресс-тест `AppRoute.Service` (100 одновременных IPv6 TCP-подключений без `::/0` маршрута + 2000 UDP-пакетов с 200 сокетов + 50 IPv4 TCP-подключений): `v6FastReset=100/100` за `2109 ms`, `cpuDeltaMs=500`, `wsStartMB=51.8`, `wsEndMB=84.4`, `slowLoopEvents=0`, `relayIoEvents=0`.
  - Прямое A/B воспроизведение бага в `AppRoute-Lab` (5 IPv6 TCP-подключений без физического `::/0`, окно 11.6 с после поднятия `0.0.0.0/1` и `::/1`):
    - `BEFORE_v0.9.8`: `cpuDeltaMs=15328.1` (>130% CPU), `svcTcpSockets=12551`, память `52.4 -> 110.1 MB`, `v6FastReset=0/5`, `slowEvents=2` (`WintunSlowPacketLoop packets=27294 busyMs=9525 evals=8218 evalAvgUs=1149 evalMaxMs=60` - точное совпадение с диагностикой пользователя).
    - `AFTER_develop`: `cpuDeltaMs=93.8` (<1% CPU, снижение в 163x), `svcTcpSockets=5`, память `50.7 -> 51.4 MB`, `v6FastReset=5/5`, `slowEvents=0`.
- Точка возобновления: правки готовы в ветке `develop`; при необходимости можно закоммитить и собрать тестовый MSI `0.9.9` для проверки на хосте.

## 18.12.2026, 14:42 МСК, каталог доменных пресетов в репозитории, автообновление и UX-редактор доменов (ветка develop)

- Статус: завершено и проверено в `AppRoute-Lab`.
- Цель: добавить в репозиторий единый каталог доменных пресетов (`presets/domain-presets.json`), встроить его в сборку AppRoute с возможностью обновления по кнопке прямо из GitHub, переработать окно `DomainsEditorWindow` с боковой панелью категорий/чекбоксов/поиска, а также исправить критичный баг отложенной SNI-инспекции и лимит доменов на правило для полноценной работы пресетов в Chrome и других приложениях.
- Изменения:
  - [presets/domain-presets.json](presets/domain-presets.json): создан единый репозиторийный каталог (версия `2026.12.18`, 4 категории, 55 отдельных сервисов с RU/EN поисковыми тегами):
    - `Calls & Messengers` (9): Google Meet, Telegram, WhatsApp, Discord, Signal, Viber, Zoom, Microsoft Teams / Skype, Slack.
    - `AI & Neural Networks` (17): ChatGPT / OpenAI / Codex, Claude (Anthropic), Gemini & Google AI Studio, GitHub Copilot, Cursor AI, Windsurf / Codeium, Perplexity, Grok (xAI), Midjourney, DeepSeek, Mistral AI, Hugging Face, Suno AI, ElevenLabs, Runway ML, Poe, Character.AI.
    - `Media & Entertainment` (17): YouTube, Instagram, X / Twitter, Facebook, Netflix, Spotify, SoundCloud, Twitch, Patreon, LinkedIn, Medium, Canva, RuTracker, HDRezka, LostFilm, Chess.com, Roblox.
    - `Blocked News & Media` (12): Meduza, BBC News, Deutsche Welle, Radio Svoboda / Current Time, TV Rain (Dozhd), Novaya Gazeta Europe, The Insider, Mediazona, Important Stories, Holod & Verstka, Euronews, The Moscow Times.
  - [src/AppRoute.Core/DomainPresetCatalog.cs](src/AppRoute.Core/DomainPresetCatalog.cs) и [src/AppRoute.Core/AppRoute.Core.csproj](src/AppRoute.Core/AppRoute.Core.csproj): каталог встраивается как `EmbeddedResource` (работает офлайн сразу после установки) и обновляется по кнопке с GitHub (`raw.githubusercontent.com/verych/AppRoute/main|develop/presets/domain-presets.json`) с валидацией схемы/доменов и атомарным сохранением в `%LOCALAPPDATA%\AppRoute\domain-presets.json`; добавлена логика переключения пресетов/категорий с защитой общих доменов и три-состоянием (`None` / `Partial` / `Full`).
  - [src/AppRoute.Core/PolicyCompiler.cs](src/AppRoute.Core/PolicyCompiler.cs): лимит доменов на правило вынесен в `MaxDomainsPerRule = 2048` (чтобы можно было включать десятки пресетов в одном правиле браузера).
  - [src/AppRoute.Wintun/WintunTunnelEngine.cs](src/AppRoute.Wintun/WintunTunnelEngine.cs): исправлен баг SNI-инспекции - теперь при наличии доменных правил у процесса любые не-Proxy TCP-потоки переводятся в `DeferredForDomainInspection` (без преждевременного прямого `StartDirectPreconnect` до чтения TLS SNI), а QUIC (UDP 443) отклоняется для мгновенного переключения браузера на TCP TLS 443 с точным SNI-матчингом (WebRTC-звонки на других UDP-портах не затрагиваются).
  - [src/AppRoute.UI/DomainsEditorWindow.xaml](src/AppRoute.UI/DomainsEditorWindow.xaml) и [src/AppRoute.UI/DomainsEditorWindow.xaml.cs](src/AppRoute.UI/DomainsEditorWindow.xaml.cs): переработан редактор доменов в двухпанельный интерфейс с ресайз-разделителем: слева панель `// SERVICE PRESETS` (кнопка `Update` из GitHub со статусом и версией, мгновенный поиск по названию/доменам/RU+EN тегам, чипсы-фильтры по категориям и `Selected (N)`, сворачиваемые категории со счетчиком `выбрано / всего` и кнопкой `All/None`, двухколоночные карточки-чекбоксы с тултипом списка доменов), справа `// ACTIVE DOMAINS` с ручным добавлением, фильтром и виртуализированным списком.
  - [tests/AppRoute.Tests/Program.cs](tests/AppRoute.Tests/Program.cs): добавлены 2 новых unit-теста (`DomainPresetCatalogBundledAndToggleAsync`, `DomainPresetRemoteUpdateAndCacheAsync`).
- Проверка в `AppRoute-Lab`:
  - `dotnet build AppRoute.slnx`: `0` предупреждений, `0` ошибок.
  - `AppRoute.Tests.exe`: `47/47 passed`.
  - WPF smoke-тест `DomainsEditorWindow`: `UI_DOMAINS_SMOKE_OK categoriesAll=4 categoriesTele=1 initialDomains=2`.
  - Сборка и живая проверка релиза `0.9.9`: установка MSI `exit=0`, `elapsed=4.07s`, `AppRouteLabService=Running`, `fileVer=1.0.99.48849`, `AppRoute.Cli.exe service-status` вернул `State=Ready Backend=Wintun RelayHealthy=1`; чистое удаление `exit=0`.
  - Артефакты `0.9.9` в `releases\`:
    - `AppRoute-0.9.9-win-x64.msi` (`4.11 MB`, `SHA-256: 5DBB6886E34A4F9E59E38FFB121C03E2A090655F281F8D4592345C9E5D07DAA9`)
    - `AppRoute-0.9.9-win-x64.zip` (`3.10 MB`, `SHA-256: EFDC53AA5CB8B192BAD065181FD342F467011B84B4FF3CEE5C75FAADFCC703B0`)
- Точка возобновления: изменения запушены в `develop` и влиты в `main`.

## 18.12.2026, 15:10 МСК, глобальный режим All Applications (TUN / Direct / Block) с переопределением правилами ниже (ветка develop)

- Статус: завершено и проверено в `AppRoute-Lab`.
- Цель: добавить сверху вкладки `Applications` (над строкой `0 AppRoute Test Bench`) заметный блок `All Applications (System-Wide Default / TUN)` с крупными кнопками `Proxy` / `Direct` (по умолчанию) / `Block`, выбором прокси, `UDP` и `Fallback Proxies`. Любое правило приложения ниже в списке переопределяет глобальный режим (например, `All = Proxy`, но `Chrome = Direct`; или `All = Block`, но `Telegram = Proxy`). Обеспечить автоматическое исключение локальных прокси-процессов (`LocalProxyBypass`), чтобы глобальный `Proxy`/`Block` не зацикливал и не блокировал сам StrangeVPN / xray / Nekoray.
- Изменения:
  - [src/AppRoute.Contracts/Models.cs](src/AppRoute.Contracts/Models.cs): добавлен `GlobalRouteDefinition(Action, ProxyId, FallbackProxyIds, AllowUdp)` и опциональное поле `PolicyDefinition.DefaultRoute` (обратно совместимо с существующими базами SQLite и IPC).
  - [src/AppRoute.Core/PolicyCompiler.cs](src/AppRoute.Core/PolicyCompiler.cs) и [src/AppRoute.Core/UiSupport.cs](src/AppRoute.Core/UiSupport.cs): валидация и компиляция `DefaultRoute` с фиксированным `CompiledPolicy.GlobalDefaultRuleId`; все правила конкретных приложений проверяются первыми и всегда переопределяют `DefaultRoute`; если ни одно правило не подошло, применяется `DefaultRoute` (`Direct` / `Proxy` с фолбэками и UDP / `Block`); обновлен `RulePreviewHelper`.
  - [src/AppRoute.Wintun/IpHelperNative.cs](src/AppRoute.Wintun/IpHelperNative.cs) и [src/AppRoute.Wintun/WintunTunnelEngine.cs](src/AppRoute.Wintun/WintunTunnelEngine.cs): добавлен `ResolveListeningTcpPids` и автоматическое исключение процессов локальных loopback-прокси (`LocalProxyBypass -> Direct`, например StrangeVPN / xray / Nekoray) при глобальном `Proxy`/`Block`; поддержана отложенная SNI-инспекция для доменных исключений поверх глобального `Proxy`; при переходе в глобальный `Block` принудительно разрываются активные неисключенные прямые потоки.
  - [src/AppRoute.UI/MainWindow.xaml](src/AppRoute.UI/MainWindow.xaml), [src/AppRoute.UI/MainWindow.xaml.cs](src/AppRoute.UI/MainWindow.xaml.cs) и [src/AppRoute.UI/ViewModels/MainViewModel.cs](src/AppRoute.UI/ViewModels/MainViewModel.cs): добавлена закрепленная панель `All Applications` над строкой `0 AppRoute Test Bench` с крупными 1-click кнопками `Proxy` / `Direct` (по умолчанию) / `Block`, динамической цветовой индикацией (`DIRECT` / `GLOBAL TUN` / `KILL SWITCH`), выбором прокси, флагом `UDP`, редактором `Fallback Proxies`, отслеживанием несохраненных изменений и сохранением при синхронизации StrangeVPN; в верхнюю шапку рядом с `Refresh` и `Exit UI` добавлена кнопка `Stop Service` / `Start Service` (с поддержкой UAC при запуске без прав администратора и автоматическим обновлением статуса); версия UI обновлена до `v0.9.10`.
  - [tests/AppRoute.Tests/Program.cs](tests/AppRoute.Tests/Program.cs): добавлен комплексный unit-тест `GlobalDefaultRoutePrecedenceAndPersistenceAsync` (Global Proxy + Chrome Direct, Global Block + Telegram Proxy, SNI-исключения поверх Global Proxy, SQLite round-trip, определение PID локального listener).
- Проверка в `AppRoute-Lab`:
  - `dotnet build AppRoute.slnx`: `0` предупреждений, `0` ошибок.
  - `AppRoute.Tests.exe`: `48/48 passed`.
  - Живой WPF smoke-тест `MainWindow`: `UI_MAIN_GLOBAL_SMOKE_OK default=Direct blockBadge=KILL SWITCH proxyBadge=GLOBAL TUN`.
  - Живой e2e тест на `AppRoute-TUN`: `All Applications = Block` немедленно отклонил исходящее соединение неуправляемого процесса (`ConnectionRefused`, `LIVE_GLOBAL_KILLSWITCH_PASS`).
  - Живой тест кнопки `Stop Service` / `Start Service` поверх установленного `AppRoute-0.9.10-win-x64.msi`: `Stop Service -> Start Service -> reconnect` пройден (`exit=0`, установка MSI `4.10s`).
  - Артефакты `0.9.10` в `releases\`:
    - `AppRoute-0.9.10-win-x64.msi` (`4.12 MB`, `SHA-256: 4D3D5198052ED11521722F0B849F87BCCEDCAE9F41A3915A6153E4F675B32ACA`)
    - `AppRoute-0.9.10-win-x64.zip` (`3.12 MB`, `SHA-256: 84C84F2E810B554E728B27BABEBB4C6CB8B36E29AE6F884166828282B09C51F2`)
- Точка возобновления: релиз `0.9.10` собран, проверен в `AppRoute-Lab`, запушен в `develop` и `main`.

## 18.12.2026, 15:22 МСК, система тем оформления (Dark / Light / Auto по Windows) и светлая тема (ветка develop, v0.9.11)

- Статус: завершено и проверено в `AppRoute-Lab`.
- Цель: реализовать мгновенное переключение тем (`Auto` / `Dark` / `Light`) без перезапуска UI с сохранением выбора, автоматическим отслеживанием системной темы Windows в режиме `Auto`, переключением цвета нативного заголовка окна Windows 11 (DWM) и отдельной проработанной светлой темой ("Nordic Crystal") для всех окон, карточек, таблиц, диалогов и всплывающих подсказок `RichHint`.
- Изменения:
  - [src/AppRoute.UI/Themes/DarkTheme.xaml](src/AppRoute.UI/Themes/DarkTheme.xaml) и [src/AppRoute.UI/Themes/LightTheme.xaml](src/AppRoute.UI/Themes/LightTheme.xaml): вынесена полная система семантических кистей (55+ токенов поверхностей, границ, текста, акцентов, статусных бейджей, скроллбаров, панелей `Global TUN` / `Kill Switch` и `RichHint`). Для светлой темы собрана контрастная палитра "Nordic Crystal" (воздушный фон `#F1F5F9`, белые карточки `#FFFFFF`, глубокий сланец `#0F172A`, изумрудный `#059669`, океанический синий `#0284C7`, пастельные статусные плашки с высоким контрастом).
  - [src/AppRoute.UI/ThemeManager.cs](src/AppRoute.UI/ThemeManager.cs) и [src/AppRoute.UI/DarkTitleBarHelper.cs](src/AppRoute.UI/DarkTitleBarHelper.cs): динамическая подмена `ResourceDictionary` в `Application.Current.Resources.MergedDictionaries`, чтение системной темы Windows (`HKCU\...\Personalize\AppsUseLightTheme`), живое отслеживание `SystemEvents.UserPreferenceChanged` в режиме `Auto` и мгновенное переключение DWM-заголовка (`DWMWA_USE_IMMERSIVE_DARK_MODE` + `DWMWA_CAPTION_COLOR`) на всех открытых окнах.
  - [src/AppRoute.UI/App.xaml](src/AppRoute.UI/App.xaml), [src/AppRoute.UI/App.xaml.cs](src/AppRoute.UI/App.xaml.cs), [src/AppRoute.UI/Controls/RichHint.cs](src/AppRoute.UI/Controls/RichHint.cs), [src/AppRoute.UI/MainWindow.xaml](src/AppRoute.UI/MainWindow.xaml), [src/AppRoute.UI/DomainsEditorWindow.xaml](src/AppRoute.UI/DomainsEditorWindow.xaml), [src/AppRoute.UI/DomainsEditorWindow.xaml.cs](src/AppRoute.UI/DomainsEditorWindow.xaml.cs), [src/AppRoute.UI/FallbackProxiesWindow.xaml](src/AppRoute.UI/FallbackProxiesWindow.xaml), [src/AppRoute.UI/FallbackProxiesWindow.xaml.cs](src/AppRoute.UI/FallbackProxiesWindow.xaml.cs), [src/AppRoute.UI/ProcessPickerWindow.xaml](src/AppRoute.UI/ProcessPickerWindow.xaml): 100% кистей переведены на `DynamicResource` (`0` зашитых hex-цветов вне `Themes/`).
  - [src/AppRoute.UI/UiPreferencesStore.cs](src/AppRoute.UI/UiPreferencesStore.cs) и [src/AppRoute.UI/ViewModels/MainViewModel.cs](src/AppRoute.UI/ViewModels/MainViewModel.cs): сохранение `ThemeMode` (`Auto` / `Dark` / `Light`) в `ui-preferences.json`, компактный переключатель `Auto | Dark | Light` в футере главного окна и карточка `// APPEARANCE & THEME` на вкладке `Settings`; версия в футере обновлена до `v0.9.11`.
- Проверка в `AppRoute-Lab`:
  - `dotnet build AppRoute.slnx`: `0` предупреждений, `0` ошибок; `AppRoute.Tests.exe`: `48/48 passed`.
  - Живой WPF-тест переключения тем (`Dark #FF0B0F17 -> Light #FFF1F5F9 -> Dark #FF0B0F17 -> Auto`) с одновременно открытыми `MainWindow`, `DomainsEditorWindow` и `FallbackProxiesWindow` и проверкой сохранения в `ui-preferences.json`: `exit=0`.
  - Сборка и проверка `AppRoute-0.9.11-win-x64.msi`: установка `4.08s`, `AppRouteLabService=Running`, чистое удаление `exit=0`.
  - Артефакты `0.9.11` в `releases\`:
    - `AppRoute-0.9.11-win-x64.msi` (`4.12 MB`, `SHA-256: 641F0EB7D865CF9D869861509FDFC070769D493BDBF60123D82855124E200CF9`)
    - `AppRoute-0.9.11-win-x64.zip` (`3.12 MB`, `SHA-256: B38069FD39DA3E854EDFE7999030A7FFC08D42017FBC279DB25176134EBA648F`)
- Точка возобновления: релиз `0.9.11` собран, проверен в `AppRoute-Lab`, запушен в `develop` и `main`.

## 18.12.2026, 15:39 МСК, исправление 5-минутного зависания InstallValidate в MSI (v0.9.12)

- Статус: завершено и проверено в `AppRoute-Lab`.
- Причина: по журналу `MsiInstaller` на рабочем ПК `0.9.7` без `MSIRESTARTMANAGERCONTROL=Disable` ставился за `22s`, а `0.9.8` и `0.9.11` с этим флагом зависали на `Validating install` на 5-10+ минут (отключение Restart Manager включает устаревший последовательный скан `FilesInUse` по всем процессам/окнам системы), плюс `CloseApplication CloseMessage="yes"` слал `WM_CLOSE` окну `AppRoute.UI`, которое сворачивается в трей.
- Изменения:
  - [src/AppRoute.Installer/Package.wxs](src/AppRoute.Installer/Package.wxs): удален `MSIRESTARTMANAGERCONTROL=Disable` (оставлен `MSIFASTINSTALL=7`), `util:CloseApplication` переведен на `CloseMessage="no" TerminateProcess="1"`.
  - [src/AppRoute.UI/App.xaml.cs](src/AppRoute.UI/App.xaml.cs): добавлена обработка `SessionEnding` для чистого закрытия `AppRoute.UI` при системных событиях.
  - [src/AppRoute.UI/MainWindow.xaml](src/AppRoute.UI/MainWindow.xaml): версия в футере обновлена до `v0.9.12`.
- Проверка в `AppRoute-Lab`:
  - Обновление `AppRoute-0.9.12-win-x64.msi` поверх одновременно работающих `AppRouteLabService` и `AppRoute.UI.exe --minimized`: `UPGRADE_WHILE_RUNNING_OK elapsed=1.03s svc=Running oldUiExited=True`.
  - Артефакты `0.9.12` в `releases\`:
    - `AppRoute-0.9.12-win-x64.msi` (`4.12 MB`, `SHA-256: 8104382631F8C51A38167A2960308C13F1552AA6622A943971A4157B15B695F7`)
    - `AppRoute-0.9.12-win-x64.zip` (`3.12 MB`, `SHA-256: 7E15421DE35F7155148A31D47BFE87B65FDFFECE4961B1FD28B9403EF45D16F0`)
- Точка возобновления: релиз `0.9.12` готов к установке, запушен в `develop` и `main`.

## 18.12.2026, 15:52 МСК, поддержка ICMP (ping и tracert), аудит сохранения и устранение гонок UI/сервиса (ветка develop)

- Статус: завершено и проверено в `AppRoute-Lab`.
- Цель:
  1. Реализовать проброс ICMP Echo Request/Reply и ICMP Time Exceeded / Destination Unreachable (IPv4 и IPv6) через физический сетевой интерфейс (`IP_UNICAST_IF` / `IPV6_UNICAST_IF`), чтобы `ping` и `tracert` работали через `AppRoute-TUN` в режиме `Direct`, но отбрасывались при `Block` (Kill Switch) и `Proxy` (защита от утечки реального IP).
  2. Провести полный аудит механизмов сохранения/применения политики, DNS, прокси и локальных настроек UI и устранить гонки синхронизации.
- Изменения:
  - [src/AppRoute.Wintun/PacketNatEngine.cs](src/AppRoute.Wintun/PacketNatEngine.cs): добавлены `PacketAction.ForwardIcmp`, структура `IcmpForwardPacket`, разбор ICMPv4 Echo Request (type 8) и ICMPv6 Echo Request (type 128) с отсечением multicast/loopback/link-local, а также `BuildIcmpReplyPacket` с пересчетом контрольных сумм и подменой исходного IP во вложенном заголовке при `Time Exceeded` / `Destination Unreachable` (для корректной работы `tracert`).
  - [src/AppRoute.Wintun/WintunTunnelEngine.cs](src/AppRoute.Wintun/WintunTunnelEngine.cs): добавлен асинхронный ICMP-relay (`icmpQueue` + `icmpConcurrency` до 32 одновременных проб) с привязкой к физическому интерфейсу (`IP_UNICAST_IF` / `IPV6_UNICAST_IF`), сохранением TTL и флага DF, корреляцией Echo Reply и `Time Exceeded` / `Destination Unreachable`; ICMP пробрасывается только при `DefaultRouteAction == Direct/SystemDefault` и не `FailClosed`. В `UpdatePolicy` добавлен разрыв существующих прямых TCP-потоков и `directUdpSessions` при активации `All Applications = Proxy` (не только `Block`).
  - [src/AppRoute.UI/ViewModels/MainViewModel.cs](src/AppRoute.UI/ViewModels/MainViewModel.cs): устранена гонка сохранений при быстрых кликах по `Proxy` / `Direct` / `Block` и фоновому 2-секундному `RefreshAsync` - добавлена сериализация `ApplyPolicyAsync` через `policyApplyGate` (`SemaphoreSlim`), строго монотонный счетчик `lastSentPolicyGeneration`, немедленная фиксация `loadedPolicy` при успешном IPC-ответе (без зависимости от пропускаемого `RefreshAsync`), проверка `bool`-результата `ApplyPolicyAsync` во всех вызывающих методах (`SetRuleActionAsync`, `CommitDraftProxyAsync`, `AddDiscoveredProxyAsync`, `SaveProxySecretAsync`, `DeleteProxySecretAsync`, `SyncCompanionAsync`), автоматическая пересинхронизация при рассинхроне `PolicyGeneration` в `RefreshAsync`, сериализация DNS-операций через `dnsApplyGate`, гидратация полной конфигурации DNS (`DohHost`, `Port`, `Path`, `BootstrapIp`, `ProxyId`, `ApplyHostAdapterDns`, `EnforceWfpPortGuard`, `SplitDnsRules`) при подключении UI, а также сохранение выбранного `ProxyId` в `rulePreferredProxies` при смене в выпадающем списке.
  - [src/AppRoute.Contracts/IpcModels.cs](src/AppRoute.Contracts/IpcModels.cs) и [src/AppRoute.Service/Program.cs](src/AppRoute.Service/Program.cs): `GetDnsStatus` теперь возвращает также сохраненную `DnsConfiguration` (`IpcResponse.DnsConfig`).
  - [src/AppRoute.Storage/PolicyStore.cs](src/AppRoute.Storage/PolicyStore.cs): в транзакции `MarkAppliedAsync` добавлена очистка старых архивных поколений политики сверх последних 50 записей.
  - [src/AppRoute.UI/UiPreferencesStore.cs](src/AppRoute.UI/UiPreferencesStore.cs) и [src/AppRoute.Proxy/ProxyDiscovery.cs](src/AppRoute.Proxy/ProxyDiscovery.cs): запись `ui-preferences.json` и `discovered-proxies.json` переведена на атомарную запись через `.tmp` + `File.Move(..., overwrite: true)` под блокировкой.
  - [tests/AppRoute.Tests/Program.cs](tests/AppRoute.Tests/Program.cs): добавлен unit-тест `WintunNatIcmpForwardAndReplyAsync`.
- Проверка в `AppRoute-Lab`:
  - `dotnet build AppRoute.slnx -c Release`: `0` предупреждений, `0` ошибок.
  - `AppRoute.Tests.exe`: `49/49 passed`.
  - Живой тест через `AppRoute-TUN` (`Prefix=0.0.0.0/1 NextHop=172.19.0.2 ifIndex=10`):
    - `Direct`: `ping` `3/3 (0% loss)`, `tracert` прошел оба хопа (`192.168.64.1` -> целевой хост).
    - `All Applications = Block`: `ping` `0/2 (100% loss)`.
    - `All Applications = Proxy`: `ping` `0/2 (100% loss)` (без утечки реального IP).
    - Возврат в `Direct`: `ping` `2/2 (0% loss)`.
- Точка возобновления: код готов в `develop`, осталось по подтверждению пользователя собрать `v0.9.13` MSI и запушить в `develop` / `main`.

## 18.12.2026, 16:18 МСК, светлая пастельная палитра кнопок, живая локализация EN / RU и сборка v0.9.13 (ветка develop)

- Статус: завершено и проверено в `AppRoute-Lab`.
- Изменения:
  - [src/AppRoute.UI/Themes/LightTheme.xaml](src/AppRoute.UI/Themes/LightTheme.xaml), [src/AppRoute.UI/Themes/DarkTheme.xaml](src/AppRoute.UI/Themes/DarkTheme.xaml), [src/AppRoute.UI/App.xaml](src/AppRoute.UI/App.xaml):
    - В светлой теме ("Nordic Crystal") тяжёлые тёмно-насыщенные кнопки переведены на единую лёгкую пастельную палитру: зелёные (`#D1FAE5` / hover `#A7F3D0` / граница `#34D399` / текст `#065F46`), голубые (`#E0F2FE` / hover `#BAE6FD` / граница `#38BDF8` / текст `#075985`), красные (`#FEE2E2` / граница `#F87171` / текст `#991B1B`), янтарные (`#FEF3C7` / текст `#92400E`).
    - Исправлено наследование `Foreground` внутри шаблонов `Button` / `PrimaryButton` / `CyanButton` / `DangerButton` в WPF (раньше глобальный стиль `TextBlock` перебивал цвет текста кнопок на тёмный).
  - [src/AppRoute.UI/Localization/Strings.en.xaml](src/AppRoute.UI/Localization/Strings.en.xaml), [src/AppRoute.UI/Localization/Strings.ru.xaml](src/AppRoute.UI/Localization/Strings.ru.xaml), [src/AppRoute.UI/LocalizationManager.cs](src/AppRoute.UI/LocalizationManager.cs), [src/AppRoute.UI/UiPreferencesStore.cs](src/AppRoute.UI/UiPreferencesStore.cs):
    - Реализовано мгновенное переключение языка `EN | RU` без перезапуска с сохранением в `ui-preferences.json` и обновлением меню трея.
  - [src/AppRoute.UI/MainWindow.xaml](src/AppRoute.UI/MainWindow.xaml), [src/AppRoute.UI/ViewModels/MainViewModel.cs](src/AppRoute.UI/ViewModels/MainViewModel.cs), [src/AppRoute.UI/App.xaml.cs](src/AppRoute.UI/App.xaml.cs), [src/AppRoute.UI/DomainsEditorWindow.xaml](src/AppRoute.UI/DomainsEditorWindow.xaml), [src/AppRoute.UI/FallbackProxiesWindow.xaml](src/AppRoute.UI/FallbackProxiesWindow.xaml), [src/AppRoute.UI/ProcessPickerWindow.xaml](src/AppRoute.UI/ProcessPickerWindow.xaml):
    - Добавлен компактный тумблер `EN | RU` в футере слева от переключателя темы (`Auto | Dark | Light`), а также выбор языка в разделе `Settings`. Переведены все вкладки, кнопки, заголовки таблиц, подписи `All Applications`, диалоги и контекстное меню трея; версия в футере обновлена до `v0.9.13`.
- Проверка в `AppRoute-Lab`:
  - `dotnet build AppRoute.slnx -c Release`: `0` предупреждений, `0` ошибок; `AppRoute.Tests.exe`: `49/49 passed`.
  - Живой WPF-тест `THEME_AND_LOC_SMOKE_PASS`: проверены пастельные токены светлой темы (`#FFD1FAE5` / `#FF065F46`, `#FFE0F2FE` / `#FF075985`, `#FFFEE2E2` / `#FF991B1B`), мгновенное переключение `EN -> RU -> EN` (включая `GlobalRoute`, все 3 диалога и сохранение `Language=Ru` в `ui-preferences.json`).
  - Сборка и тихая установка `AppRoute-0.9.13-win-x64.msi`: `exit=0`, `elapsed=4.07s`, `AppRouteLabService=Running`.
  - Артефакты `0.9.13` в `releases\`:
    - `AppRoute-0.9.13-win-x64.msi` (`4.14 MB`, `SHA-256: C607975FAE8E22C3BE48DEA4AE0544E6A8A4039E438C5BD5CA9BED31E6E18F54`)
    - `AppRoute-0.9.13-win-x64.zip` (`3.14 MB`, `SHA-256: C2896EC44FF3E5E59F4BDD9CC706C85BA79A06692A192E636DFD839F3C41186A`)
- Точка возобновления: релиз `0.9.13` собран и проверен в `AppRoute-Lab`, готов к установке и пушу в `develop` / `main`.

## 18.12.2026, 16:35 МСК, режим доменного фильтра (Только указанные / Кроме указанных) и наглядный UX охвата в таблице правил (ветка develop, v0.9.14)

- Статус: завершено и проверено в `AppRoute-Lab`.
- Изменения:
  - [src/AppRoute.Contracts/Models.cs](src/AppRoute.Contracts/Models.cs): добавлен enum `DomainFilterMode` (`IncludeOnly = 0`, `Exclude = 1`) и обратно совместимое поле `RuleDefinition.DomainFilterMode` (по умолчанию `IncludeOnly`).
  - [src/AppRoute.Core/PolicyCompiler.cs](src/AppRoute.Core/PolicyCompiler.cs): поддержаны оба режима в `CompiledPolicy.Evaluate` (`IncludeOnly` - правило срабатывает только при совпадении домена; `Exclude` - правило срабатывает на весь трафик, кроме совпавших доменов, включая non-TLS/IP-соединения).
  - [src/AppRoute.Wintun/WintunTunnelEngine.cs](src/AppRoute.Wintun/WintunTunnelEngine.cs): при наличии любых доменных правил (`IncludeOnly` или `Exclude`) TCP всегда откладывается до чтения TLS SNI / HTTP Host, а QUIC (`UDP 443`) сбрасывается для перехода браузера на TCP TLS 443.
  - [src/AppRoute.UI/MainWindow.xaml](src/AppRoute.UI/MainWindow.xaml), [src/AppRoute.UI/ViewModels/MainViewModel.cs](src/AppRoute.UI/ViewModels/MainViewModel.cs), [src/AppRoute.UI/DomainsEditorWindow.xaml](src/AppRoute.UI/DomainsEditorWindow.xaml), [src/AppRoute.UI/DomainsEditorWindow.xaml.cs](src/AppRoute.UI/DomainsEditorWindow.xaml.cs), [src/AppRoute.UI/Localization/Strings.en.xaml](src/AppRoute.UI/Localization/Strings.en.xaml), [src/AppRoute.UI/Localization/Strings.ru.xaml](src/AppRoute.UI/Localization/Strings.ru.xaml):
    - Колонка переименована в `SCOPE (SNI)` / `ОХВАТ (SNI)` с тремя чётко различимыми состояниями: `All traffic` / `Весь трафик` (серый), `Only N` / `Только N` (бирюзовый бейдж), `Except N` / `Кроме N` (янтарный бейдж).
    - Кнопки режима в строке показывают счётчик охвата: `Proxy` / `Прокси` (целиком), `Proxy (3)` / `Прокси (3)` (только 3 домена), `Proxy (-3)` / `Прокси (-3)` (всё, кроме 3 доменов).
    - В `DomainsEditorWindow` добавлен переключатель `"Only listed domains"` / `"All traffic except listed"` (`"Только указанные домены"` / `"Весь трафик, кроме указанных"`) с живым пояснением; версия в футере обновлена до `v0.9.14`.
  - [tests/AppRoute.Tests/Program.cs](tests/AppRoute.Tests/Program.cs): добавлен тест #50 `DomainFilterModeIncludeAndExcludeAsync` (включая сохранение в SQLite).
- Проверка в `AppRoute-Lab`:
  - `dotnet build AppRoute.slnx -c Release`: `0` предупреждений, `0` ошибок; `AppRoute.Tests.exe`: `50/50 passed`.
  - Тихая установка `AppRoute-0.9.14-win-x64.msi`: `exit=0`, `elapsed=5.06s`, `AppRouteLabService=Running`.
  - Артефакты `0.9.14` в `releases\`:
    - `AppRoute-0.9.14-win-x64.msi` (`4.14 MB`, `SHA-256: DAD0ABA85BFD78D8A5F52BA96D8134B0B65959670F1C7C857DA9FBAC80AE2FE0`)
    - `AppRoute-0.9.14-win-x64.zip` (`3.14 MB`, `SHA-256: 9D1555EBA4E0DC21029327514B2A20DE831EB33B7846BE2152EDC2CEFF81E71B`)
- Точка возобновления: релиз `0.9.14` собран и проверен в `AppRoute-Lab`, готов к установке и пушу в `develop` / `main`.

## 18.12.2026, 17:09 МСК, UI-полировка v0.9.15: подпись цели под охватом доменов, сворачиваемый Route Preview и чистая шапка статуса (ветка develop)

- Статус: завершено и проверено в `AppRoute-Lab`.
- Изменения:
  - [src/AppRoute.UI/ViewModels/MainViewModel.cs](src/AppRoute.UI/ViewModels/MainViewModel.cs) и [src/AppRoute.UI/MainWindow.xaml](src/AppRoute.UI/MainWindow.xaml):
    - Под бейджем `Только N` / `Кроме N` в колонке `ОХВАТ (SNI)` добавлена компактная подпись реального назначения (например, `в RU1-FR1`, `3 -> напрямую`, `3 -> RU1-FR1`, `блок`, либо предупреждение `⚠ всё напрямую`, если правило совпадает с `Все приложения`).
    - Выпадающий список `ПРОКСИ` приглушается (`Opacity=0.48`), когда режим строки или `Все приложения` не `Прокси`.
    - Панель `Тест IP / Порт` (`Route Preview`) свёрнута по умолчанию в аккуратный переключатель `▸ Проверка маршрута` справа в шапке блока `// ДОБАВИТЬ ПРИЛОЖЕНИЕ`.
    - Из верхней шапки убраны технические строки `Policy generation <ticks> active;` и длинный SID `S-1-5-21-...`; заголовки и описания шапки локализованы для `EN | RU` (строка роли показывается только в режиме без прав администратора). Версия в футере обновлена до `v0.9.15`.
- Проверка в `AppRoute-Lab`:
  - `dotnet build AppRoute.slnx -c Release`: `0` предупреждений, `0` ошибок; `AppRoute.Tests.exe`: `50/50 passed`.
  - Тихая установка `AppRoute-0.9.15-win-x64.msi`: `exit=0`, `elapsed=5.08s`, `AppRouteLabService=Running`.
  - Артефакты `0.9.15` в `releases\`:
    - `AppRoute-0.9.15-win-x64.msi` (`4.14 MB`, `SHA-256: 63295E427CAB916493CD03A514695164F0ECA55CF2B755719068777EC37EAC0E`)
    - `AppRoute-0.9.15-win-x64.zip` (`3.15 MB`, `SHA-256: 5B82B08D7010A87925EB8C132CEF04F56EFB687A7C604AA02136FE0DE6D78370`)
- Точка возобновления: финальный `0.9.15` собран и проверен в `AppRoute-Lab`, готов к установке и пушу в `develop` / `main`.

## 18.12.2026, 17:15 МСК, новый интерактивный Dashboard с графиками трафика и группировка Активности по приложениям (ветка develop, v0.9.16)

- Статус: завершено и проверено в `AppRoute-Lab`.
- Цель: полностью переработать вкладки `Обзор` (`Dashboard`) и `Активность` (`Activity`) в живую, наглядную и полезную панель сетевой телеметрии с сохранением статистики (За сегодня и Всего) в SQLite.
- Изменения:
  - [src/AppRoute.Contracts/IpcModels.cs](src/AppRoute.Contracts/IpcModels.cs): добавлены `RouteTrafficDto`, `AppTrafficDto`, `TrafficSnapshotDto` (счётчики За сегодня и Всего, разбивка Proxy/Direct, последний маршрут) и поле `Traffic` в `IpcResponse`.
  - [src/AppRoute.Wintun/WintunTunnelEngine.cs](src/AppRoute.Wintun/WintunTunnelEngine.cs), [src/AppRoute.Service/RoutingBackends.cs](src/AppRoute.Service/RoutingBackends.cs), [src/AppRoute.Service/Program.cs](src/AppRoute.Service/Program.cs):
    - Внедрены lock-free (`Interlocked`) счётчики трафика (За сегодня и Всего) по каждому маршруту (`Direct` + каждый прокси) и каждому приложению (лимит 256 бакетов) на всех 4 путях (Proxied/Direct TCP и UDP) с автоматическим суточным сбросом в полночь (сохраняя Всего).
    - Реализовано сохранение телеметрии `"traffic_totals_v1"` в SQLite `app_settings` каждые 30 сек и при остановке службы, загрузка при старте и команда IPC `ResetTrafficStats`.
  - [src/AppRoute.UI/Controls/LiveTrafficChart.cs](src/AppRoute.UI/Controls/LiveTrafficChart.cs) и [src/AppRoute.UI/Controls/RouteDonutChart.cs](src/AppRoute.UI/Controls/RouteDonutChart.cs):
    - Векторный график скорости (`LiveTrafficChart`) за последние 2 минуты с плавными кривыми, градиентной заливкой, авто-масштабом оси Y, переключением `Общая (↓ / ↑)` / `По маршрутам` и интерактивным перекрестием с подсказкой при наведении.
    - Интерактивная кольцевая диаграмма (`RouteDonutChart`) по маршрутам с подсветкой сектора при наведении, автоматической адаптацией к темам `Dark Obsidian` и `Light Crystal`.
  - [src/AppRoute.UI/ViewModels/MainViewModel.Telemetry.cs](src/AppRoute.UI/ViewModels/MainViewModel.Telemetry.cs), [src/AppRoute.UI/MainWindow.xaml](src/AppRoute.UI/MainWindow.xaml), [src/AppRoute.UI/Localization/Strings.en.xaml](src/AppRoute.UI/Localization/Strings.en.xaml), [src/AppRoute.UI/Localization/Strings.ru.xaml](src/AppRoute.UI/Localization/Strings.ru.xaml):
    - Вкладка `Обзор`: 4 KPI-карточки (скорость и пик, трафик за сегодня и всего с разбивкой Proxy/Direct, активные соединения, режим маршрутизации), график скорости, кольцевая диаграмма + полосы по маршрутам, блок `Топ приложений`, матрица здоровья системы + StrangeVPN + быстрые переходы и сброс счётчиков.
    - Вкладка `Активность`: переключатель `По приложениям` (по умолчанию) | `Потоки`. В режиме `По приложениям` показаны иконка, приложение, активные потоки, маршрут, двухцветная шкала `Прокси / Прямой`, текущая скорость (`↓ / ↑`), суммарный трафик `За сегодня` и `Всего`, плюс поиск и сброс счётчиков. Режим `Потоки` сохраняет сырой лог соединений с `Разорвать выбранное` и `Очистить историю`.
  - [tests/AppRoute.Tests/Program.cs](tests/AppRoute.Tests/Program.cs): добавлен тест #51 `TrafficTelemetryPersistenceAndRolloverAsync` (восстановление за сегодня/всего, сброс в полночь с сохранением Всего, `ResetTrafficStats`).
- Проверка в `AppRoute-Lab`:
  - `dotnet build AppRoute.slnx -c Release`: `0` предупреждений, `0` ошибок; `AppRoute.Tests.exe`: `51/51 passed`.
  - Живой WPF-смоук с рендером скриншотов в `Dark`/`Light` и `RU`/`EN` (`UI_TELEMETRY_SMOKE_V3_PASS`, `SMOKE_EXIT=0`): проверена компоновка, отсутствие обрезаний и переключение режимов.
  - Тихая установка `AppRoute-0.9.16-win-x64.msi`: служба `AppRouteLabService=Running`, `AppRoute.Cli.exe service-status` вернул `State=Ready Backend=Wintun RelayHealthy=1`.
  - Артефакт `0.9.16` в `releases\`:
    - `AppRoute-0.9.16-win-x64.msi` (`4.18 MB`, `SHA-256: BBF7C23F4FBEE2ECF6135C8A4C9EC6B680AB76D209F886ADBF5992F1C2C6FE8F`)
- Точка возобновления: релиз `0.9.16` собран, визуально и функционально проверен в `AppRoute-Lab`, готов к установке и коммиту/пушу в `develop` / `main`.

## 18.12.2026, 17:40 МСК, релиз AppRoute v1.0.0 (синхронизация develop и main + GitHub Release)

- Статус: завершено и проверено в `AppRoute-Lab`.
- Изменения:
  - Поднята версия продукта до `1.0.0` ([MainWindow.xaml](src/AppRoute.UI/MainWindow.xaml), [Program.cs](src/AppRoute.Service/Program.cs), [build-release-bundle.ps1](tools/build-release-bundle.ps1), [build-release-msi.ps1](tools/build-release-msi.ps1), [generate-msi-assets.ps1](tools/generate-msi-assets.ps1)) и актуализирован [README.md](README.md) под полный набор возможностей `v1.0.0` (Global TUN / Kill Switch, ICMP `ping`/`tracert`, режимы доменов `IncludeOnly` / `Exclude` + пресеты, живой Dashboard с графиками и кольцевой диаграммой, группировка Активности по приложениям с SQLite-статистикой За сегодня / Всего, светлая и тёмная темы, локализация `EN | RU`, 51 юнит-тест).
- Проверка в `AppRoute-Lab`:
  - `dotnet build AppRoute.slnx -c Release`: `0` предупреждений, `0` ошибок; `AppRoute.Tests.exe`: `51/51 passed`.
  - Тихий апгрейд `0.9.16 -> 1.0.0` через `AppRoute-1.0.0-win-x64.msi`: `exit=0`, `7.09s`, `AppRouteLabService=Running`, `version.json = 1.0.0`, `AppRoute.Cli.exe service-status` -> `State=Ready Backend=Wintun RelayHealthy=1`.
  - Артефакты `1.0.0` в `releases\`:
    - `AppRoute-1.0.0-win-x64.msi` (`4.18 MB`, `SHA-256: 3547DB833FAD20B0FD214AFFC79C0B2A5F2BB95B3BC0D9569A100972B4A20D49`)
    - `AppRoute-1.0.0-win-x64.zip` (`3.20 MB`, `SHA-256: 464F1499C20F20082B89A8BA361AB4143D848767ADE4720DE950360708A490DC`)
- Точка возобновления: ветки `develop` и `main` синхронизированы на `v1.0.0`, тег и GitHub Release `v1.0.0` опубликованы.
