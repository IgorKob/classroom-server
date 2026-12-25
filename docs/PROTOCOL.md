# Протокол Classroom Server 1.0

Описание сверено с `src/Classroom.Contracts/Protocol.cs`, `src/Classroom.Core`, `src/Classroom.Host` и `Program.cs` на 22.12.2026. Версия протокола — `1.0`.

В примерах идентификаторы сокращены, времена условны. Реальные идентификаторы сущностей — UUIDv7 в виде строки; идентификаторы событий и аудита — целые числа SQLite.

## 1. Общие правила

### 1.1 Транспорт и адреса

- REST: `/api/v1/...`, JSON в UTF-8, `Content-Type: application/json`.
- WebSocket: `GET /ws`, только текстовые кадры с JSON-конвертом. Бинарные кадры запрещены.
- Служебные: `GET /`, `GET /healthz`, `GET /readyz`.
- TLS включён по умолчанию. В dev-режиме (`CLASSROOM_TLS_MODE=http` или `CLASSROOM_HTTP_INSECURE=1`) используется `ws://`/`http://`. `npm`-клиентов, SDK и OpenAPI-схемы нет.

`GET /` возвращает:

```json
{"service":"classroom-core","protocolVersion":"1.0","transport":"wss","endpoint":"/ws"}
```

`transport` вычисляется из конфигурации (`ws` в dev-режиме, иначе `wss`).

### 1.2 Авторизация

| Где | Заголовок | Что передаётся |
| --- | --- | --- |
| REST `/api/v1/*` | `Authorization: Bearer <token>` | access-токен пользователя или credential ПК (`ws_...`) |
| WebSocket `/ws` | `Authorization: Bearer <token>` | access-токен пользователя или credential ПК |
| `PUT /api/v1/file-batches/{batchId}/content` | `Authorization: File <token>` | upload-токен из сообщения `file.upload` |
| `GET /api/v1/file-transfers/{id}/content` | `Authorization: File <token>` | download-токен из сообщения `file.download` |

- `Bearer` и `File` — разные схемы. `File`-токен не принимается обычными REST-маршрутами, `Bearer` не принимается content-маршрутами.
- POST `/api/v1/auth/login`, `/api/v1/auth/refresh` и `/api/v1/workstations/enroll` доступны без токена.
- ПК может с `Bearer`-credential вызвать только `GET /api/v1/auth/me`, `GET /api/v1/workstations/{свой id}` и подключиться к `/ws`. Остальные REST-маршруты требуют пользователя.
- Пользовательские access- и refresh-токены — случайные строки; в БД хранятся только их SHA-256. Access-токен живёт `CLASSROOM_SESSION_TTL_MINUTES` (по умолчанию 720 минут). Refresh вращает пару токенов; старые перестают работать. Уже открытые WS-соединения при refresh не закрываются.
- `POST /api/v1/auth/logout` отзывает сессию и закрывает WS-соединения этой сессии. Смена роли/пароля, отключение или удаление пользователя отзывают все его сессии и закрывают WS.
- Credential ПК (`ws_...`) не имеет срока действия. Он перестаёт работать после `adminStatus=disabled`, `registrationStatus` в `revoked`/`rejected`, удаления ПК или замены соединения новым; повторная регистрация создаёт новый ПК и новый credential.
- Пароли пользователей: PBKDF2-SHA512, 210 000 итераций, случайная соль 16 байт. В API пароль не возвращается.
- `Authorization` сравнивается без учёта регистра схемы (`Bearer`, `File`), значение токена — как есть, с обрезкой пробелов по краям.

### 1.3 Время, идентификаторы и JSON

- Поля времени внутри `payload` — целые миллисекунды Unix UTC (`long`).
- Поле `at` конверта — строка ISO 8601 UTC вида `2026-12-22T19:15:02.1194954+00:00`.
- `id` нового конверта — UUIDv7. Сервер сам заполняет `id` и `at` исходящих сообщений.
- `id` событий и аудита — целые автоинкременты SQLite.
- JSON-свойства — `camelCase`. Исключения на проводе перечислены в разделе 8.
- `parameters`, `layout`, `result`, `reported`, `metrics`, `data` — произвольный JSON в пределах лимитов; сервер не навязывает схему модулей и политик.
- `null` в исходящих WS-конвертах присутствует: `replyTo`, `correlationId`, `idempotencyKey` сериализуются как `null`, если не заданы.

### 1.4 Идемпотентность

- Для `POST /api/v1/commands` ключ берётся из `idempotencyKey` в теле, иначе из заголовка `Idempotency-Key`. Если ключа нет, сервер создаёт `auto-<uuid>`.
- Уникальность: пара `initiatorId + idempotencyKey` в `command_batches`. Повторный запрос с тем же ключом возвращает существующую группу в её текущем состоянии и не создаёт новых команд. Сравнения тела запроса нет.
- Максимальная длина ключа — 128 символов. Пустой ключ заменяется на `auto-...`.
- `POST /api/v1/batches/{id}/retry` принимает ключ так же: `idempotencyKey` в теле, затем `Idempotency-Key`, иначе `retry-<uuid>`.
- Поле `idempotencyKey` в WS-конверте есть, но обработчики WS его не используют.

## 2. REST `/api/v1`

### 2.1 Сводка маршрутов

Обозначения: **user** — активный пользователь (`admin` или `teacher`), **admin** — только администратор, **ПК** — credential агента. Если маршрут требует user, токен ПК получает `401 AUTH_INVALID`.

#### Служебные и аутентификация

| Метод и путь | Доступ | Назначение |
| --- | --- | --- |
| `GET /` | без токена | `service`, `protocolVersion`, `transport`, `endpoint` |
| `GET /healthz` | без токена | `{"status":"ok"}`; процесс жив |
| `GET /readyz` | без токена | читает настройки из БД; `200 {"status":"ready"}` или `503 {"status":"unavailable"}` |
| `GET /ws` | Bearer user/ПК | WebSocket upgrade |
| `POST /api/v1/auth/login` | без токена | вход; лимит `login` |
| `POST /api/v1/auth/refresh` | без токена | ротация пары токенов по `refreshToken`; лимит `login` |
| `POST /api/v1/auth/logout` | user | отзыв текущей сессии и закрытие её WS |
| `GET /api/v1/auth/me` | user или ПК | кто вызвал |

`GET /api/v1/auth/me` для пользователя: `{"kind":"user","user":{...}}`. Для ПК: `{"kind":"workstation","id":"...","name":"...","displayName":"...","workstation":{...}}`.

#### Пользователи

| Метод и путь | Доступ | Назначение |
| --- | --- | --- |
| `GET /api/v1/users` | admin | неудалённые пользователи |
| `POST /api/v1/users` | admin | создать пользователя |
| `PATCH /api/v1/users/{id}` | admin | изменить пользователя |
| `DELETE /api/v1/users/{id}` | admin | мягкое удаление (`status=disabled`, `deletedAt`) |
| `DELETE /api/v1/users/{id}/permanent` | admin | полное удаление из БД: сессии, назначения аудиторий, ключи регистрации, команды и доставки сотрудника; нельзя удалить себя, последнего администратора и автора политик |
| `POST /api/v1/users/{id}/restore` | admin | восстановить удалённого; логин должен быть свободен |

Создание: `username` (3–64 символа: `A-Z a-z 0-9 _ . -`), `password` (8–256), `displayName` (по умолчанию `username`), `role` (`admin` или `teacher`, по умолчанию `teacher`), `classroomIds` (массив; учитывается только для teacher). `PATCH` принимает те же поля, кроме обязательности; `classroomIds` заменяет набор аудиторий. Логин уникален без учёта регистра среди неудалённых. Нельзя отключить, понизить или удалить последнего активного администратора (`409 CONFLICT`). `POST /users/{id}/restore` снимает `deletedAt`, ставит `status=active` и возвращает пользователя; если логин занят — `409 CONFLICT`.

Списки пользователей, аудиторий и ПК не показывают удалённые записи. Для `restore` нужен id удалённой записи; его можно взять из журнала аудита (`targetId` действия `*.delete`). Политики — исключение: администратор может запросить удалённые через `includeDeleted=true`.

#### Аудитории и аренда

| Метод и путь | Доступ | Назначение |
| --- | --- | --- |
| `GET /api/v1/classrooms` | user | admin — все неудалённые; teacher — назначенные |
| `POST /api/v1/classrooms` | admin | создать |
| `GET /api/v1/classrooms/{id}` | user | одна аудитория с проверкой доступа |
| `PATCH /api/v1/classrooms/{id}` | admin | изменить |
| `DELETE /api/v1/classrooms/{id}` | admin | мягкое удаление; аренды освобождаются |
| `DELETE /api/v1/classrooms/{id}/permanent` | admin | полное удаление из БД: аудитория, схема, ревизии, ключи, аренда, назначения и все ПК аудитории с их командами, доставками, телеметрией и сессиями |
| `POST /api/v1/classrooms/{id}/restore` | admin | снять мягкое удаление; только для удалённой аудитории |
| `GET /api/v1/classrooms/{id}/lease` | user | аренда или `{"active":false}` |
| `POST /api/v1/classrooms/{id}/lease` | teacher | взять/перевзять аренду: `{ttlSeconds?}` |
| `POST /api/v1/classrooms/{id}/lease/renew` | teacher | продлить свою аренду: `{ttlSeconds?}` |
| `DELETE /api/v1/classrooms/{id}/lease` | user | admin — любую; teacher — свою |
| `POST /api/v1/classrooms/{id}/lease/force-release` | admin | принудительно снять |

Аудитория: `id, name, number, width, height, layout, createdAt, updatedAt, deletedAt, version`. `name` до 128, `number` до 32; `width`/`height` по умолчанию 1200/800, диапазон 100–10000; `layout` — JSON-объект (по умолчанию `{}`), исходная строка до 2 000 000 символов. `PATCH` меняет переданные поля; структура `layout` не проверяется. `DELETE` освобождает аренды и публикует `classroom.deleted`; `restore` возвращает аудиторию, не восстанавливая аренды.

Аренда: `ttlSeconds` по умолчанию `CLASSROOM_LEASE_SECONDS` (300), ограничен 30–3600. Занятая чужая аренда — `409 LEASE_BUSY`. Активную аренду может взять только `teacher`; администратор не берёт аренду, но может выпустить команды, назначить политику и снять аренду. Пока аренда активна, другой преподаватель не может взять её; истечение обрабатывается фоновым sweep. Ответ аренды: `{active:true, classroomId, holderId, acquiredAt, renewedAt, expiresAt}`. После отключения последнего WS-соединения преподавателя его аренды освобождаются.

#### Регистрация и ПК

| Метод и путь | Доступ | Назначение |
| --- | --- | --- |
| `GET /api/v1/registration-keys` | admin | список ключей без секретной части |
| `POST /api/v1/registration-keys` | admin | выпустить ключ |
| `POST /api/v1/workstations/enroll` | без токена; лимит `enroll` | зарегистрировать ПК |
| `GET /api/v1/workstations` | user | admin — все неудалённые; teacher — ПК своих аудиторий |
| `GET /api/v1/workstations/unassigned` | admin или teacher | только `pending` ПК с `classroomId=null`, без credential |
| `GET /api/v1/workstations/{id}` | user или сам ПК | `{workstation, modules, lease}` |
| `POST /api/v1/workstations/{id}/claim` | admin или teacher | `{classroomId}`; принять pending ПК в активную аудиторию |
| `POST /api/v1/workstations/register-lan` | admin или teacher | `{classroomId, ipAddress, hostname?, macAddress?, workstationId?}`; сохранить LAN-ПК в аудитории или перенести существующий |
| `POST /api/v1/workstations/{id}/approve` | admin | pending → active; `{classroomId?}` |
| `PATCH /api/v1/workstations/{id}` | admin | `registrationStatus`, `adminStatus`, `classroomId`, `displayName` |
| `DELETE /api/v1/workstations/{id}` | admin | мягкое удаление и отзыв |
| `POST /api/v1/workstations/{id}/restore` | admin | вернуть удалённый ПК в `pending` |
| `GET /api/v1/workstations/{id}/policies` | user | состояния политик ПК |

`POST /api/v1/registration-keys`: `{classroomId, ttlSeconds?, maxUses?}`. `ttlSeconds` 60–2 592 000 (по умолчанию 3600), `maxUses` 1–10 000 (по умолчанию 1). Ответ: `{id, key, classroomId, expiresAt, maxUses}`, где `key` — `rk_...`; открытый ключ возвращается только здесь. Отдельного отзыва ключа нет: ключ перестаёт действовать по `expiresAt` или исчерпанию `maxUses`.

ПК в ответах: `id, name, displayName, classroomId, registrationStatus, adminStatus, availability, clientVersion, osInfo, ipAddress, registeredAt, lastSeenAt, registrationMethod, deletedAt`.

- `registrationStatus`: `pending`, `active`, `rejected`, `revoked`. `adminStatus`: `active`, `disabled`.
- `registrationMethod`: `key` (ключ регистрации) или `admin_approval` (без ключа).
- `availability`: `online`, `offline`, `unresponsive`. При старте сервера активные ПК сбрасываются в `offline`. ПК в `unresponsive` — соединение с ним снято по таймауту heartbeat.
- `GET /api/v1/workstations/{id}` дополнительно возвращает `modules`: `[{module, version, capabilities, reportedAt}]`, и `lease` (текущая аренда аудитории ПК или `null`).
- `PATCH`: допустимые `registrationStatus` — `pending|active|rejected|revoked`, `adminStatus` — `active|disabled`. При `revoked`/`rejected` или `adminStatus=disabled` текущее WS-соединение ПК закрывается. При переводе в `active` ПК получает `workstation.status`.
- `DELETE` выставляет `deletedAt` и `registrationStatus=revoked`, закрывает соединение. `POST /restore` снимает `deletedAt`, ставит `registrationStatus=pending` (ПК нужно одобрить заново), сохраняет `adminStatus` и `classroomId`, публикует `workstation.restored` и возвращает объект ПК. Credential при этом не меняется.

`POST /api/v1/workstations/{id}/claim`: преподаватель может принять ПК только в аудиторию из своих `classroomIds` (иначе `403`), администратор — в любую неудалённую. Несуществующая аудитория/ПК — `404`; уже активный, удалённый или отключённый ПК — `409 CONFLICT`. Атомарный переход `pending → active` выставляет `classroomId`, `UpdatedAt`, пишет аудит `workstation.claim`, публикует `workstation.approved` и отправляет подключённому агенту `enrollment.approved`. `GET /unassigned` никогда не раскрывает credential/tokenHash.

`POST /api/v1/workstations/register-lan`: принимает IPv4-адрес и `classroomId`; преподаватель — только в свою аудиторию, администратор — в любую. Если найден `pending`-ПК с тем же `ipAddress` или переданным `workstationId`, он принимается штатным `claim` (без создания дубля). Если активный ПК уже в этой аудитории — возвращается он же; активный ПК из другой аудитории переносится только при наличии доступа к обеим (администратор — всегда), аудит `workstation.lan.move`. Если записи нет, создаётся активный ПК `registrationMethod="lan"` с `tokenHash=null`, `ipAddress`, именем из `hostname`/`ПК <ip>`, аудит `workstation.lan.register`; credential не выдаётся. Повторный вызов идемпотентен по IP. `VALIDATION_ERROR` (400) — некорректный IPv4, `403` — чужая аудитория или чужой активный ПК.

Sweep раз в 5 секунд объединяет ручную LAN-заглушку (`registrationMethod="lan"`) с активным агентом в той же аудитории при совпадении имени или IP: ссылки на ПК в объектах схемы и группах переводятся с id заглушки на id агента (при наличии обоих размещений удаляется заглушка; пустые группы удаляются), revision сохраняется от активного администратора, заглушка получает `registrationStatus="revoked"` и `deletedAt`, аудит `workstation.lan.merge` и `classroom.layout.reconcile`, события `workstation.deleted`/`workstation.approved`. Если схема изменена параллельно и revision не сохранилась, объединение повторяется на следующем sweep.

#### Команды и группы

| Метод и путь | Доступ | Назначение |
| --- | --- | --- |
| `POST /api/v1/commands` | admin или teacher | создать группу и команды, запустить доставку |
| `GET /api/v1/commands` | user | список; `workstationId`, `status`, `batchId`, `limit` (по умолчанию 200, 1–500) |
| `GET /api/v1/commands/{id}` | user | одна команда |
| `POST /api/v1/commands/{id}/cancel` | инициатор или admin | отмена команды |
| `GET /api/v1/batches` | user | admin — все, остальные — только свои; `limit` (по умолчанию 100, 1–500) |
| `GET /api/v1/batches/{id}` | user | группа с массивом `commands` |
| `POST /api/v1/batches/{id}/cancel` | инициатор или admin | отменить все нетерминальные команды; `{batchId, cancelled, errors}` |
| `POST /api/v1/batches/{id}/retry` | инициатор или admin | новая группа по выбранным неуспешным командам |

Правила видимости: admin видит всё. Инициатор видит свои группы и команды. Преподаватель дополнительно видит группу/команду, если в ней есть команда для ПК из его аудиторий. `GET /commands` без `batchId` и `workstationId` у не-администратора возвращает только команды, где он инициатор; с `batchId` или `workstationId` добавляется доступ преподавателя по аудиториям. `GET /batches` у не-администратора всегда ограничен его инициативой, но `GET /batches/{id}` доступен преподавателю по правилу выше.

Терминальные и оболочечные команды доступны только администратору. Признак: корневой сегмент `module` — `terminal`, `shell`, `console`, `cmd`, `powershell`, `pwsh`, `bash` или `sh` (например, `terminal`, `cmd.exe`, `terminal.shell`), либо `action` содержит `terminal`. Для не-администратора `POST /api/v1/commands` и `POST /api/v1/batches/{id}/retry` с такой командой возвращают `403 FORBIDDEN`; для администратора параметры по-прежнему хешируются в аудит (`parametersSha256`, `parametersLength`).

`POST /api/v1/commands` — поля:

| Поле | Обязательно | Описание |
| --- | --- | --- |
| `module`, `action` | да | `^[A-Za-z0-9_.-]{1,96}$` |
| `mode` | нет | `immediate` (по умолчанию) или `deferred` |
| `parameters` | нет | JSON-объект, по умолчанию `{}`; canonical JSON до 65 536 символов |
| `targets` | нет | объект: `workstationIds[]`, `classroomIds[]`, `allAllowed` (bool). Если `targets` нет, берётся всё тело; `workstationIds`/`classroomIds` на верхнем уровне тоже принимаются |
| `ttlSeconds` | нет | 1–2 592 000; по умолчанию `command.default_ttl_seconds` (300) |
| `idempotencyKey` | нет | до 128 символов; иначе `Idempotency-Key`; иначе `auto-...` |

`classroomIds` и `allAllowed` разворачиваются только в активные ПК (`registrationStatus=active`, `adminStatus=active`) в доступных инициатору аудиториях. Явно указанные `workstationIds` принимаются и для неактивных/отключённых ПК, если ПК существует и доступен инициатору; такие команды сразу получают ошибку. `allAllowed=true` у teacher ограничен его аудиториями, у admin — все активные ПК.

Предварительные проверки для каждого получателя (в этом порядке): `TARGET_INACTIVE` → `TARGET_DISABLED` → для `immediate` `TARGET_OFFLINE` (нет активного WS-соединения или `availability=unresponsive`) → `MODULE_UNAVAILABLE` (если у ПК зарегистрированы модули и ни один не равен `module` точно). Такая команда создаётся сразу в `failed` с `completedAt=now`. Если `targets` не дал ни одного ПК — `NO_TARGETS`. Число получателей — не больше `command.max_batch_targets` (по умолчанию 500, диапазон настройки 1–10 000).

Ограничения отложенных команд (`mode=deferred`):
- запрещены, если `module` содержит `screenshot` или `process`; `action` содержит `screenshot` или начинается с `process`; либо строка `module.action` содержит `screen.capture` или `process.list` — `409 DEFERRED_NOT_ALLOWED`;
- управление питанием (`module=power` или `action` из `shutdown`, `reboot`, `poweroff`, `restart`, `power.off`, `power.reboot`) при `command.power_deferral_allowed=false` (по умолчанию) — `409 DEFERRED_NOT_ALLOWED`.

Аренда: не-администратор для не-read-only действия обязан держать активную аренду каждой аудитории, к которой относятся получатели; иначе `400 LEASE_REQUIRED`. Read-only действия: `ping`, `status`, `screenshot`, `screen.capture`, `getprocesses`, `process.list`, `processes.list`, `processes`, `getprocess`, `inventory.get`, а также действия, начинающиеся с `get.` или заканчивающиеся `.get`/`.list` (без учёта регистра).

Форма ответа `POST /api/v1/commands` и `GET /api/v1/batches/{id}` — группа:

```json
{
  "id": "b_7c41",
  "initiatorId": "u_admin",
  "kind": "command",
  "mode": "immediate",
  "status": "running",
  "createdAt": 1797966902113,
  "expiresAt": 1797966962113,
  "completedAt": null,
  "targets": {
    "requestedWorkstationIds": ["ws_204_01"],
    "requestedClassroomIds": [],
    "allAllowed": false,
    "resolvedWorkstationIds": ["ws_204_01"]
  },
  "idempotencyKey": "ping-204-20261222-1938",
  "commands": [
    {
      "id": "c_01", "batchId": "b_7c41", "workstationId": "ws_204_01",
      "module": "test", "action": "ping", "parameters": {"message": "hello"},
      "mode": "immediate", "status": "dispatched", "progress": 0,
      "issuedAt": 1797966902113, "expiresAt": 1797966962113,
      "deliveredAt": null, "acknowledgedAt": null, "startedAt": null, "completedAt": null,
      "result": null, "error": null, "retryOf": null, "attempt": 1,
      "updatedAt": 1797966902116, "cancelRequested": false
    }
  ]
}
```

`error` — `null` или `{code, message}`. `result` — `null` или произвольный JSON из `command.result`. `batch.status` в ответе может быть уже `running`/`partial`/`failed`: доставка идёт до возврата ответа.

Отмена:
- `queued` отменяется сразу: `status=cancelled`, `completedAt=now`; возвращается команда.
- нетерминальная не `queued`: если ПК онлайн, ему уходит `command.cancel`, `cancelRequested=true`, статус не меняется; если офлайн — `409 TARGET_OFFLINE`. Повторная отмена при `cancelRequested=true` возвращает команду без новой отправки.
- `POST /batches/{id}/cancel` проходит по нетерминальным командам, вызывает отмену каждую, считает успешные вызовы в `cancelled` и собирает ошибки в `errors: [{commandId, code, message}]`. Для не-`queued` онлайн-команд это означает запрос отмены, а не немедленный `cancelled`.
- Терминальные статусы: `succeeded`, `failed`, `timed_out`, `cancelled`, `expired`. Отмена терминальной — `409 CONFLICT`.

Повтор `POST /batches/{id}/retry`: тело необязательно; `{commandIds?, workstationIds?, ttlSeconds?, idempotencyKey?}`. Без фильтров выбираются команды исходной группы в статусах `failed`, `timed_out`, `cancelled`, `expired`, `unknown`; `succeeded` не выбирается никогда. С `commandIds`/`workstationIds` выбираются совпавшие команды, кроме `succeeded`; неизвестные `commandIds` — `VALIDATION_ERROR`; пустой выбор — `NO_RETRYABLE_COMMANDS`. Новая группа копирует `module`, `action`, `parameters`, `mode` первой выбранной команды; получатели — выбранные ПК (по одному на ПК); `ttlSeconds` — из тела или настройка. Новым командам проставляются `retryOf` (id исходной команды) и `attempt = attempt + 1`. Возвращается новая группа; исходная не меняется.

#### Политики и назначения

| Метод и путь | Доступ | Назначение |
| --- | --- | --- |
| `GET /api/v1/policies?includeDeleted=true` | user | список неудалённых; `includeDeleted=true` учитывается только для admin |
| `POST /api/v1/policies` | admin | создать политику и ревизию 1 |
| `GET /api/v1/policies/{id}` | user | `{policy, revisions}` |
| `PATCH /api/v1/policies/{id}` | admin | имя, описание и/или новые `parameters` + `schemaVersion` |
| `DELETE /api/v1/policies/{id}` | admin | мягкое удаление и пересчёт состояний |
| `POST /api/v1/policies/{id}/restore` | admin | снять мягкое удаление и пересчитать состояния |
| `GET /api/v1/policies/{id}/assignments` | user | назначения политики, включая отозванные |
| `POST /api/v1/policies/{id}/assignments` | admin или teacher | `{targetType, targetId, priority?, validFrom?, expiresAt?}` |
| `GET /api/v1/assignments?policyId=` | user | назначения; teacher — по своим аудиториям |
| `DELETE /api/v1/assignments/{id}` | admin или teacher | отзыв назначения |

Политика: `id, type, name, description, authorId, currentRevision, schemaVersion, parameters, sha256, createdAt, updatedAt, deletedAt, version`. `type` — до 64 символов, менять его нельзя; `name` — до 128; `description` — до 2000; `schemaVersion` — целое ≥ 1 (по умолчанию 1); `parameters` — JSON-объект, canonical JSON до 262 144 символов. `sha256` — SHA-256 (hex, нижний регистр) от канонизированного JSON `parameters`. Канонизация сортирует ключи объектов рекурсивно по ordinal и убирает пробелы; порядок элементов массивов сохраняется. `PATCH` с полем `parameters` создаёт новую ревизию (`currentRevision + 1`), даже если значения не изменились; без `parameters` ревизия не меняется. `GET /policies/{id}` возвращает ревизии: `id, revision, schemaVersion, parameters, sha256, createdBy, createdAt`. `restore` снимает `deletedAt` и запускает пересчёт: назначения восстановленной политики снова участвуют в выборе желаемого состояния.

Назначение: `targetType` — `workstation` или `classroom`; `targetId` — id ПК или аудитории; `priority` — −1000…1000, по умолчанию 0; `validFrom`/`expiresAt` — epoch ms. `expiresAt` должен быть в будущем; если заданы оба, `validFrom < expiresAt`. Teacher может назначать только на свою аудиторию (`classroom`) и только при активной аренде этой аудитории; admin — на любые цели. Отзыв назначения teacher — также только своя аудитория и при аренде.

Выбор желаемого состояния (`RecomputePoliciesAsync`):
1. Берутся неотозванные назначения неудалённых политик, у которых `validFrom` пуст или ≤ now и `expiresAt` пуст или > now.
2. Для ПК и типа политики сначала выбираются назначения с максимальной специфичностью: `workstation` важнее `classroom`.
3. Среди них — максимальный `priority`.
4. Если у лидеров разный `sha256` параметров — состояние `conflict`; если одинаковый — выбирается первая по порядку (`created_at`, `id`) и состояние `pending`.
5. Если назначений типа больше нет — состояние `unassigned` (с пустым `desiredHash`).

Пересчёт запускается после создания/изменения/удаления политик и назначений и фоновым sweep примерно раз в секунду. Изменение desired рассылается только подключённым ПК; при `client.hello` сервер повторяет `policy.desired` для состояний с непустым `desiredHash` (`pending`, `applied`, `drift`, `error`). Состояния `conflict` и `unassigned` при переподключении не повторяются.

`GET /api/v1/workstations/{id}/policies` возвращает массив:

```json
{
  "workstationId": "ws_204_01",
  "policyType": "exam-mode",
  "desired": {"allowUsb": false, "kiosk": true},
  "desiredHash": "769707e283d065f9d4a51e27350719a2fa7460627916bc45e215439f9d2c9569",
  "reported": {"allowUsb": false, "kiosk": true},
  "reportedHash": "769707e283d065f9d4a51e27350719a2fa7460627916bc45e215439f9d2c9569",
  "status": "applied",
  "error": null,
  "desiredAt": 1797966929843,
  "reportedAt": 1797966929875
}
```

`status`: `pending`, `applied`, `drift`, `error`, `conflict`, `unassigned`.

#### Файлы

| Метод и путь | Доступ | Назначение |
| --- | --- | --- |
| `GET /api/v1/file-transfers?batchId=&workstationId=` | user | список передач; teacher — только если обе стороны в его аудиториях |
| `POST /api/v1/file-transfers` | admin или teacher | создать передачи |
| `PUT /api/v1/file-batches/{batchId}/content` | `File` upload-токен | загрузить файл VPS |
| `GET /api/v1/file-transfers/{id}/content` | `File` download-токен | скачать файл VPS |

Запрос `POST /api/v1/file-transfers`:

```json
{
  "senderWorkstationId": "ws_204_01",
  "recipientWorkstationIds": ["ws_204_02"],
  "sourcePath": "C:\\Users\\Public\\sample.txt",
  "targetPath": "C:\\Temp\\sample.txt",
  "fileName": "sample.txt",
  "sizeBytes": 34,
  "sha256": "b64b72788307baaadb3c2ccbd23aa8790393de2447ed2c4ed3d53822c5ca3253",
  "transport": "vps"
}
```

- `recipientWorkstationIds` — непустой уникальный массив; отправитель не может быть получателем. Все ПК должны существовать, быть `active` и не удалёнными. Для teacher все участники должны быть в его аудиториях, и по каждой аудитории нужна аренда; admin аренду не держит. Ошибка неподходящего ПК — `TARGET_OFFLINE` (409), отсутствующего — `NOT_FOUND`.
- `sourcePath`, `targetPath` обязательны, до 2048 символов; `fileName` обязателен, до 255, без `/`, `\`, NUL, `.`/`..` и управляющих символов.
- `sizeBytes` обязателен, 0…50 GiB. `sha256` необязателен: если задан — 64 hex-символа, приводится к нижнему регистру. `transport`: `auto` (по умолчанию), `vps`, `lan`.
- `auto`: VPS, если `sizeBytes ≤ file.vps_threshold_bytes` (по умолчанию 10 MiB) и хватает квоты; иначе LAN, если `file.allow_lan=true`; если LAN выключен, но квота позволяет — VPS; иначе `NO_TRANSPORT`. `vps` без квоты — `QUOTA_EXCEEDED`; `lan` при `file.allow_lan=false` — `TRANSPORT_UNAVAILABLE`.
- Квота VPS: занято = сумма `sizeBytes` передач `transport=vps`, у которых `expiresAt>now` и статус не `expired`/`failed`/`cancelled`; лимит — `file.vps_quota_bytes` (по умолчанию 1 GiB; 0 — квота выключена).
- Срок: `expiresAt = now + max(1, retention.files_hours) × 3600000` (по умолчанию 24 часа). Срок одинаков для всех получателей одной группы.
- `transport=vps` → начальный статус `awaiting_upload`; `transport=lan` → `awaiting_lan`. Ответ: `{batchId, transport, transfers:[...]}`; передача содержит `id, batchId, senderWorkstationId, recipientWorkstationId, sourcePath, targetPath, fileName, sizeBytes, sha256, transport, status, expiresAt, bytesDone, progress, error, createdAt, updatedAt`. `progress = bytesDone*100/sizeBytes` (целое; при `sizeBytes=0` — 0). `batchId` общий для всех получателей; один `storageKey` (batchId) хранит VPS-файл.

Файловые токены:
- Токен — непрозрачная строка для клиента; внутри это base64url(`objectId|purpose|expiresAt`) + `.` + base64url(HMAC-SHA256 от этой строки ключом `core.signing_secret` из БД).
- `purpose=upload`, `objectId=batchId` — для `PUT /api/v1/file-batches/{batchId}/content`.
- `purpose=download`, `objectId=transferId` — для `GET /api/v1/file-transfers/{id}/content`.
- `expiresAt = min(now + file.token_ttl_seconds, expiresAt передачи)`; `file.token_ttl_seconds` ограничен 30–86 400 (по умолчанию 900). Токен не привязан к пользователю или ПК: кто получил токен, тот может использовать его до срока.
- Неверный формат/подпись — `401 AUTH_INVALID`; чужой объект или назначение — `403 FORBIDDEN`; истёк — `400 EXPIRED`.
- Токен передаётся ПК только по WS в `file.upload` / `file.download`. В REST-ответах и списках передач токенов нет.

Загрузка VPS `PUT /api/v1/file-batches/{batchId}/content` (`Authorization: File <upload-token>`):
- Если все передачи группы уже `ready` — `200 {batchId, alreadyUploaded:true, transfers}`.
- Иначе допустимы только статусы `awaiting_upload`/`uploading`, иначе `409 CONFLICT`.
- Если передан `Content-Length`, он должен быть равен `sizeBytes`, иначе `400 VALIDATION_ERROR`.
- Сервер считает SHA-256 по потоку. Несовпадение фактического размера — `400 SIZE_MISMATCH`; несовпадение с заявленным `sha256` — `400 HASH_MISMATCH`; ошибка записи — `400 UPLOAD_FAILED` (или исходная `VALIDATION_ERROR`/`EXPIRED`). После ошибки все VPS-передачи группы получают `failed`, их `error` — текст; публикуется `file.failed` с `{batchId, error}`. Временный файл удаляется.
- При успехе все передачи группы переводятся в `ready`, `sha256` = фактический digest (даже если в запросе был не задан), `bytesDone=sizeBytes`, `error=null`. Ответ: `{batchId, uploaded:true, sha256, sizeBytes, transfers}`. Публикуется `file.uploaded {batchId, sha256, sizeBytes}`; получателям рассылается `file.download`.
- `Content-Type` загрузки не проверяется.

Скачивание `GET /api/v1/file-transfers/{id}/content` (`Authorization: File <download-token>`):
- Допустимы статусы `ready`, `downloading`, `completed`; иначе `409 CONFLICT`; истёк срок — `400 EXPIRED`; нет файла — `404 NOT_FOUND`.
- Первый запрос при `ready` переводит передачу в `downloading`. Ответ — `200`, `Content-Type: application/octet-stream`, `Content-Length`, `Content-Disposition: attachment; filename*=UTF-8''...`, тело — файл. Аудит `file.download` пишется на каждый запрос. Повторное скачивание не запрещено.

LAN-передача не проходит через сервер: сервер только сводит стороны и проверяет прогресс/результат. Файл не хранится, `File`-токены и HTTP-маршруты контента не используются. Для LAN сервер рассылает `file.lan.offer` обеим сторонам, пока передача в `awaiting_lan` или `transferring`.

#### События, аудит, настройки, обслуживание, помощь

| Метод и путь | Доступ | Назначение |
| --- | --- | --- |
| `GET /api/v1/events` | user | сохранённые события: `afterId`, `limit` (200; 1–1000), `type`, `classroomId`; сортировка по возрастанию `id` |
| `GET /api/v1/audit` | user | журнал аудита: admin — все записи, teacher — только свои действия; фильтры `action`, `actionPrefix`, `actorId`, `result`, `targetType`, `search`, `from`, `to`, `beforeId`, `limit` (200; 1–1000); сортировка по убыванию `id` |
| `GET /api/v1/settings` | admin | все настройки, кроме `core.signing_secret` |
| `PATCH /api/v1/settings/{key}` | admin | `{value}`; допустимые ключи и диапазоны — в `docs/OPERATIONS.md` |
| `POST /api/v1/maintenance/retention` | admin | запустить retention вручную; возвращает `{cleanedFiles, retention:{...}}` |
| `POST /api/v1/maintenance/backup` | admin | создать резервную копию БД; `{file, path, createdAt}` |
| `GET /api/v1/help-requests` | user | запросы помощи; teacher — по своим аудиториям |
| `PATCH /api/v1/help-requests/{id}` | admin или teacher | `{status: accepted|completed|cancelled}` |

- `/events` отдаёт только сохранённые события. `afterId` — строго больше; для teacher события без `classroomId` и события чужих аудиторий отфильтровываются. `classroomId` в запросе teacher обязан быть доступной аудиторией.
- `/audit` отдаёт `{id, at, actorType, actorId, actorRole, action, targetType, targetId, classroomId, result, error, correlationId, ip, details}`. `result` — `success`, `failure`, `failed`, `requested` (значения зависят от действия); `details` — JSON-объект.
- Область `/audit` задаёт сервер: для teacher всегда применяется `actorType=user` и его `actorId`, переданные `actorId`/другие фильтры лишь сужают выборку. Для admin доступны все записи и необязательный фильтр `actorId`. `search` ищет подстроку в `action`, `error`, `detailsJson`, `targetId`, `actorId`, `targetType` (LIKE-спецсимволы экранируются); `from`/`to` — включительные границы в epoch ms. `actionPrefix` — до 12 префиксов действий через запятую (например, `user.,auth.`), сравниваются с начала `action`; это основа фильтра категорий в настольном клиенте. Курсорная пагинация — `beforeId` строго меньше id последней записи; `limit` — от 1 до 1000. Некорректные границы периода, пустой/слишком длинный список префиксов и слишком длинные фильтры — `400 VALIDATION_ERROR`.
- `GET /settings` не отдаёт `core.signing_secret`. `PATCH /settings/{key}` не позволяет менять этот ключ (`403 FORBIDDEN`) и неизвестные ключи (`VALIDATION_ERROR`). Тип значения: boolean для `command.power_deferral_allowed`, `file.allow_lan`; целое для остальных. Значения хранятся как JSON.
- `POST /maintenance/backup` создаёт файл `classroom-<UTC>.db`, проверяет `PRAGMA integrity_check` и удаляет старые копии по `backup.keep`.
- Помощь: `GET` возвращает `{id, workstationId, classroomId, message, status, createdAt, updatedAt, acceptedBy, acceptedAt, completedAt}`. `PATCH` меняет статус; `accepted` проставляет `acceptedBy`/`acceptedAt`, `completed` — `completedAt`; закрытый запрос (`completed`/`cancelled`) повторно не меняется (`409 CONFLICT`); teacher не может принять уже принятый другим запрос. События: `help.accepted`, `help.completed`, `help.cancelled`, `help.requested`.

### 2.2 Вход

```http
POST /api/v1/auth/login
Content-Type: application/json

{"username":"admin","password":"<пароль>"}
```

Ответ `200`:

```json
{
  "token": "<access-токен>",
  "refreshToken": "<refresh-токен>",
  "expiresAt": 1797966871571,
  "user": {
    "id": "01a29f2d-0b6d-717e-b0fa-7c1c2c775675",
    "username": "admin",
    "displayName": "Администратор",
    "role": "admin",
    "status": "active",
    "createdAt": 1797966859116,
    "updatedAt": 1797966871571,
    "lastLoginAt": 1797966871571,
    "deletedAt": null,
    "classroomIds": []
  }
}
```

`refreshToken` — отдельный секрет, не JWT. `POST /api/v1/auth/refresh` принимает `{refreshToken}` и возвращает ту же форму с новой парой. Неверные данные/истёкшая или отозванная сессия — `401 AUTH_INVALID`; неудачный вход пишется в аудит `auth.login` с `result=failure` (имя пользователя до 64 символов, IP, без пароля). Ответ `POST /api/v1/auth/logout` — `{"ok":true}`.

### 2.2.1 Студенческие профили и вход

Студенты хранятся отдельно от `users` и не дают прав преподавателя или администратора. Студенческий токен принимается только маршрутами `/api/v1/student/auth/*`; он не подходит для остальных `/api/v1/*` и WebSocket `/ws`.

| Маршрут | Доступ | Назначение |
| --- | --- | --- |
| `POST /api/v1/student/auth/register` | без токена | самостоятельная регистрация `{username,password,displayName?}` → `{token,expiresAt,student}`; лимит 5 запросов за 10 минут с IP |
| `POST /api/v1/student/auth/login` | без токена | `{username,password}` → `{token,expiresAt,student}`; действует тот же лимит `login` |
| `GET /api/v1/student/auth/me` | студент | текущий профиль `{kind:"student",student,expiresAt}` |
| `POST /api/v1/student/auth/logout` | студент | отзывает текущую студенческую сессию |
| `GET /api/v1/students` | admin | профили студентов; `activeSession` показывает наличие действующей сессии |
| `GET /api/v1/students/logins?limit=100` | admin | последние события `student.login`, включая неуспешные попытки |
| `GET /api/v1/students/activity?limit=100` | staff | последние события `student.login` и `student.logout`, включая неуспешные попытки входа |
| `POST /api/v1/students` | admin | создать профиль: `username`, `password` (8–256), `displayName` (необязательно) |
| `PATCH /api/v1/students/{id}` | admin | изменить `displayName`, `status` (`active`/`disabled`) и/или `password` |

Студенческий вход и ошибка входа пишутся в аудит как `student.login` с `actorType=student`, `actorRole=student`, `ip` и `details={username,displayName}`; пароль в аудит не попадает. Успешный вход также обновляет `lastLoginAt`. Выход пишется как `student.logout` с `result=success`, IP и `details={username,displayName,sessionId}`. При отключении профиля или смене пароля его студенческие сессии отзываются. Токен — случайная строка, в БД хранится только SHA-256; срок жизни задаёт `CLASSROOM_SESSION_TTL_MINUTES`. В веб-панели раздел «Студенты» показывает профили, активные сеансы, входы и выходы.

Самостоятельная регистрация сразу создаёт активный профиль студента и сессию, пишет аудит `student.register` и первое событие `student.login`; логин сравнивается без учёта регистра и должен быть свободен и среди студентов, и среди сотрудников. Если саморегистрация не нужна, конкретный профиль можно отключить через `PATCH /api/v1/students/{id}`. Панель `Студенты` опрашивает сервер автоматически и показывает новые профили, входы и выходы без нажатия «Обновить».

Для PrepodClient совместимый TLS JSON Lines мост отдаёт успешные студенческие события как `student.session.started` / `student.session.ended` в `events.list` и push-канале после `events.subscribe`. Полезная нагрузка: `{student_id,username,display_name,role:"student",reason}`; токен студента к мосту и маршруту `/students/activity` не подходит.

### 2.3 Регистрация ПК и подключение

С ключом регистрации:

```http
POST /api/v1/workstations/enroll
Content-Type: application/json

{
  "registrationKey": "rk_<...>",
  "name": "pc-204-01",
  "displayName": "ПК у доски",
  "classroomId": "<id>",
  "clientVersion": "1.4.0",
  "osInfo": "Windows 11 23H2",
  "modules": [
    {"module": "screen", "version": "1.2.0", "capabilities": ["screenshot"]}
  ]
}
```

Ответ `200`:

```json
{
  "workstationId": "01a29f2d-b305-775a-96fc-de50a831641d",
  "credential": "ws_<...>",
  "registrationStatus": "active",
  "classroomId": "01a29f2d-2c8a-7d21-b683-2a5d113763c9"
}
```

- С ключом `classroomId` берётся из ключа; ключ расходуется (увеличивается `uses`). Неверный/исчерпанный ключ — `409 REGISTRATION_KEY_INVALID`.
- Без `registrationKey` (или пустого) ПК создаётся в `pending`, `registrationMethod=admin_approval`, `classroomId=null`; переданный в теле `classroomId` игнорируется. Credential возвращается и для pending: ПК может подключиться к `/ws`, но до одобрения доступны только `heartbeat` и `client.hello` (иначе `ENROLLMENT_PENDING`).
- `name` обязателен, до 128; `displayName` по умолчанию `name`, до 128; `modules` — необязательный массив `{module, version, capabilities?}`; записи без непустых `module` и `version` игнорируются. `capabilities` сохраняется как переданный JSON (по умолчанию `[]`).
- Одобрение: `POST /api/v1/workstations/{id}/approve` с `{classroomId?}`; тело можно не передавать. Ответ — объект ПК; подключённый ПК получает `enrollment.approved {workstationId, classroomId, registrationStatus:"active"}`. После одобрения ПК может повторить `client.hello` и получить `ready`.
- Новое принятие преподавателем/администратором: `POST /api/v1/workstations/{id}/claim` с `{classroomId}`, только для `pending`. Успех возвращает объект ПК и также отправляет агенту `enrollment.approved`; агенту нужно повторить `client.hello`.
- Ответы `GET /api/v1/workstations` и `PATCH`/`approve` содержат объект ПК (см. 2.1), без `credential`.

### 2.4 Передача файлов

См. таблицы и правила выше. Ключевые WS-сообщения и HTTP-примеры — в 3.4.

### 2.4.1 Файлы сотрудникам через VPS

| Метод и путь | Доступ | Назначение |
| --- | --- | --- |
| `GET /api/v1/staff-directory` | admin/teacher | активные неудалённые сотрудники, кроме текущего: `{id,displayName,role}` |
| `POST /api/v1/staff-transfers` | admin/teacher | метаданные `{recipientId,fileName,sizeBytes,comment?,sha256?}`; файл ещё не загружен (`status=uploading`) |
| `PUT /api/v1/staff-transfers/{id}/content` | только отправитель | тело — файл; `Content-Length` сверяется с `sizeBytes`; сервер считает SHA-256 |
| `GET /api/v1/staff-transfers?box=inbox\|outbox` | admin/teacher | свои входящие/исходящие (не более `limit`, по умолчанию 200) |
| `GET /api/v1/staff-transfers/{id}/content` | отправитель, получатель или admin | скачать файл; первое успешное скачивание получателем ставит `downloaded` и `downloaded_at` |
| `POST /api/v1/staff-transfers/{id}/cancel` | отправитель или admin | отменить передачу до скачивания получателем; файл удаляется |

- Получатель — активный неудалённый сотрудник, не сам отправитель. Неактивный/неизвестный получатель — `404`; попытка отправить самому себе, неверный размер/имя/комментарий/SHA — `VALIDATION_ERROR`; нехватка общей квоты `file.vps_quota_bytes` — `409 QUOTA_EXCEEDED`.
- `POST` создаёт запись в состоянии `ready` без файла (наружу `status=uploading`); срок хранения — `retention.files_hours` (1–8760 часов). `PUT` проверяет отправителя, размер и необязательный `sha256`, пишет файл атомарно, сохраняет вычисленный SHA-256, аудит `staff_file.send` и рассылает `staff_transfer.updated` отправителю и получателю. Повторный `PUT` после успешной загрузки — `409 CONFLICT`.
- `state`: `ready`, `downloaded`, `expired`, `cancelled`. `status` совпадает с состоянием, кроме незавершённой загрузки: `uploading` → `ready` → `downloaded`. Содержимое доступно только после завершённого `PUT`; скачивание отправителем или администратором не меняет состояние доставки, но пишется в аудит `staff_file.download` (как и скачивание получателем).
- Поля ответа: `id, senderId, senderName, recipientId, recipientName, comment, fileName, sizeBytes, sha256, state, status, uploaded, createdAt, expiresAt, downloadedAt`. Только собственные `box`-списки; `GET .../{id}/content` для постороннего сотрудника — `403`.
- `staff_transfer.updated` — приватное WS-сообщение пользователю (без подписки по темам), отправляется обеим сторонам после загрузки, скачивания получателем, отмены и истечения. После офлайн-периода получатель видит файл в `box=inbox`.
- Sweep помечает просроченные `ready`/`downloaded` как `expired`, удаляет файл и пишет аудит `staff_file.expire`; retention удаляет строки `expired`/`cancelled`. Отмена пишет `staff_file.cancel`. Квота VPS общая с `file-transfers` и `deliveries`. При полном удалении сотрудника его передачи и файлы удаляются.

### 2.5 Политики

См. правила выше. Пример создания:

```http
POST /api/v1/policies
Authorization: Bearer <admin-token>
Content-Type: application/json

{"type":"exam-mode","name":"Exam mode","description":"","schemaVersion":1,"parameters":{"kiosk":true,"allowUsb":false}}
```

```json
{
  "id": "p_exam", "type": "exam-mode", "name": "Exam mode", "description": "",
  "authorId": "u_admin", "currentRevision": 1, "schemaVersion": 1,
  "parameters": {"allowUsb": false, "kiosk": true},
  "sha256": "769707e283d065f9d4a51e27350719a2fa7460627916bc45e215439f9d2c9569",
  "createdAt": 1797966929820, "updatedAt": 1797966929820, "deletedAt": null, "version": 1
}
```

Ответ назначения: `{id, policyId, targetType, targetId, priority, validFrom, expiresAt, createdBy, createdAt, revokedAt}`. Отзыв: `{"ok":true}`. Назначение без срока действует до отзыва; истечение по `expiresAt` или наступление `validFrom` подхватывается пересчётом.

## 3. WebSocket `/ws`

### 3.1 Подключение и конверт

`GET /ws` с `Authorization: Bearer <user access token | ws_credential>`. До upgrade:

- не WebSocket-запрос → `400 {"error":{"code":"VALIDATION_ERROR","message":"Ожидается WebSocket"}}`;
- нет/неверный Bearer → `401 {"error":{"code":"AUTH_INVALID","message":"Требуется авторизация"}}`.

После upgrade сервер сразу отправляет `hello`. Входящий и исходящий кадр — один JSON-конверт:

```json
{
  "v": "1.0",
  "type": "command.dispatch",
  "id": "01a29f2d-b367-75ce-8d4b-eae99bc9447b",
  "at": "2026-12-22T19:15:02.1194954+00:00",
  "payload": {"commandId": "c_01"},
  "replyTo": null,
  "correlationId": "c_01",
  "idempotencyKey": null
}
```

| Поле | Тип | Назначение |
| --- | --- | --- |
| `v` | string | версия; сервер принимает только `"1.0"`, иначе `UNSUPPORTED_PROTOCOL` |
| `type` | string | тип сообщения |
| `id` | string | id сообщения; клиент может не передавать — сервер использует для `replyTo` |
| `at` | string | ISO 8601 UTC |
| `payload` | object | данные сообщения; по умолчанию `{}` |
| `replyTo` | string/null | id входящего сообщения, на которое это ответ |
| `correlationId` | string/null | id корреляции; у `command.dispatch` и `command.cancel` равен id команды |
| `idempotencyKey` | string/null | зарезервировано; WS-обработчики не используют |

Сервер шлёт `hello` без `replyTo`; `hello` содержит:

```json
{
  "v": "1.0", "type": "hello", "id": "<env-id>", "at": "2026-12-22T19:14:44.9955679+00:00",
  "payload": {
    "protocolVersion": "1.0", "serverTime": 1797966884994,
    "heartbeatIntervalMs": 10000, "heartbeatTimeoutMs": 30000,
    "connectionId": "01a29f2d-7082-7b7f-8598-6e90672d61e2",
    "subjectType": "workstation", "subjectId": "ws_204_01",
    "registrationStatus": "active"
  },
  "replyTo": null, "correlationId": null, "idempotencyKey": null
}
```

Для пользователя в `payload` нет `registrationStatus`, `subjectType="user"`. `heartbeatIntervalMs` и `heartbeatTimeoutMs` — из `CLASSROOM_HEARTBEAT_MS`/`CLASSROOM_HEARTBEAT_TIMEOUT_MS` (по умолчанию 10 000/30 000). Сервер не присылает heartbeat-запросы: клиент сам шлёт `heartbeat`; Kestrel дополнительно держит WebSocket keep-alive (интервал 20 с).

Новое WS-соединение ПК с тем же credential заменяет старое: старое закрывается с причиной «Сеанс заменён новым подключением». Для пользователя допускается несколько одновременных соединений.

### 3.2 `client.hello`

Пользователь:

```json
{"v":"1.0","type":"client.hello","payload":{}}
```

Ответ — `ready`:

```json
{
  "v":"1.0","type":"ready","id":"<env-id>","at":"2026-12-22T19:15:02.1009534+00:00",
  "payload":{"serverTime":1797966902100},
  "replyTo":"<id client.hello>","correlationId":null,"idempotencyKey":null
}
```

ПК:

```json
{
  "v":"1.0","type":"client.hello",
  "payload":{
    "clientVersion":"1.4.0",
    "osInfo":"Windows 11 23H2",
    "modules":[{"module":"screen","version":"1.2.0","capabilities":["screenshot"]}]
  }
}
```

Для активного ПК сервер сохраняет `clientVersion`, `osInfo` и заменяет список модулей, отвечает `ready {serverTime, workstationId}` без `replyTo`, затем в этом порядке:

1. рассылает `command.dispatch` для `queued`-команд с `expiresAt>now`;
2. шлёт `command.query {commandId, batchId}` для команд в `dispatched`, `delivered`, `running`, `unknown` с `expiresAt>now`;
3. шлёт `policy.desired` по состояниям с непустым `desiredHash`;
4. шлёт инструкции по файлам: `file.upload` отправителю, `file.download` получателю, `file.lan.offer` обеим сторонам LAN;
5. публикует событие `workstation.modules` с `{workstationId, modules}`.

Для `pending` ПК ответ на `client.hello` — `enrollment.pending {workstationId}`; остальные типы, кроме `heartbeat`, дают `ENROLLMENT_PENDING`. Неактивный/заблокированный ПК не допускается к WS (`FORBIDDEN`).

### 3.3 Команды по WebSocket

После `POST /api/v1/commands` (пример из 2.1) подключённый ПК получает:

```json
{
  "v":"1.0","type":"command.dispatch","id":"<env-id>","at":"2026-12-22T19:15:02.1194954+00:00",
  "payload":{
    "commandId":"c_01","batchId":"b_7c41","mode":"immediate",
    "module":"test","action":"ping","parameters":{"message":"hello"},
    "issuedAt":1797966902113,"expiresAt":1797966962113,
    "retryOf":null,"attempt":1
  },
  "replyTo":null,"correlationId":"c_01","idempotencyKey":null
}
```

1. Подтверждение получения:

```json
{"v":"1.0","type":"command.ack","payload":{"commandId":"c_01"}}
```

Ответ `command.acknowledged`: `{commandId, status}`. Для `queued`/`dispatched` статус становится `delivered`, `acknowledgedAt`/`deliveredAt` проставляются. Для `running`, `delivered`, `unknown` и терминальных статус не меняется; ответ всё равно приходит.

2. Прогресс:

```json
{"v":"1.0","type":"command.progress","payload":{"commandId":"c_01","progress":50}}
```

Ответ `command.progress.ack`: `{commandId, progress}`. `progress` обязателен, целое 0–100. Статусы `queued`, `dispatched`, `delivered`, `unknown` переводятся в `running`; `startedAt` проставляется при первом прогрессе. Для терминальной команды прогресс игнорируется без ответа.

3. Результат:

```json
{"v":"1.0","type":"command.result","payload":{"commandId":"c_01","status":"succeeded","result":{"ok":true}}}
```

Ответ `command.result.ack`: `{commandId, status}`. Допустимые `status`: `succeeded`, `failed`, `cancelled`.

- `succeeded`: `progress=100`.
- `failed`: `errorCode` (по умолчанию `CLIENT_ERROR`) и `errorMessage` (по умолчанию «Ошибка выполнения на клиенте»); поля берутся из `payload.errorCode`/`payload.errorMessage`.
- `cancelled`: `error` очищается.
- `result` — любой JSON; при `result:null` сохраняется `null`; если поле отсутствует — прежнее значение (обычно `null`).
- Повтор с тем же терминальным статусом идемпотентен: ack с `duplicate:true`; другой терминальный статус — `409 CONFLICT` по WS как `error`.
- `completedAt=now`, `cancelRequested=false`; публикуется событие `command.completed`, инициатору уходят `command.updated` и (при смене) `batch.updated`.

Инициатору (если он подключён) на каждое изменение статуса приходит `command.updated`:

```json
{
  "v":"1.0","type":"command.updated","id":"<env-id>","at":"2026-12-22T19:15:02.1318980+00:00",
  "payload":{
    "command":{"id":"c_01","status":"delivered","progress":0,"deliveredAt":1797966902128,"acknowledgedAt":1797966902128,"startedAt":null,"completedAt":null,"result":null,"error":null,"cancelRequested":false,"attempt":1,"retryOf":null,"updatedAt":1797966902128},
    "batchStatus":"running","batchCompletedAt":null
  },
  "replyTo":null,"correlationId":null,"idempotencyKey":null
}
```

В примере объект `command` сокращён; на проводе он содержит все поля команды из 2.1. При смене статуса группы инициатору приходит `batch.updated {batchId, status, completedAt}`. Эти сообщения доставляются независимо от подписок на события.

Ситуации без результата:
- `command.unknown {commandId}` — ПК не может подтвердить исход. Сервер ставит `unknown`, `error={code:"UNKNOWN_OUTCOME", message:"Клиент не подтвердил результат; автоматический повтор запрещён"}`; ответа нет. `unknown` не терминальный; по истечении `expiresAt` команда станет `timed_out` с `TIMEOUT_UNKNOWN`, если результат так и не пришёл. Автоповтора нет — только ручной retry группы.
- `command.query {commandId, batchId}` от сервера — запрос сверки после переподключения. ПК отвечает `command.ack`/`command.progress`/`command.result`/`command.unknown`. После рестарта сервера команды в `dispatched`/`delivered`/`running` переводятся в `unknown`; при `client.hello` они приходят в `command.query`.
- `command.cancel {commandId, batchId}` от сервера (при отмене не-`queued` команды) — `correlationId=commandId`. ПК может завершить команду `command.result` со `status=cancelled` либо прислать `command.cancel.reject {commandId, reason?}`. Reject сбрасывает `cancelRequested` и публикует эфемерное событие `command.cancel.rejected {commandId, batchId, reason}`; ответа нет. Если ПК не ответил, команда живёт до результата/истечения срока.

### 3.4 Файлы по WebSocket

VPS, отправителю после `POST /api/v1/file-transfers` (или при `client.hello`):

```json
{
  "v":"1.0","type":"file.upload","id":"<env-id>","at":"2026-12-22T19:15:29.6766574+00:00",
  "payload":{
    "batchId":"fb_01","transferIds":["ft_01"],"fileName":"sample.txt",
    "sizeBytes":34,"sha256":"b64b72788307baaadb3c2ccbd23aa8790393de2447ed2c4ed3d53822c5ca3253",
    "expiresAt":1798053329662,"method":"PUT",
    "url":"/api/v1/file-batches/fb_01/content","token":"<upload-token>"
  },
  "replyTo":null,"correlationId":null,"idempotencyKey":null
}
```

ПК выполняет `PUT` на `url` с `Authorization: File <token>` и телом файла:

```http
PUT /api/v1/file-batches/fb_01/content
Authorization: File <upload-token>
Content-Type: application/octet-stream
Content-Length: 34

<34 байта файла>
```

Ответ `200` (пример сокращён):

```json
{
  "batchId":"fb_01","uploaded":true,
  "sha256":"b64b72788307baaadb3c2ccbd23aa8790393de2447ed2c4ed3d53822c5ca3253",
  "sizeBytes":34,
  "transfers":[{"id":"ft_01","batchId":"fb_01","status":"ready","bytesDone":34,"progress":100,"error":null}]
}
```

Если файл уже загружен: `{"batchId":"fb_01","alreadyUploaded":true,"transfers":[...]}`. После успешной загрузки получатель получает:

```json
{
  "v":"1.0","type":"file.download","id":"<env-id>","at":"2026-12-22T19:15:29.7359463+00:00",
  "payload":{
    "transferId":"ft_01","batchId":"fb_01","fileName":"sample.txt",
    "sizeBytes":34,"sha256":"b64b72788307baaadb3c2ccbd23aa8790393de2447ed2c4ed3d53822c5ca3253",
    "expiresAt":1798053329662,"method":"GET",
    "url":"/api/v1/file-transfers/ft_01/content","token":"<download-token>"
  },
  "replyTo":null,"correlationId":null,"idempotencyKey":null
}
```

Получатель скачивает `GET url` с `Authorization: File <token>` (тело — бинарный файл). Затем обе стороны сообщают о прогрессе и результате:

```json
{"v":"1.0","type":"file.progress","payload":{"transferId":"ft_01","bytesDone":34}}
```

`file.progress`: `transferId` обязателен; `bytesDone` 0…`sizeBytes` (если не передан — остаётся текущее). Ack нет. LAN-передача переходит в `transferring`; VPS: `awaiting_upload` → `uploading`, `ready` → `downloading`. Публикуется эфемерное событие `file.progress {transferId, batchId, bytesDone, sizeBytes, progress, status}`.

```json
{"v":"1.0","type":"file.result","payload":{"transferId":"ft_01","status":"completed","sha256":"b64b72788307baaadb3c2ccbd23aa8790393de2447ed2c4ed3d53822c5ca3253"}}
```

- `status`: `completed` или `failed`.
- Для `completed` нужен `sha256` (64 hex). При известном `sha256` передачи несовпадение переводит её в `failed` с `error="HASH_MISMATCH"`; ack всё равно `file.result.ack`, но `{status:"failed", code:"HASH_MISMATCH"}`. Если `sha256` передачи не был известен, он проставляется из отчёта (и всем передачам той же группы с пустым `sha256`). После успеха: `completed`, `bytesDone=sizeBytes`, `error=null`.
- Для `failed` можно передать `error` (строка; по умолчанию «Клиент сообщил об ошибке»).
- Ack: `file.result.ack {transferId, status}`. Повтор с тем же терминальным статусом возвращает ack без `duplicate`; другой терминальный статус — `CONFLICT`.
- Терминальные статусы передачи: `completed`, `failed`, `expired`, `cancelled`. Публикуются `file.completed` или `file.failed {transferId, batchId, status, error}`; для LAN источник события — аудитория ПК, для VPS-ошибок загрузки — событие без classroomId/workstationId.

LAN:

```json
{
  "v":"1.0","type":"file.lan.offer",
  "payload":{
    "transferId":"ft_02","batchId":"fb_02",
    "senderWorkstationId":"ws_204_01","recipientWorkstationId":"ws_204_02",
    "sourcePath":"D:\\share\\archive.zip","targetPath":"C:\\Incoming\\archive.zip",
    "fileName":"archive.zip","sizeBytes":176160768,
    "sha256":null,"expiresAt":1798053329662
  }
}
```

`file.lan.offer` получают обе стороны для передач в `awaiting_lan`/`transferring`. Файл передаётся напрямую между ПК; сервер получает только `file.progress` и `file.result` (с `sha256` для `completed`). Повторная отправка `file.lan.offer` происходит при `client.hello` для незавершённых LAN-передач.

### 3.5 Политики по WebSocket

Нормальное желаемое состояние (`policy.desired`):

```json
{
  "v":"1.0","type":"policy.desired","id":"<env-id>","at":"2026-12-22T19:15:29.8617163+00:00",
  "payload":{
    "policyType":"exam-mode",
    "desired":{"allowUsb":false,"kiosk":true},
    "desiredHash":"769707e283d065f9d4a51e27350719a2fa7460627916bc45e215439f9d2c9569",
    "conflict":false,"unassigned":false,
    "at":1797966929843,"policyId":"p_exam"
  },
  "replyTo":null,"correlationId":null,"idempotencyKey":null
}
```

Отчёт ПК:

```json
{
  "v":"1.0","type":"policy.report",
  "payload":{
    "policyType":"exam-mode",
    "desiredHash":"769707e283d065f9d4a51e27350719a2fa7460627916bc45e215439f9d2c9569",
    "reported":{"allowUsb":false,"kiosk":true}
  }
}
```

Ack:

```json
{"v":"1.0","type":"policy.report.ack","payload":{"policyType":"exam-mode","status":"applied","reportedHash":"769707e283d065f9d4a51e27350719a2fa7460627916bc45e215439f9d2c9569","desiredHash":"769707e283d065f9d4a51e27350719a2fa7460627916bc45e215439f9d2c9569"}}
```

Правила:
- `desiredHash` должен быть непустым и совпадать с текущим `desiredHash` состояния ПК; иначе `DESIRED_MISMATCH`. Если состояния для `policyType` нет — `NOT_FOUND`.
- `reported` — JSON-объект; отсутствует → `{}`. Сервер канонизирует его и считает SHA-256.
- Если передан непустой `error` → `status="error"`. Иначе `reportedHash == desiredHash` → `applied`, иначе `drift`.
- Публикуется событие `policy.report {workstationId, policyType, status, reportedHash, desiredHash, error}`; severity `warning` для `drift`/`error`, иначе `info`. Аудит: `policy.report`, result `failed` только при `error`, иначе `success`.
- Ответ `policy.report.ack` содержит `policyType, status, reportedHash, desiredHash`.

Служебные формы `policy.desired`:
- Конфликт: `desired:null`, `desiredHash:""`, `conflict:true`, `unassigned:false`, `at`, `candidates:[{policyId, priority}, ...]`.
- Тип больше не назначен: `desired:null`, `desiredHash:""`, `conflict:false`, `unassigned:true`, `at`.
- При `client.hello` эти две формы не повторяются (см. 2.1).

### 3.6 Телеметрия

Телеметрия — отдельный контур поверх WS, не через `subscribe` и не через `/api/v1/events`. Доступ: admin; teacher — только к ПК своих аудиторий. Токен ПК подписываться на телеметрию не может.

Подписка пользователя:

```json
{"v":"1.0","type":"telemetry.subscribe","payload":{"workstationId":"ws_204_01","intervalMs":1000,"metrics":["cpu","memory"]}}
```

- `workstationId` обязателен; `intervalMs` ограничивается 250…60 000 (по умолчанию 1000); `metrics` — произвольный JSON, передаётся ПК как есть. Схемы метрик сервер не задаёт.
- Ответ пользователю: `telemetry.subscribed {workstationId}`.
- Если это первый подписчик на ПК, сервер проверяет, что ПК онлайн (иначе `TARGET_OFFLINE`), и шлёт ему:

```json
{"v":"1.0","type":"telemetry.start","payload":{"requestId":"tm-ws_204_01","workstationId":"ws_204_01","intervalMs":1000,"metrics":["cpu","memory"]}}
```

- `telemetry.start` уходит только первому подписчику; `intervalMs`/`metrics` следующих подписок не пересылаются, пока есть активный подписчик.
- ПК присылает `telemetry.sample`:

```json
{"v":"1.0","type":"telemetry.sample","payload":{"data":{"cpu":12.4,"memory":38.1}}}
```

Если поля `data` нет, сервер считает данными весь `payload` (в частности, `{}`). Каждому подписчику уходит:

```json
{"v":"1.0","type":"telemetry.sample","payload":{"workstationId":"ws_204_01","at":1797966929843,"data":{"cpu":12.4,"memory":38.1}}}
```

`at` — время сервера (epoch ms), не клиента. Права подписчика перепроверяются на каждом sample; при потере доступа тема снимается. Если подписчиков не осталось, ПК получает `telemetry.stop {requestId:"tm-<workstationId>", workstationId}`.

Отписка:

```json
{"v":"1.0","type":"telemetry.unsubscribe","payload":{"workstationId":"ws_204_01"}}
```

Ответ — `telemetry.unsubscribed {workstationId}`; если это был последний подписчик, ПК получает `telemetry.stop`. `telemetry.stop` также уходит при отключении последнего подписчика и при sample без подписчиков.

История:

```json
{"v":"1.0","type":"telemetry.history.request","payload":{"workstationId":"ws_204_01","from":1797966000000,"to":1797966900000,"metrics":["cpu"]}}
```

- ПК должен быть онлайн; иначе `TARGET_OFFLINE`. Сервер отвечает `telemetry.history.accepted {requestId, workstationId}` и шлёт ПК `telemetry.history.request {requestId, workstationId, from, to, metrics}` (`from`/`to`/`metrics` — как переданы или `null`).
- ПК отвечает `telemetry.history.response {requestId, data?, error?}`. Сервер находит ожидание по `requestId` (оно привязано к ПК и WS-соединению пользователя) и шлёт этому же соединению `telemetry.history {requestId, workstationId, data, error}` с `replyTo=requestId`.
- Ожидания хранятся в памяти, без таймера; при отключении соединения пользователя ответ теряется; после перезапуска сервера — тоже. Повторный запрос создаёт новое ожидание.

### 3.7 Прочие сообщения ПК

| Сообщение ПК → сервер | Payload | Ответ / эффект |
| --- | --- | --- |
| `heartbeat` | `{}` | `heartbeat.ack {at}` (replyTo); обновляет `lastSeen` ПК/сессию |
| `inventory.report` | `{hardware?, software?}` | `inventory.ack {receivedAt, sha256}`; событие `inventory.updated`; снимок перезаписывается |
| `diagnostic.report` | `{code, severity?, message?, data?}` | `diagnostic.ack {receivedAt}`; событие `diagnostic.warning`; запись в `diagnostic_events` |
| `delivery.ack` | `{deliveryId, status: "delivered" или "failed", error?}` | `delivery.ack {deliveryId,status}`; обновляет target, уведомляет инициатора `delivery.updated` |
| `delivery.progress` | `{deliveryId, bytesDone}` | `delivery.progress.ack {deliveryId,bytesDone,sizeBytes,progress}`; эфемерное событие `delivery.progress` и `delivery.updated` инициатору |
| `help.request` | `{message?}` | `help.accepted {id}`; событие `help.requested` |

- `inventory.report`: отсутствующие `hardware`/`software` заменяются на `{}`/`[]`; `sha256` считается от канонизированного JSON `{"hardware":<hardware>,"software":<software>}`. REST-чтения инвентаря нет.
- `diagnostic.report`: `code` обязателен; `severity` по умолчанию `warning`; `message` по умолчанию `""`; `data` сохраняется как JSON. REST-чтения диагностики нет; записи удаляются retention как `diagnostic_events`.
- `help.request`: `message` до 1000 символов. Запрос создаётся со статусом `new`; событие `help.requested {id, workstationId, classroomId, message}`. Дальнейшая работа — через REST `/help-requests`; ПК отдельного WS-уведомления о смене статуса не получает.

### 3.8 Пользовательские сообщения и события

Клиент → сервер: `heartbeat`, `client.hello`, `subscribe`, `unsubscribe`, `telemetry.subscribe`, `telemetry.unsubscribe`, `telemetry.history.request`. Неизвестный тип — `UNKNOWN_MESSAGE`.

Сервер → пользователю (кроме ответов на hello/heartbeat/telemetry): `event`, `command.updated`, `batch.updated`, `classroom.lease.revoked`, `telemetry.sample`, `telemetry.history`, `error`.

Подписка на события:

```json
{"v":"1.0","type":"subscribe","payload":{"topics":["command.*","workstation.online","*"]}}
```

Ответ: `subscribed {topics:[...отсортированные]}`. `unsubscribe` удаляет перечисленные темы; ответ `unsubscribed {topics:[...]}`. `subscribe` добавляет темы, не заменяет набор. Шаблоны: `*` — все события; точное имя; `prefix.*` — любое событие, начинающееся с `prefix.` (например, `command.*`). Пока набор тем пуст, события не доставляются. Подписка не проигрывает пропущенные события — для догрузки используйте `GET /api/v1/events?afterId=...`.

Событие приходит конвертом:

```json
{
  "v":"1.0","type":"event","id":"<env-id>","at":"2026-12-22T19:15:02.1231362+00:00",
  "payload":{
    "eventId":null,"type":"command.status","at":1797966902121,
    "classroomId":"<classroomId>","workstationId":"ws_204_01","severity":"info",
    "payload":{"commandId":"c_01","batchId":"b_7c41","workstationId":"ws_204_01","Status":"dispatched","eventSuffix":"dispatched","progress":0,"errorCode":null}
  },
  "replyTo":null,"correlationId":null,"idempotencyKey":null
}
```

- `eventId` — целое для сохранённых событий; `null` для эфемерных (`persist:false`).
- `type` внешний — `event`; вложенный `payload.type` — тип события.
- `classroomId`/`workstationId` могут быть `null`.
- `severity`: `info` или `warning` (для diagnostic — переданная ПК строка).
- teacher получает только события с `classroomId` из своих аудиторий; события с `classroomId=null` teacher не получает. admin — по подписке.
- Для догрузки: `GET /api/v1/events` возвращает объекты вида `{id, type, at, workstationId, classroomId, severity, payload}`, где `id` — тот же `eventId`.

Основные типы событий:

| Тип | Когда | Сохраняется |
| --- | --- | --- |
| `workstation.online`, `workstation.offline`, `workstation.unresponsive` | подключение/отключение/таймаут heartbeat | да |
| `workstation.modules`, `workstation.approved`, `workstation.status`, `workstation.deleted`, `workstation.restored` | `client.hello`, одобрение, изменение, удаление и восстановление ПК | да |
| `classroom.deleted` | удаление аудитории | да |
| `classroom.lease.acquired`, `.released`, `.expired` | аренда, освобождение, истечение | да |
| `command.status` | нетерминальный переход команды | нет |
| `command.completed` | терминальный переход (`succeeded`/`failed`/`cancelled`/`expired`/`timed_out`) | да |
| `command.cancel.requested`, `command.cancel.rejected` | запрос отмены, отказ ПК | нет |
| `policy.report` | отчёт ПК о политике | да |
| `file.uploaded`, `file.completed`, `file.failed`, `file.expired` | загрузка, завершение, ошибка, истечение | да |
| `file.progress` | прогресс передачи | нет |
| `inventory.updated`, `diagnostic.warning`, `help.requested`, `help.accepted`, `help.completed`, `help.cancelled` | инвентарь, диагностика, помощь | да |
| `delivery.progress` | прогресс приёма файла агентом | нет |

`command.cancel.requested` публикуется при отправке `command.cancel`; `command.cancel.rejected` — при reject от ПК. `file.failed` при ошибке HTTP-загрузки не содержит `transferId` и имеет `classroomId=null, workstationId=null`; при ошибке LAN/VPS-результата содержит `transferId` и привязку к ПК.

## 4. Состояния команд и групп

### 4.1 Команда

| Статус | Значение | Терминальный |
| --- | --- | --- |
| `queued` | создана, ждёт доставки (в т. ч. отложенная для офлайн ПК) | нет |
| `dispatched` | отправлена `command.dispatch` | нет |
| `delivered` | ПК подтвердил `command.ack` | нет |
| `running` | получен `command.progress` | нет |
| `unknown` | исход неизвестен (ПК так сообщил или сервер перезапустился с in-flight командой) | нет |
| `succeeded` | результат ПК `succeeded` | да |
| `failed` | результат ПК `failed` или ошибка предпроверки/доставки | да |
| `cancelled` | отменена до отправки или ПК вернул `cancelled` | да |
| `expired` | `queued` не дождалась отправки до `expiresAt` | да |
| `timed_out` | истекла не-`queued` нетерминальная команда | да |

Ошибки, выставляемые сервером: `TARGET_INACTIVE`, `TARGET_DISABLED`, `TARGET_OFFLINE` (предпроверка или падение доставки immediate; для падения доставки — `DISPATCH_FAILED`), `MODULE_UNAVAILABLE`, `EXPIRED` (queued истекла), `TIMEOUT` (timed_out), `TIMEOUT_UNKNOWN` (unknown истёк), `UNKNOWN_OUTCOME` (unknown), `CLIENT_ERROR` (failed без кода).

### 4.2 Группа

Группа пересчитывается после каждого изменения команды (и при истечении). Терминальность определяется по набору `succeeded`, `failed`, `timed_out`, `cancelled`, `expired`; `unknown` — не терминальна.

- все команды `queued` → `queued`;
- все в `{queued, unknown}`, есть хотя бы одна `unknown` → `unknown`;
- иначе, если есть нетерминальные → `running`;
- все терминальные: все `succeeded` → `succeeded`; все `failed` → `failed`; все `cancelled` → `cancelled`; все `expired` → `expired`; все `timed_out` → `timed_out`;
- иначе, если есть хотя бы одна `succeeded` → `partial`; иначе → `failed`.

`completedAt` группы = максимум `completedAt` команд, когда все терминальны; иначе `null`. Например, 3 `succeeded` + 1 `failed` → `partial`; `cancelled` + `failed` без успехов → `failed`; `succeeded` + `expired` → `partial`.

### 4.3 Передача файла

| Транспорт | Последовательность |
| --- | --- |
| VPS | `awaiting_upload` → `uploading` (прогресс по WS) → `ready` (успешный PUT) → `downloading` (первый GET) → `completed`; либо `failed`, `expired` |
| LAN | `awaiting_lan` → `transferring` (прогресс) → `completed`; либо `failed`, `expired` |

`expired` выставляется фоновой очисткой или ручным retention для передач с `expiresAt<=now` и статусом не `expired`/`failed`/`cancelled`. Для VPS при этом удаляется файл. `cancelled` — зарезервированный терминальный статус; API-метода отмены передачи нет. VPS-ошибка загрузки помечает `failed` все VPS-передачи группы. HTTP-загрузка может перевести `awaiting_upload` сразу в `ready`, минуя `uploading`.

### 4.4 Политика

| Статус | Значение |
| --- | --- |
| `pending` | desired задан/изменён, отчёта по нему ещё нет |
| `applied` | `reportedHash == desiredHash` |
| `drift` | отчёт получен, хэш не совпал |
| `error` | ПК передал непустой `error` в `policy.report` |
| `conflict` | несколько равноприоритетных назначений одного типа с разными `sha256`; `desiredHash=""` |
| `unassigned` | действующих назначений типа нет; `desiredHash=""` |

## 5. Ошибки и лимиты

### 5.1 Ошибки REST

Формат тела ошибки:

```json
{"error":{"code":"CONFLICT","message":"Команда уже завершена"}}
```

HTTP-код определяется по `code`:

| HTTP | Коды |
| --- | --- |
| `400` | `VALIDATION_ERROR`, `UNSUPPORTED_PROTOCOL`, `UNKNOWN_MESSAGE`, `NO_TARGETS`, `NO_RETRYABLE_COMMANDS`, `ENROLLMENT_PENDING`, `LEASE_REQUIRED`, `EXPIRED`, `SIZE_MISMATCH`, `HASH_MISMATCH`, `UPLOAD_FAILED`, `DESIRED_MISMATCH` и прочие не перечисленные ниже |
| `401` | `AUTH_INVALID` |
| `403` | `FORBIDDEN` |
| `404` | `NOT_FOUND` |
| `409` | `CONFLICT`, `LEASE_BUSY`, `LEASE_EXPIRED`, `LEASE_NOT_HELD`, `TARGET_OFFLINE`, `TARGET_INACTIVE`, `TARGET_DISABLED`, `MODULE_UNAVAILABLE`, `QUOTA_EXCEEDED`, `TRANSPORT_UNAVAILABLE`, `NO_TRANSPORT`, `DEFERRED_NOT_ALLOWED`, `REGISTRATION_KEY_INVALID` |
| `429` | превышение rate limit `login` (login/refresh) или `enroll` |

- `code` стабилен; `message` — человекочитаемый текст на русском, может меняться. `ALREADY_TERMINAL` присутствует в таблице маппинга как `409`, но текущий код его не выбрасывает.
- Неизвестный маршрут или метод даёт стандартный `404`/`405` ASP.NET без гарантированного JSON-конверта. Превышение лимита `login` или `enroll` — `429` от middleware rate limiter; тело не является `{"error":...}` (возможен заголовок `Retry-After` от middleware).
- `401` на `/ws` до upgrade имеет форму `{"error":{"code":"AUTH_INVALID","message":"Требуется авторизация"}}`.

### 5.2 Ошибки WebSocket

Ошибка приходит конвертом `type="error"`, `payload={code, message, retryable:false}`, с `replyTo` = id сообщения, вызвавшего ошибку (если оно было разобрано). Ошибки разбора кадра (некорректный JSON) могут не иметь `replyTo`; после ошибки разбора соединение остаётся открытым. Исключения:

- неверная `v` → `UNSUPPORTED_PROTOCOL`;
- бинарный кадр → `error VALIDATION_ERROR`, затем закрытие;
- размер сообщения больше `CLASSROOM_MAX_FRAME_BYTES` → `error VALIDATION_ERROR`, затем закрытие;
- больше 300 сообщений за окно 1 с на соединение → `error RATE_LIMITED`, затем закрытие;
- `ProtocolException` при обработке `client.hello`/attach (например, ПК больше не допущен) → `error`, затем закрытие.

Коды WS — те же, что в 5.1, плюс `RATE_LIMITED` (переполнение окна сообщений) и `ENROLLMENT_PENDING` (pending-ПК отправил не `heartbeat`/`client.hello`). `UNKNOWN_OUTCOME` — не код `error`-ответа, а значение `error.code` у команды в статусе `unknown`.

### 5.3 Лимиты

| Что | Значение |
| --- | --- |
| WS-кадр | `CLASSROOM_MAX_FRAME_BYTES`, по умолчанию 1 048 576 байт; только текст |
| WS-сообщения | 300 за окно ~1 с на соединение; после превышения закрытие |
| Heartbeat | интервал 10 000 мс, таймаут 30 000 мс (настраивается) |
| Rate limit `login`/`refresh` | 20 запросов в минуту на IP (фиксированное окно, политика `login`) |
| Rate limit `enroll` | 200 запросов в минуту на IP (фиксированное окно, политика `enroll`) |
| `parameters` команды | canonical JSON не длиннее 65 536 символов |
| `parameters` политики | canonical JSON не длиннее 262 144 символов |
| `layout` аудитории | исходная строка не длиннее 2 000 000 символов |
| Получатели команды/файла | `command.max_batch_targets`, по умолчанию 500, 1–10 000 |
| `ttlSeconds` команды | 1–2 592 000; по умолчанию 300 |
| Аренда | 30–3600 с; по умолчанию 300 |
| Файл | `sizeBytes` 0–50 GiB; имя ≤ 255; пути ≤ 2048 |
| Файловый токен | TTL 30–86 400 с (по умолчанию 900), но не позже `expiresAt` передачи |
| Телеметрия | `intervalMs` 250–60 000; `requestId` истории — UUIDv7 |
| `help.request` | сообщение ≤ 1000 символов |
| Kestrel | `MaxRequestBodySize` = 55 GiB (для загрузок) |

## 6. Особенности провода, которые стоит учитывать

1. **PascalCase в отдельных событиях.** Обработчик событий сериализует payload стандартным `JsonSerializer`, а не web-настройками. Поэтому:
   - в `command.status` и `command.completed` поле статуса называется `Status` (заглавная `S`), а не `status`;
   - в `workstation.modules` элементы массива `modules` имеют поля `Module` и `Version` (заглавные).
   Остальные поля этих событий — camelCase; остальные события — camelCase. В REST-ответах и остальных WS-сообщениях поля camelCase.
2. **`eventId=null`** у эфемерных событий; они не попадают в `GET /api/v1/events`.
3. **`ready` для ПК** приходит без `replyTo`; `ready` для пользователя — с `replyTo`. Остальные ответы (`heartbeat.ack`, `command.acknowledged`, `command.progress.ack`, `command.result.ack`, `policy.report.ack`, `file.result.ack`, `subscribed`, `telemetry.*`) заполняют `replyTo` id запроса.
4. **События и direct-сообщения.** `command.updated`, `batch.updated`, `classroom.lease.revoked` приходят инициатору/держателю без подписки на события. События через `event` требуют `subscribe`.
5. **Нет автоматического повтора.** `command.unknown`, таймауты и рестарт сервера не запускают команду заново. Повтор — только `POST /batches/{id}/retry`.
6. **`core.signing_secret`** не отдаётся через `GET /api/v1/settings` и не меняется через PATCH; он хранится в БД и используется для подписи файловых токенов. После восстановления старой копии БД токены, выпущенные с другим секретом, станут недействительны.
7. **Файловые токены не привязаны к субъекту.** Их можно использовать с любого адреса до истечения срока; передавайте только по TLS и не логируйте.
8. **События не переигрываются при подписке.** Для пропущенных событий используйте `GET /api/v1/events?afterId=`.
9. **`wss://`/`ws://` и путь.** Сервер сам TLS не терминирует за прокси; `UseForwardedHeaders` не подключён. Подключайтесь напрямую к Kestrel или настраивайте прокси отдельно.
