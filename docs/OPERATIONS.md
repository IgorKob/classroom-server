# Эксплуатация Classroom Server

Документ описывает Linux-деплой по файлам `deploy/` и фактическую конфигурацию `src/Classroom.Host/Program.cs`, `src/Classroom.Core`, `src/Classroom.Manager`. Проверено по коду на 22.12.2026.

## 1. Установка на Linux x64 с systemd

Пути из `deploy/classroom-server.service` и `deploy/server.env.example`:

| Что | Где |
| --- | --- |
| Приложение | `/opt/classroom-server/Classroom.Host` |
| Рабочий каталог и данные | `/var/lib/classroom-server` |
| БД | `/var/lib/classroom-server/manager.db` |
| VPS-файлы | `/var/lib/classroom-server/files` |
| Резервные копии БД | `/var/lib/classroom-server/backups` |
| Переменные окружения | `/etc/classroom-server/server.env` |
| TLS | `/etc/classroom-server/tls/server.crt`, `/etc/classroom-server/tls/server.key` |
| Unit | `/etc/systemd/system/classroom-server.service` |
| Публичный CA | `deploy/certs/classroom-server-ca.crt` |

Встроенная панель доступна по `/ui` (`http://127.0.0.1:7443/ui`, на VPS с TLS — `https://<host>:7443/ui`). В `publish` вместе с бинарником должен копироваться каталог `wwwroot`. Для Windows-установки см. `README.md`.

Сборка (из корня репозитория, PowerShell):

```powershell
pwsh ./deploy/publish.ps1
```

Скрипт запускает `dotnet publish` для `linux-x64`, `Release`, self-contained, single-file. Результат — `artifacts/publish/`: исполняемый `Classroom.Host`, `libe_sqlite3.so` и служебный JSON. Копируется весь каталог.

Установка (пример):

```bash
sudo useradd --system --home-dir /var/lib/classroom-server --shell /usr/sbin/nologin classroom
sudo install -d -o classroom -g classroom -m 750 \
  /var/lib/classroom-server /var/lib/classroom-server/files /var/lib/classroom-server/backups /var/log/classroom-server
sudo install -d -m 755 /opt/classroom-server
sudo cp -a artifacts/publish/. /opt/classroom-server/
sudo chown -R root:root /opt/classroom-server

sudo install -d -m 750 /etc/classroom-server /etc/classroom-server/tls
sudo install -m 600 deploy/server.env.example /etc/classroom-server/server.env
# отредактируйте /etc/classroom-server/server.env: пароль, пути, сертификаты

sudo install -m 644 deploy/classroom-server.service /etc/systemd/system/classroom-server.service
sudo systemctl daemon-reload
sudo systemctl enable --now classroom-server
```

Unit: `Type=simple`, `User=classroom`, `Group=classroom`, `WorkingDirectory=/var/lib/classroom-server`, `EnvironmentFile=/etc/classroom-server/server.env`, `ExecStart=/opt/classroom-server/Classroom.Host`, `Restart=on-failure`, `RestartSec=3`, `TimeoutStopSec=20`. Включены `ProtectSystem=strict`, `ProtectHome=true`, `PrivateTmp=true`, `NoNewPrivileges=true`; запись разрешена только в `/var/lib/classroom-server` и `/var/log/classroom-server` (`ReadWritePaths`). Приложение пишет логи в stdout/stderr, то есть в journald; `/var/log/classroom-server` в текущем коде не используется.

`UMask` в unit не задан. Для ограничения прав создаваемых файлов можно добавить `UMask=0077` в секцию `[Service]` и выполнить `systemctl daemon-reload`; каталоги данных уже создаются с `750`.

Сборка и запуск требуют .NET SDK 10 только на этапе publish. На сервере self-contained бинарник .NET не требует.

## 2. TLS и сертификаты

По умолчанию Kestrel слушает HTTPS с `CLASSROOM_CERT` и `CLASSROOM_KEY`. Оба файла должны существовать на старте, иначе процесс завершится с ошибкой «Для TLS нужны CLASSROOM_CERT и CLASSROOM_KEY; HTTP допустим только в dev-режиме».

- `CLASSROOM_CERT` — PEM-сертификат сервера (цепочка), `CLASSROOM_KEY` — PEM-закрытый ключ.
- Имя или IP в SAN сертификата должны совпадать с адресом, по которому подключаются клиенты и `Classroom.TestClient`.
- `deploy/certs/classroom-server-ca.crt` — только публичный сертификат локального CA `CN=Classroom Server Local CA` (срок до 19.12.2036). Закрытого ключа CA и серверных `server.crt`/`server.key` в репозитории нет. Выпустите серверный сертификат для нужного имени/адреса, подпишите его этим CA (или замените CA на свой) и положите файлы в `/etc/classroom-server/tls/`.
- Ключ должен читаться пользователем `classroom`: например, `chown root:classroom server.key && chmod 640 server.key`. Сертификат — `644`.
- После замены сертификата перезапустите сервис: Kestrel читает файлы при старте.
- Проверка через локальный CA: `curl --cacert deploy/certs/classroom-server-ca.crt https://<host>:7443/readyz`. Смоук-клиент: `--ca deploy/certs/classroom-server-ca.crt`. Флаг `--insecure` отключает проверку и годится только для тестового контура.
- `CLASSROOM_TLS_MODE=http` или `CLASSROOM_HTTP_INSECURE=1` полностью отключают TLS. Это режим локальной разработки; не используйте его в сети. В этом режиме `/` вернёт `"transport":"ws"`, иначе — `"wss"`.
- `UseForwardedHeaders` в `Program.cs` не подключён. При терминации TLS на обратном прокси исходная схема и IP клиента в аудит не попадут без доработки. Предпочтительна прямая работа Kestrel с TLS; при прокси на loopback учитывайте это и настройте upgrade для `/ws`.

## 3. Переменные окружения

Читаются один раз при старте; после изменения перезапустите сервис.

| Переменная | По умолчанию | Назначение |
| --- | --- | --- |
| `CLASSROOM_BIND` | `0.0.0.0` | адрес Kestrel: `0.0.0.0`/`*`, `::` или конкретный IP; иное значение разбирается как IP и может упасть на старте |
| `CLASSROOM_PORT` | `7443` | TCP-порт; положительное целое |
| `CLASSROOM_LEGACY_PORT` | `7444` (только при TLS) | TCP-порт TLS JSON Lines для существующих клиентов PrepodClient; `0` отключает |
| `CLASSROOM_DB` | `data/manager.db` | путь к SQLite; относительный разрешается от `WorkingDirectory` |
| `CLASSROOM_FILE_DIR` | `data/files` | каталог VPS-файлов |
| `CLASSROOM_BACKUP_DIR` | `data/backups` | каталог резервных копий БД |
| `CLASSROOM_CERT` | — | PEM-сертификат TLS; обязателен вне dev-режима |
| `CLASSROOM_KEY` | — | PEM-ключ TLS; обязателен вне dev-режима |
| `CLASSROOM_TLS_MODE` | — | `http` (без учёта регистра) отключает TLS; иное значение не отключает |
| `CLASSROOM_HTTP_INSECURE` | — | `1` отключает TLS; учитывается только точное значение `1` |
| `CLASSROOM_BOOTSTRAP_USER` | `admin` | имя первого администратора при пустой БД |
| `CLASSROOM_BOOTSTRAP_SECRET` | — | пароль первого администратора; обязателен, если пользователей ещё нет |
| `CLASSROOM_HEARTBEAT_MS` | `10000` | ожидаемый интервал heartbeat, передаётся в `hello` |
| `CLASSROOM_HEARTBEAT_TIMEOUT_MS` | `30000` | таймаут, после которого ПК становится `unresponsive` |
| `CLASSROOM_SESSION_TTL_MINUTES` | `720` | срок access-сессии и сессии refresh |
| `CLASSROOM_MAX_FRAME_BYTES` | `1048576` | максимальный размер WS-сообщения |
| `CLASSROOM_LEASE_SECONDS` | `300` | TTL аренды по умолчанию |
| `CLASSROOM_BACKUP_INTERVAL_HOURS` | `24` | минимальный интервал автоматического бэкапа; нечисловое/≤0 → 24 |

Особенности:

На порту `CLASSROOM_LEGACY_PORT` новый Core поддерживает совместимый JSON Lines протокол старых клиентов (TLS с тем же сертификатом): вход по учётным записям новой БД, операции, аудитории, аренда и команды. Мост использует те же данные и аудит; push-уведомления и `events.list` в нём пока не реализованы. Новые программы подключаются к HTTPS/WSS на `CLASSROOM_PORT`. Учётные записи, перенесённые из прототипа 1.0, входят со своими прежними паролями (формат `pbkdf2_sha256`); после первого успешного входа хеш автоматически пересчитывается в `pbkdf2-sha512`.

- Первый администратор создаётся только при пустой таблице `users`; если пользователи есть, `CLASSROOM_BOOTSTRAP_SECRET` игнорируется. Пароль bootstrap-пользователя не проверяется на длину — задайте длинное случайное значение. После первого успешного входа строку с секретом лучше удалить из `server.env`.
- `CLASSROOM_BACKUP_INTERVAL_HOURS` читается как `double > 0`; остальные числовые переменные — положительные целые, иначе исключение на старте.
- Параметр `RefreshTtlDays` есть в `CoreOptions`, но из окружения не задаётся и в текущей логике не используется.
- Остальные лимиты и поведение — в [PROTOCOL.md](PROTOCOL.md).

## 4. Настройки в БД

`GET /api/v1/settings` и `PATCH /api/v1/settings/{key}` доступны только администратору. Значения хранятся в `system_settings` как JSON. Для `PATCH` тело — `{"value": ...}`; неизвестный ключ — `400`, `core.signing_secret` не отдаётся в `GET` и не меняется (`403`).

| Ключ | По умолчанию | Допустимо | Влияние |
| --- | --- | --- | --- |
| `command.default_ttl_seconds` | 300 | 1–2 592 000 | TTL команды, если `ttlSeconds` не передан |
| `command.max_batch_targets` | 500 | 1–10 000 | максимум получателей команды и файловой группы |
| `command.power_deferral_allowed` | `false` | boolean | разрешить `deferred` для управления питанием |
| `file.allow_lan` | `true` | boolean | разрешить LAN-передачи |
| `file.vps_quota_bytes` | 1 073 741 824 | 0–1 000 000 000 000 000 | квота резервирования VPS; 0 отключает VPS |
| `file.vps_threshold_bytes` | 10 485 760 | 0–1 000 000 000 000 | порог `auto` для выбора VPS |
| `file.token_ttl_seconds` | 900 | 30–86 400 | TTL файлового токена (не позднее срока передачи) |
| `retention.audit_days` | 180 | 0–36 500 | 0 — не удалять аудит |
| `retention.commands_days` | 30 | 0–36 500 | 0 — не удалять историю команд и старые строки файлов |
| `retention.events_days` | 30 | 0–36 500 | 0 — не удалять события и диагностику |
| `retention.files_hours` | 24 | 1–8 760 | срок жизни новых передач; 0 недопустим |
| `retention.policy_history_days` | 90 | 0–36 500 | 0 — не удалять старые ревизии |
| `retention.logs_days` | 14 | 0–36 500 | **хранится, но текущим retention не используется** |
| `backup.keep` | 7 | 1–1 000 | сколько файлов `classroom-*.db` хранить |
| `core.signing_secret` | генерируется | — | ключ HMAC файловых токенов; в API не виден и не меняется |

Некоторые следствия:

- `file.vps_threshold_bytes` и `file.allow_lan` влияют только на новые передачи. Значения `retention.files_hours` задают `expiresAt` в момент создания передачи; уже созданные передачи сохраняют прежний срок.
- `retention.commands_days` одновременно управляет очисткой завершённых групп команд и удалением строк `file_transfers` в терминальных статусах старше cutoff. Это не то же самое, что физическое удаление VPS-файлов по `retention.files_hours`.
- `retention.files_hours` не отключается (минимум 1 час).

## 5. Фоновое обслуживание и retention

`MaintenanceWorker` запускается вместе с хостом. Цикл — примерно раз в секунду:

- `SweepAsync`: heartbeat-таймауты ПК, истечение команд, истечение аренд, пересчёт политик (не чаще раза в секунду);
- retention — в первом цикле и далее раз в час;
- проверка бэкапа — в первом цикле и далее раз в час.

`POST /api/v1/maintenance/retention` (admin) запускает retention вручную и возвращает `{cleanedFiles, retention:{policyRevisions, commandBatches, commands, events, diagnostics, audit, fileTransfers}}`.

Что делает `RunRetentionAsync` (now = текущее время сервера):

| Настройка | Действие |
| --- | --- |
| `retention.files_hours` | передача с `expiresAt <= now` и статусом не `expired`/`failed`/`cancelled`: VPS-файл удаляется, статус → `expired`, `error="EXPIRED"`; публикуется `file.expired {count}`. Работает всегда, в т. ч. при `commands_days=0`. |
| `retention.policy_history_days` | удаляются `policy_revisions` старше cutoff, кроме текущей ревизии политики; 0 — выключено |
| `retention.commands_days` | удаляются завершённые `command_batches` старше cutoff, у которых все команды терминальны (до 500 групп за проход), вместе с их `commands` и `command_transitions`; также удаляются `file_transfers` в статусах `completed`/`failed`/`expired`/`cancelled` с `updated_at` старше cutoff; 0 — выключено |
| `retention.events_days` | удаляются `events` и `diagnostic_events` старше cutoff; 0 — выключено |
| `retention.audit_days` | удаляются `audit_logs` старше cutoff; 0 — выключено |

Если что-то удалено, пишется аудит `maintenance.retention` от `system`.

Текущим retention **не очищаются**: `help_requests`, `inventory_snapshots`, `sessions`, `lease_history`, `classroom_revisions`, `registration_keys`, `workstation_modules`. Учитывайте их рост. `retention.logs_days` только сохраняется в настройках; ротацию логов настраивайте средствами journald/ОС.

## 6. Резервное копирование и восстановление БД

Копия создаётся SQLite Backup API (не копированием файла на ходу), во временный файл, затем проверяется `PRAGMA integrity_check`, после чего переименовывается в `classroom-<UTC>.db` вида `classroom-YYYYMMDDTHHmmssfffZ.db`. Хранятся последние `backup.keep` файлов; старые удаляются. Копия не включает VPS-файлы, `server.env` и сертификаты.

- Автоматически: при первом цикле `MaintenanceWorker`, если последняя копия старше `CLASSROOM_BACKUP_INTERVAL_HOURS`, и далее проверка раз в час.
- Вручную: `POST /api/v1/maintenance/backup` (admin) → `{file, path, createdAt}`.
- Копия содержит хеши паролей и токенов, журнал аудита и `core.signing_secret`; храните её как секрет и копируйте за пределы сервера.
- Не делайте `cp manager.db` на работающем сервере: в режиме WAL часть данных может быть в `manager.db-wal`. Используйте API/автоматический бэкап или остановите сервис.
- Бэкапы БД не заменяют резервное копирование конфигурации и TLS-файлов. VPS-файлы временные (по умолчанию 24 часа); для аварийного восстановления достаточно БД, конфигурации и сертификатов. Активные VPS-передачи, чьи файлы отсутствуют после восстановления, вернут `NOT_FOUND`/`CONFLICT`; их нужно создать заново.

Восстановление:

```bash
sudo systemctl stop classroom-server
# сохранить текущее состояние на случай ошибки
sudo cp -a /var/lib/classroom-server/manager.db /var/lib/classroom-server/manager.db.before-restore
# подставить нужную копию (имя файла — своё)
sudo install -o classroom -g classroom -m 640 /var/lib/classroom-server/backups/classroom-20261222T191419328Z.db \
  /var/lib/classroom-server/manager.db
# старые WAL/SHM от прежней БД не должны применяться к восстановленной
sudo rm -f /var/lib/classroom-server/manager.db-wal /var/lib/classroom-server/manager.db-shm
sudo systemctl start classroom-server
curl --cacert /etc/classroom-server/tls/classroom-server-ca.crt https://<host>:7443/readyz
```

После восстановления старой копии: сессии/токены, выпущенные позже, исчезнут; файловые токены, подписанные другим `core.signing_secret`, станут недействительны; клиенты переподключатся заново. Команды, которые на момент остановки были в `dispatched`/`delivered`/`running`, при следующем старте станут `unknown` (см. раздел 8).

## 7. Обновление и откат

Порядок обновления:

1. Снять бэкап БД штатным способом (API или автоматический) и сохранить текущий каталог `/opt/classroom-server` (или артефакт предыдущей сборки).
2. Собрать новый артефакт: `pwsh ./deploy/publish.ps1`.
3. `sudo systemctl stop classroom-server`.
4. Скопировать `artifacts/publish/.` в `/opt/classroom-server/`, сохранив владельца `root:root`; проверить права.
5. `sudo systemctl start classroom-server`, проверить `/healthz`, `/readyz`, журнал, вход и смоук.
6. Если сервис не поднялся или клиенты не работают — откат.

Откат приложения:

1. `sudo systemctl stop classroom-server`.
2. Вернуть предыдущий каталог `/opt/classroom-server` (заранее сохранённую копию).
3. Запустить сервис и проверить `/readyz`.

Откат данных: при несовместимых изменениях или порче — остановить сервис, восстановить БД из копии по разделу 6, удалить `manager.db-wal`/`manager.db-shm`, запустить. Отдельных down-миграций в коде нет; `Migrate` создаёт таблицы по baseline и заносит версии 1–5, ALTER-миграций нет. Поэтому откат схемы — только восстановлением БД; перед обновлением всегда сохраняйте копию.

Особенности рестарта:

- Все WS-соединения рвутся; клиенты должны переподключиться. Очередь `deferred`-команд и активные аренды хранятся в БД. Аренда после рестарта не снимается, а истекает по `expiresAt`; администратор может снять её принудительно.
- Команды в `dispatched`/`delivered`/`running` при старте переводятся в `unknown`; при подключении ПК получает `command.query` для сверки. Автоматического повтора нет; `unknown` истекает в `timed_out`, повтор — только вручную.
- Политики пересчитываются фоновым sweep; при `client.hello` ПК получает актуальные `policy.desired` с непустым `desiredHash`.
- Незавершённые ожидания `telemetry.history` живут только в памяти и после рестарта теряются.

## 8. Логи, мониторинг, диагностика

- Логи — stdout/stderr в journald: `journalctl -u classroom-server -f`, `journalctl -u classroom-server --since "1 hour ago"`. В коде нет файлового логгера и метрик Prometheus.
- `GET /healthz` — процесс отвечает; `GET /readyz` — читает настройки из БД (без авторизации). Оба доступны без токена; не публикуйте их наружу без необходимости.
- `GET /api/v1/audit` (admin) — журнал действий; `GET /api/v1/events` — сохранённые события. Для диагностики фоновых сбоев ищите `maintenance.*`, `workstation.*`, `command.*`, `file.*`.
- `systemctl status classroom-server`; после падения unit перезапускает процесс (`Restart=on-failure`). Частые рестарты обычно означают проблему TLS/env/каталогов — смотрите journal.
- `retention.logs_days` не управляет journald; настройте `SystemMaxUse`/`MaxRetentionSec` для journald или внешнюю ротацию.
- В `run/` могут лежать локальные артефакты разработки; они не являются продакшн-данными и исключены `.gitignore`.

## 9. Безопасность и ограничения

- Не публикуйте HTTP-режим (`CLASSROOM_TLS_MODE=http`/`CLASSROOM_HTTP_INSECURE=1`). Он предназначен для локальной отладки. `CLASSROOM_BIND=0.0.0.0` по умолчанию открывает порт на всех интерфейсах — ограничьте firewall или привяжите к нужному IP.
- `/etc/classroom-server/server.env` содержит bootstrap-секрет (до первого входа) — держите файл `600`, не коммитьте. Bootstrap-секрет удалите из env после создания администратора.
- `GET /api/v1/settings` не возвращает `core.signing_secret`, но администратор видит остальные настройки, аудит и может создавать бэкапы. Ограничьте число администраторов.
- Файловые токены (`Authorization: File`) не привязаны к пользователю/ПК: любой, кто получил токен, может использовать его до срока. Передавайте только по TLS, не логируйте query/заголовки, не пересылайте токены третьим лицам. HMAC-ключ — `core.signing_secret` в БД.
- Rate limit: `login` и `refresh` — отдельная политика `login`, 20 запросов/мин на IP; `enroll` — отдельная политика `enroll`, 200 запросов/мин на IP. Обе — фиксированное окно, ключ — `RemoteIpAddress` (или `unknown`). За обратным прокси все клиенты могут попасть в один ключ: `UseForwardedHeaders` не подключён. Это не замена WAF/прокси-лимитам. WS-лимит — 300 сообщений за окно ~1 с на соединение.
- CORS не настроен. Браузерный WS не умеет передавать `Authorization`, а сервер не принимает токен в query. Встроенная панель `/ui` работает через REST и не использует браузерный WSS; `docs/ui-preview.html` остаётся статическим макетом.
- `UseForwardedHeaders` не подключён: за прокси IP в аудите будет адресом прокси, а схема — локальной. Прямая работа Kestrel предпочтительна.
- Один экземпляр на БД. Не запускайте два процесса на один `CLASSROOM_DB`: состояние WS, ожиданий телеметрии и кэш соединений находятся в памяти.
- В поставке есть веб-панель `/ui`, но нет Windows-службы, контейнеров и внешнего агента ПК; смоук-клиент — не полноценный агент.
