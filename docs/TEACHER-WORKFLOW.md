# Редактор аудиторий и отправления

Расширения протокола 1.0 аддитивны: студенческие маршруты, прежний JSON Lines-мост и его команды не изменились.

## Схема

`PATCH /api/v1/classrooms/{id}/layout` — администратор или преподаватель, которому назначена аудитория.

```json
{
  "expectedVersion": 3,
  "layout": {
    "schemaVersion": 3,
    "objects": [
      {"id":"pc-1","type":"workstation","workstationId":"ws_1","x":152,"y":230,"rotation":0},
      {"id":"door","type":"opening","opening":"door","edge":"bottom","offset":600,"length":90},
      {"id":"line","type":"line","line":"wire","points":[[10,10],[200,10]]},
      {"id":"table","type":"piece","shape":"rect","label":"Стол","x":300,"y":300,"w":120,"h":60,"rotation":0}
    ],
    "groups": [{"id":"g1","name":"Первая","color":"#2A7F7A","workstationIds":["ws_1"]}]
  }
}
```

Координаты ПК — центр его места на схеме; ширина и высота комнаты остаются в полях аудитории. Двери и окна задаются стороной и смещением и не могут выходить за край. Сервер проверяет ссылки, границы, типы, цвета и состав групп. Устаревшая версия получает `409 VERSION_CONFLICT`.

## Отправления

`GET /api/v1/deliveries` — администратор видит все, преподаватель только свои. `GET /api/v1/deliveries/{id}` — подробности и получатели.

`POST /api/v1/deliveries`:

```json
{"workstationIds":["ws_1"],"text":"Текст","idempotencyKey":"optional-key"}
```

Для файла добавляется `attachment: {fileName, sizeBytes, sha256?}`; после создания файл загружается потоком: `PUT /api/v1/deliveries/{id}/attachment` с тем же Bearer-токеном. Размер и SHA-256 проверяются, адрес файла в хранилище не зависит от имени. `POST .../cancel` отменяет ожидающих, `POST .../retry` создаёт новое отправление для неудачных и ожидающих получателей.

Получатель должен быть активным, онлайн и сообщить модуль `delivery` в `client.hello`. Преподавателю нужна аренда аудитории. Сервер отправляет ему по WSS `delivery.receive`:

```json
{"deliveryId":"d_1","text":"Текст","expiresAt":0,"attachment":{"fileName":"a.txt","sizeBytes":3,"sha256":"...","downloadUrl":"/api/v1/deliveries/d_1/attachment?workstationId=ws_1","downloadToken":"..."}}
```

Токен вложения передаётся только по WSS, привязан к получателю и сроку. После показа текста и/или скачивания с проверкой хеша ПК отвечает:

```json
{"type":"delivery.ack","payload":{"deliveryId":"d_1","status":"delivered"}}
```

`failed` допускает текст ошибки. До подтверждения отправление ждёт; после переподключения ПК получает новый токен. Статус «прочитано» не используется. Автору приходят прямые `delivery.updated` без подписки.

## Персонал

Администратор создаёт преподавателей через существующие `/api/v1/users`. Студенческие и staff-события не смешиваются. Вход и выход студента теперь также публикуются в общем WSS-потоке как `student.session.started/ended`; их получают только авторизованные сотрудники. Legacy-мост продолжает строить свои события из аудита независимо, поэтому дублей в одном клиенте нет.

## Административный контур P1

- Terminal/shell-команды (`terminal`, `shell`, `console`, `cmd`, `powershell`, `pwsh`, `bash`, `sh` и их подмодули) отправляет и повторяет только admin; teacher получает `403 FORBIDDEN`.
- `GET /api/v1/audit`: admin видит все записи, teacher — только свои действия; сервер сам сужает область teacher и не доверяет переданному `actorId`. Фильтры: `action`, `actorId`, `result`, `targetType`, `search`, `from`, `to`; пагинация `beforeId`, `limit` до 1000.
- `GET/PATCH /api/v1/settings`, `POST /api/v1/maintenance/retention` и `POST /api/v1/maintenance/backup` требуют admin; настройки валидируются по белому списку ключей.
- Настольный клиент: разделы «Пользователи», «Аудит» (у teacher — «Мои действия») и «Настройки»; навигация по роли. Студенческие данные и legacy-мост не менялись.
