# AppRoute Test Application

Небольшое тестовое WinForms-приложение для проверки маршрутизации и блокировок в AppRoute.

## Запуск

Готовый файл: `run\AppRouteTestApp.exe`

Сборка из исходников:

```powershell
dotnet build AppRouteTestApp.csproj -c Release -o run -p:RestoreSources=""
```

## Что умеет

- **Открыть URL / ipinfo.io**: HTTP/HTTPS запрос (по умолчанию `https://api.ipify.org/`), отображает IP, страну и красиво форматирует JSON.
- **DNS (System OS)**: системный DNS-запрос Windows (`google.com` по умолчанию).
- **DNS (Raw UDP:53)**: прямой UDP-пакет на порт 53 (по умолчанию `1.1.1.1`) для проверки перехвата/блокировки UDP DNS.
- **QUIC / HTTP3 (UDP:443)**: принудительный HTTP/3 запрос (`https://cloudflare-quic.com/`) для проверки QUIC/UDP.
- **Тест IPv6 (api6)**: проверка IPv6-трафика (`https://api6.ipify.org/`).
- **TCP + TLS тест**: прямое TCP-соединение и TLS handshake на `host:port` (по умолчанию `1.1.1.1:443`).
- **Дочерний процесс**: запускает сам себя с `--child-fetch <url>` для проверки наследования правил AppRoute дочерними процессами.
- **Кнопка "Копировать путь"**: копирует полный путь к EXE для вставки в AppRoute -> Applications.
