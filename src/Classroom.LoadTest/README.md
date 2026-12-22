# Classroom.LoadTest

Отдельный консольный нагрузочный клиент для Classroom Server (.NET 10). Поднимает N WSS-агентов ПК (по умолчанию 100), проходит полный путь регистрации и одной immediate-команды `test.ping`, печатает метрики и штатно закрывает сокеты. Зависимость только от `Classroom.Contracts`; код Host/Core не используется.

## Сборка

```powershell
dotnet build src/Classroom.LoadTest/Classroom.LoadTest.csproj
```

Проект собирается самостоятельно; решение для сборки не требуется.

## Запуск

```powershell
# HTTPS с проверкой цепочки от CA (как в Classroom.TestClient)
dotnet run --project src/Classroom.LoadTest -- --url https://classroom.example:7443 --user admin --password '<пароль>' --ca deploy/certs/classroom-server-ca.crt

# HTTP dev-контур, 100 агентов
dotnet run --project src/Classroom.LoadTest -- --url http://127.0.0.1:7443 --user admin --password '<пароль>' --count 100

# Пароль из окружения (не попадает в историю команд); --insecure — не проверять сертификат
$env:CLASSROOM_TEST_PASSWORD = Read-Host 'Пароль admin'
dotnet run --project src/Classroom.LoadTest -- --url https://classroom.example:7443 --insecure --count 100 --report loadtest-report.json
```

Пароль: `--password` или переменная `CLASSROOM_TEST_PASSWORD`. `--insecure` и `--ca` взаимоисключающи по смыслу; при обоих используется `--insecure`. Для HTTPS нужен `--ca` (PEM) либо `--insecure`.

## Параметры

| Параметр | По умолчанию | Назначение |
| --- | --- | --- |
| `--url URL` | `http://127.0.0.1:7443` | Базовый URL сервера (`http://` или `https://`); WS — `<scheme>://host:port/ws` |
| `--user NAME` | `admin` | Администратор для login |
| `--password VALUE` | — | Пароль; альтернатива — `CLASSROOM_TEST_PASSWORD` |
| `--count N` | `100` | Число агентов ПК, 1..500 |
| `--room-name NAME` | `Нагрузка <suffix>` | Название создаваемой аудитории |
| `--insecure` | выкл. | Не проверять TLS-сертификат |
| `--ca PATH` | — | Проверять TLS-цепочку от указанного CA (PEM) |
| `--enroll-concurrency N` | `20` | Параллельных enroll-запросов |
| `--connect-concurrency N` | `20` | Параллельных WS-подключений |
| `--hold-seconds S` | `11` | Держать сокеты до команды; пауза не меньше интервала heartbeat + 0.5 с; `0` — не держать |
| `--wait-seconds S` | `90` | Ожидание терминального статуса batch, 5..900 |
| `--command-ttl-seconds S` | `60` | TTL immediate-команды |
| `--report PATH` | — | Записать JSON-отчёт в файл |
| `-h`, `--help` | — | Справка |

## Сценарий

1. `POST /api/v1/auth/login` → Bearer-токен администратора.
2. `POST /api/v1/classrooms` → новая аудитория (пустой layout).
3. `POST /api/v1/registration-keys` → `ttlSeconds=3600`, `maxUses=count`.
4. Параллельно (ограниченно `--enroll-concurrency`): `POST /api/v1/workstations/enroll` с `modules: [{module:"test", version:"1.0"}]` → `workstationId`, `credential`, `registrationStatus=active`.
5. Сразу после enroll агент открывает `ClientWebSocket` на `/ws` с `Authorization: Bearer <credential>`, обрабатывает `hello` → шлёт `client.hello` (clientVersion `1.0.0`, modules `test/1.0`) → ждёт `ready`. Интервал heartbeat берётся из `hello.heartbeatIntervalMs` (по умолчанию 10 000 мс) и отправляется начиная с `ready`.
6. Сокеты держатся `--hold-seconds` (по умолчанию 11 с, чтобы каждый агент успел отправить ≥1 heartbeat); `0` — без паузы.
7. Одна команда: `mode=immediate`, `module=test`, `action=ping`, `targets.workstationIds` = все `workstationId`, `ttlSeconds`, одноразовый `idempotencyKey`.
8. На каждый `command.dispatch` агент отправляет `command.ack` → `command.progress {progress:50}` → `command.result {status:"succeeded", result:{ok:true, echo:"ping", workstationId, agent}}`.
9. Клиент опрашивает `GET /api/v1/batches/{id}` каждые 200 мс до терминального статуса (не дольше `--wait-seconds`).
10. Штатное закрытие: `CloseOutputAsync(NormalClosure, "done")`, ожидание ответного close от сервера (до 5 с на агента), затем `Dispose`. `closedGracefully` — число подтверждённых close-хендшейков.

## Результат

В конце печатаются сводка, `RESULT: PASS|FAIL`, строка `RESULT_JSON: {...}`; с `--report` тот же JSON пишется в файл. Коды выхода: `0` — PASS, `1` — FAIL, `2` — ошибка CLI.

| Поле JSON | Смысл |
| --- | --- |
| `startedAt`, `finishedAt`, `durationMs` | Время запуска, окончания и длительность прогона |
| `requestedAgents`, `enrolled`, `connected`, `ready` | План / зарегистрировано / WS открыто / handshake завершён |
| `heartbeatsSent`, `closedGracefully` | Отправлено heartbeat / сокетов закрыто с ответным close |
| `targeted` | Команд в созданном batch |
| `dispatched` | Агентов, получивших `command.dispatch` |
| `sent` | Отправлено `command.result` (все статусы) |
| `success` | Агентов, отправивших `command.result` со статусом `succeeded` |
| `failed` | `requestedAgents - success` (не завершились успехом, включая потерянные) |
| `dispatchToSuccessMs` | Агентская задержка: получение `command.dispatch` → завершение отправки `command.result`; `p50`/`p95` — nearest-rank, `min`/`max`/`samples` |
| `serverIssuedToCompletedMs` | Справочно: `completedAt - issuedAt` успешных команд из batch (включает очередь/диспетчеризацию/запись в БД) |
| `server` | `batchStatus`, `targeted`, `succeeded`, `failed`, `pending` по командам из batch |
| `rateLimitRetries` | Число повторов после HTTP 429 |
| `exceptions` | Отсортированный список ошибок (агент/этап/сообщение); пустой — ошибок нет |

`ok: true` (PASS) только если `enrolled = connected = ready = targeted = dispatched = sent = success = closedGracefully = count`, `failed = 0`, `server.batchStatus = "succeeded"`, `server.succeeded = count`, нет `exceptions`, а при `--hold-seconds > 0` ещё и `heartbeatsSent >= count`.

## HTTP 429 и время 100 агентов

`enroll` ограничен политикой `enroll`: **200 запросов в минуту на IP**. `login` и `refresh` — по 20 в минуту на IP. При 100 агентах и `--enroll-concurrency 20` регистрация должна уложиться в минуту. При 429 клиент повторяет запрос после `Retry-After`, а без заголовка — с backoff 1→2→4→8→15 с. Прогресс печатается каждые 10 с (`progress: enrolled=… connected=… ready=… 429retries=…`). Для быстрого прогона без heartbeat: `--hold-seconds 0` и/или меньший `--count`.

## Ограничения

- Один сценарий: один batch и одна команда `test.ping`; успех требует `succeeded` от всех агентов. Негативные исходы (`failed`-результаты, offline-цели, cancel/retry, `unknown`/reconcile, `command.query`), переподключение, файлы, политики и телеметрия не проверяются.
- Создаются реальные записи в БД сервера (аудитория, ключ, ПК, команда, события/аудит); очистка не выполняется. Нужен пользователь с ролью admin.
- Нет переподключения: обрыв/таймаут сокета → `exceptions` и FAIL; зависшие команды ждутся до `--wait-seconds` или TTL.
- `--hold-seconds 0` отключает гарантию heartbeat (heartbeat может не успеть отправиться); при `> 0` пауза не меньше интервала heartbeat + 0.5 с.
- `p50`/`p95` — nearest-rank по одному прогону без прогрева; это не статистически строгий бенчмарк. Агентская задержка включает только клиентскую часть (получение dispatch → отправка result), серверная — справочно.
- TLS-флаги повторяют `Classroom.TestClient` (та же проверка цепочки от CA, имя проверяется). `--url` — базовый URL без пути/query; `/ws` добавляется как в TestClient.
- `--count` ограничен 500 (дефолт `command.max_batch_targets`); при другой серверной настройке лимит нужно учесть.
