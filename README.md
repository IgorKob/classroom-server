# Classroom Server

Сервер управления учебными ПК: аудитории и аренда, регистрация ПК, команды, файлы, политики, телеметрия, события и журнал аудита. Один процесс ASP.NET Core (.NET 10), SQLite, REST `/api/v1` и WebSocket `/ws`.

Встроенная панель управления доступна на `http://127.0.0.1:7443/ui` после запуска сервера. `docs/ui-preview.html` — исходный статический макет с примерными данными, по которому собрана панель. Готового агента ПК нет; `Classroom.TestClient` — смоук-клиент, который для проверки играет его роль.

## Быстрая установка (Windows)

Скачайте [ClassroomServerSetup-1.1.0.exe](dist/ClassroomServerSetup-1.1.0.exe) или файл из [GitHub Releases](https://github.com/IgorKob/classroom-server/releases/latest) и запустите его.

Установщик ставит сервер в `%LOCALAPPDATA%\Programs\Classroom Server`, создаёт ярлыки в меню «Пуск» и, по желанию, на рабочем столе. Ярлык **Classroom Server** запускает локальный сервер на `http://127.0.0.1:7443` (HTTP только на loopback) и открывает панель управления в браузере. Окно сервера остаётся открытым; его закрытие останавливает сервер. Установщик не подписан, поэтому SmartScreen может показать предупреждение.

При первом запуске создаётся администратор `admin`; начальный пароль генерируется и сохраняется сервером локально. Закрыть сервер — `Ctrl+C` в этом окне. Удаление — через «Установленные приложения» Windows; каталог `data` остаётся. Для HTTPS/LAN используйте настройку из [docs/OPERATIONS.md](docs/OPERATIONS.md), а не локальный HTTP-ярлык.

Если установлена старая версия 1.0.0 без панели, закройте окно её сервера перед запуском установщика 1.1.0. Каталог `data` и пароль сохранятся.

Пересобрать установщик из исходников (нужен Inno Setup 6):

```powershell
powershell -ExecutionPolicy Bypass -File deploy/build-windows-installer.ps1
```

## Веб-панель

Панель открывается по адресу `http://127.0.0.1:7443/ui` (на VPS — `https://<host>:7443/ui`). Вход — учётной записью из таблицы `users`; токен хранится в `sessionStorage` вкладки.

Разделы: аудитории с арендой, ПК с фильтрами и подтверждением, команды с созданием и повтором групп, политики, файлы, журнал аудита (только администратор). Администратор может создавать аудитории, ключи регистрации и новые команды; преподаватель видит назначенные аудитории и может брать/освобождать управление.

Панель работает через REST `/api/v1` и периодически обновляет ПК, команды и файлы. Она не открывает браузерный WebSocket и не заменяет API: назначение политик, правка раскладок, загрузка файлов и телеметрия остаются доступны через API и агент ПК.

Для существующих программ PrepodClient при включённом TLS поднимается совместимый TLS JSON Lines порт `CLASSROOM_LEGACY_PORT` (по умолчанию `7444`). Он использует те же БД, пользователей и аудит; поддержаны вход, операции, комнаты, аренды, команды и события входа/выхода студентов. Пароли учётных записей, перенесённых из прототипа 1.0, проверяются по прежнему формату и автоматически обновляются после первого успешного входа. Остальные события через мост пока не транслируются; `0` отключает порт.

Для студентов есть отдельные профили, самостоятельная регистрация `/api/v1/student/auth/register`, вход `/api/v1/student/auth/login` и выход `/api/v1/student/auth/logout`; они не дают прав преподавателя или администратора. В разделе «Студенты» веб-панели администратор видит профили, активные сеансы, входы и выходы студентов; данные обновляются автоматически. Преподаватели получают успешные входы и выходы студентов в ленте уведомлений PrepodClient. Подробности — в `docs/PROTOCOL.md`.

## Состав

| Путь | Назначение |
| --- | --- |
| `src/Classroom.Contracts` | Конверт и версия протокола, canonical JSON и SHA-256, общие исключения |
| `src/Classroom.Manager` | SQLite-хранилище, baseline-схема, запросы, резервная копия БД |
| `src/Classroom.Core` | Доменная логика: вход, аудитории, ПК, аренда, команды, файлы, политики, события, телеметрия, retention |
| `src/Classroom.Host` | Kestrel, REST-эндпоинты, WebSocket `/ws`, веб-панель `/ui`, rate limit, фоновое обслуживание |
| `src/Classroom.Host/wwwroot` | Исходники встроенной панели управления |
| `src/Classroom.TestClient` | Смоук-клиент: вход, регистрация ПК, WS, команда `test.ping` |
| `src/Classroom.LoadTest` | Нагрузочный WSS-клиент: N агентов ПК, регистрация и `test.ping`; см. `src/Classroom.LoadTest/README.md` |
| `tests/Classroom.Tests` | xUnit-тесты Core/Manager на временной SQLite |
| `deploy` | systemd unit, пример env, Linux publish, сборка Windows-установщика, публичный CA-сертификат |
| `packaging/windows` | Inno Setup script и launcher `run.cmd` |
| `dist` | собранный установщик `ClassroomServerSetup-1.1.0.exe` |
| `docs` | Протокол, эксплуатация, UI-макет |

## Требования

- .NET SDK 10 (`net10.0` задан в `Directory.Build.props`).
- Для штатного запуска — TLS-сертификат и закрытый ключ. HTTP допускается только явным dev-режимом.
- Для Linux-деплоя — Linux x64 и systemd. `deploy/publish.ps1` собирает self-contained single-file бинарник.

## Локальный запуск

Bash:

```bash
export CLASSROOM_TLS_MODE=http
export CLASSROOM_BIND=127.0.0.1
export CLASSROOM_BOOTSTRAP_SECRET='замените-на-длинное-случайное-значение'
dotnet run --project src/Classroom.Host
```

PowerShell:

```powershell
$env:CLASSROOM_TLS_MODE='http'; $env:CLASSROOM_BIND='127.0.0.1'
$env:CLASSROOM_BOOTSTRAP_SECRET='замените-на-длинное-случайное-значение'
dotnet run --project src/Classroom.Host
```

Сервер слушает `127.0.0.1:7443`. Каталог данных по умолчанию — `data/` от текущего каталога: `data/manager.db`, `data/files`, `data/backups`.

При пустой БД создаётся администратор `admin` (или `CLASSROOM_BOOTSTRAP_USER`) с паролем из `CLASSROOM_BOOTSTRAP_SECRET`. На непустой БД секрет не нужен. В Windows-сборке без `CLASSROOM_BOOTSTRAP_SECRET` начальный пароль генерируется автоматически.

`CLASSROOM_TLS_MODE=http` (или `CLASSROOM_HTTP_INSECURE=1`) отключает TLS. Для реального контура используйте `CLASSROOM_CERT` и `CLASSROOM_KEY`; полный список переменных — в [docs/OPERATIONS.md](docs/OPERATIONS.md).

### Проверка

```bash
curl http://127.0.0.1:7443/healthz
curl http://127.0.0.1:7443/readyz
```

`/healthz` отвечает `{"status":"ok"}`. `/readyz` читает настройки из БД и отвечает `{"status":"ready"}` либо `503 {"status":"unavailable"}`.

Смоук-клиент:

```bash
dotnet run --project src/Classroom.TestClient -- \
  --url http://127.0.0.1:7443 --user admin --password 'пароль'
```

Флаг `--verbose` печатает типы WS-сообщений. Для HTTPS укажите `--url https://...`. Доверие к локальному CA проверяется флагом `--ca`:

```bash
dotnet run --project src/Classroom.TestClient -- \
  --url https://classroom.example:7443 --ca deploy/certs/classroom-server-ca.crt \
  --user admin --password 'пароль'
```

Флаг `--insecure` по-прежнему отключает проверку сертификата для тестового контура.

Смоук создаёт аудиторию, ключ регистрации и ПК с модулем `test`, подключается по WS, отправляет команду `test.ping`, проверяет идемпотентность и успешное завершение группы. Файлы, политики, телеметрию, TLS и retention он не проверяет.

Автотесты запускаются из корня: `dotnet test ClassroomServer.slnx`. Нагрузочный сценарий и его параметры — в `src/Classroom.LoadTest/README.md`.

## Деплой

```powershell
pwsh ./deploy/publish.ps1
```

Результат — `artifacts/publish/` (Linux x64, self-contained, single-file). Готовые файлы:

- `deploy/classroom-server.service` — unit для `/opt/classroom-server/Classroom.Host`;
- `deploy/server.env.example` — пример `/etc/classroom-server/server.env`;
- `deploy/certs/classroom-server-ca.crt` — публичный сертификат локального CA; закрытый ключ CA и серверные `server.crt`/`server.key` в репозиторий не входят.

Пути, сертификаты, systemd, бэкапы, retention и откат описаны в [docs/OPERATIONS.md](docs/OPERATIONS.md).

## Документация

- [docs/PROTOCOL.md](docs/PROTOCOL.md) — REST `/api/v1`, WebSocket `/ws`, конверт, авторизация, команды, файлы, политики, телеметрия, ошибки.
- [docs/OPERATIONS.md](docs/OPERATIONS.md) — systemd, TLS, переменные окружения, бэкапы, retention, обновление и откат.
- [docs/UI.md](docs/UI.md) — назначение, структура и ограничения статического макета.
- [docs/ui-live.png](docs/ui-live.png) — снимок работающей панели `/ui` с подключённым API.
- [docs/ui-preview.html](docs/ui-preview.html) — макет: аудитории, ПК, команды, политики, файлы, журнал. Открывается как локальный файл, без CDN и сети.
- [docs/ui-preview.png](docs/ui-preview.png) — снимок макета 1440×1000.
- [docs/DEPLOYED.md](docs/DEPLOYED.md) — что и куда развёрнуто, где пароль администратора и резервная копия прототипа.
- [docs/LOAD-REPORT.md](docs/LOAD-REPORT.md) — прогон 100 одновременных WSS-агентов и его ограничения.

## Ограничения

- Один экземпляр на БД: соединения WS, ожидания телеметрии и политик хранятся в памяти процесса. Кластер и горизонтальное масштабирование не поддерживаются.
- CORS и `UseForwardedHeaders` не настроены. Браузер с другого origin и обратный прокси с подменой схемы/IP требуют доработки.
- Браузерный `WebSocket` не умеет передавать `Authorization`; сервер не принимает токен в query. Панель `/ui` использует REST, а не браузерный WSS.
- Windows-службы и контейнеров в репозитории нет; установщик запускает сервер в консольном окне.
- Агент ПК не входит в поставку: протокол WS описан в [docs/PROTOCOL.md](docs/PROTOCOL.md), роль агента в смоуке исполняет `Classroom.TestClient`.
- `core.signing_secret` хранится в БД и не возвращается через `/api/v1/settings`; менять его через API нельзя. Подробнее — в [docs/OPERATIONS.md](docs/OPERATIONS.md).
