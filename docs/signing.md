# Подпись драйвера и статус релиза

Статус на 09.12.2026:

## 1. Основной режим для обычной Windows 11 с Secure Boot и HVCI (backend `Wintun`)

Для работы на обычной Windows 11 x64 со включенными **Secure Boot** и **HVCI** без `testsigning` и без покупки EV-сертификата / регистрации в Microsoft Hardware Developer Program используется официальный WHQL-подписанный драйвер **Wintun** (`third_party\wintun\amd64\wintun.dll`, версия `0.14.1`, подпись `CN=WireGuard LLC`, встроенный драйвер `wintun.sys` подписан Microsoft WHQL):

- SHA-256 `wintun-0.14.1.zip`: `07C256185D6EE3652E09FA55C0B673E2624B565E02C4B9091C79CA7D2F24EF51`.
- SHA-256 `amd64/wintun.dll`: `E5DA8447DC2C320EDC0FC52FA01885C103DE8C118481F683643CACC3220DAFCE` (`427552` байта).
- Пакет `AppRoute-0.9.2-win-x64.zip` (`-Backend Wintun`, по умолчанию) не содержит собственного `.sys` и тестового сертификата.
- Проверено в `AppRoute-Lab` при **`Confirm-SecureBootUEFI = True`** и **`bcdedit testsigning off`**: установка, маршрутизация IPv4/IPv6 через SOCKS5 (включая DPAPI auth), наследование потомками, блокировка UDP, прямой выход `SystemDefault`, горячая смена политики, fail-closed при аварийном завершении службы и удаление прошли полностью (`WINTUN_E2E_PASS`).
- Защита fail-closed при остановке/падении службы и `GlobalBootGuard` работают через стандартный user-mode API Windows Filtering Platform (`fwpuclnt.dll`, persistent/boot-time фильтры + динамическая сессия `FWPM_SESSION_FLAG_DYNAMIC`) без собственного kernel-драйвера.

## 2. Альтернативный лабораторный режим (собственный WFP-драйвер `AppRoute.Driver.sys`)

Собственный WFP callout driver `AppRoute.Driver.sys` сохранен в репозитории как второй backend (`-Backend WfpDriver` или `-Backend Dual`). Он подписан только тестовым сертификатом лаборатории `CN=AppRoute Lab Test Driver` и требует выключенного Secure Boot и `bcdedit /set testsigning on`. Для его запуска на обычной Windows 11 без Test Mode по-прежнему потребовалась бы учетная запись Microsoft Hardware Developer Program (юрлицо + EV-сертификат + Attestation/WHQL подпись).
