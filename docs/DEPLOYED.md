# Развёрнутый экземпляр

- Адрес: `https://48.102.49.100:7443`, WebSocket: `wss://48.102.49.100:7443/ws`.
- Совместимый TLS JSON Lines для PrepodClient: `48.102.49.100:7444` (тот же сертификат и данные, UFW открывает 7443/7444). Поддерживаются вход, операции, комнаты, аренда, команды и события входа/выхода студентов.
- Сервис: `classroom-server.service`, пользователь `classroom`, файл `/opt/classroom-server/Classroom.Host`.
- TLS: серверный сертификат с SAN `IP:48.102.49.100`; публичный CA — `deploy/certs/classroom-server-ca.crt`.
- Администратор: `admin`. Начальный пароль создан случайно и хранится только на сервере в файле с правами root-only. В репозиторий и переписку он не копируется. Дополнительно создан администратор `admin_73d1b682`; его пароль выдан владельцу отдельным файлом на рабочем столе и в репозиторий не входит.
- База: `/var/lib/classroom-server/manager.db` от прежнего прототипа. Перед обновлением снята проверенная копия и сохранён старый бинарник: `/root/classroom-rollback-20261222T191316Z/`.
- 23.12.2026: на VPS установлен бинарник с исправлением входа `1f69ddd`. Пароли остальных учётных записей прототипа (`pbkdf2_sha256`) снова принимаются и автоматически пересчитываются в `pbkdf2-sha512` после первого успешного входа. Резервная копия binary и БД перед этим обновлением: `/root/classroom-rollback-login-fix-20261222T210538Z/`.
- 23.12.2026: на VPS установлена ветка `feature/student-presence-ecosystem` (коммит `841685b`): студенческие регистрация/вход/профиль/выход, аудит `student.logout`, раздел «Студенты» с входами и выходами в веб-панели, live-события студентов в PrepodClient через мост :7444. Резервная копия каталога приложения и БД: `/root/classroom-rollback-presence-20261222T215858Z`.
- Живая проверка 23.12.2026: `readyz` — ready; `/api/v1/students/activity` без авторизации — 401; `/ui/app.js` содержит обновлённый раздел. Через `ClientStudent.exe` создан тестовый студент, выполнен вход/просмотр профиля/выход; PrepodClient-адаптер получил без обновления «Вход студента: Проверка Экосистемы» и «Выход студента: Проверка Экосистемы»; API показал `student.login` и `student.logout`, `activeSession=false`. Тестовый профиль после проверки отключён.
- 25.12.2026: VPS обновлён до ветки `feature/teacher-workflow-redesign` (Core commit `ee9c6f2`): схемы аудиторий, отправления, обновлённая веб-панель и административный контур P1. Бинарник `/opt/classroom-server/Classroom.Host` SHA-256 `82fd315a93de5cb1655a28df14190ba70d83f4b7097565fe94bfa0714c4818bb`, обновлены `wwwroot`, `libe_sqlite3.so`, `Classroom.Host.staticwebassets.endpoints.json`; миграция существующей БД прошла. Сервис `classroom-server` active, :7443 и legacy :7444 отвечают. Проверено на VPS: admin login 200, `/users` — 7, `/audit` — 200, `/settings` — 14 параметров, `/classrooms` — 18; teacher из временной учётной записи видит только свой аудит, получает 403 на `/users`, `/settings`, retention и terminal-команду; временный учитель `p1_smoke_*` удалён. Полный `ClassroomCoreGateway` Release-клиента прошёл smoke против VPS (login, операции 33, уведомления 6, комнаты 18, пользователи 7, аудит 5, настройки 14). Резервная копия приложения, systemd unit, server.env и БД: `/root/classroom-rollback-p1-20261224T220117Z/`.
- 25.12.2026 (повторное обновление): добавлен фильтр аудита `actionPrefix` для категорий в настольном клиенте; `/opt/classroom-server/Classroom.Host` SHA-256 `5664e79d0bd21aaa09c22979706dfbf25e8abcd454d4f909d5b60e1f6c798044`. Резервная копия: `/root/classroom-rollback-p2-20261224T222632Z/`. Проверено на VPS: `actionPrefix=user.,auth.` (100), `classroom.,registration_key.` (58), `settings.,backup.,maintenance.` (39), `command.` (81) — все строки соответствуют префиксам; некорректный префикс — 400; сервис active, `readyz` ready.
- Временные файлы: `/var/lib/classroom-server/files`; резервные копии: `/var/lib/classroom-server/backups`.

Проверка с машины администратора:

```bash
curl --cacert deploy/certs/classroom-server-ca.crt --ssl-no-revoke \
  https://48.102.49.100:7443/readyz
```

Смоук-проверка прошла по TLS/WSS: вход администратора, регистрация ПК, команда `test.ping`, ack/progress/result и успешное завершение группы.

Откат: остановить `classroom-server`, вернуть `Classroom.Server` из каталога rollback и старую unit-копию, восстановить `manager.db` из той же копии (предварительно удалить `manager.db-wal` и `manager.db-shm`), затем `systemctl daemon-reload` и запуск. Пароль старого прототипа при этом вернётся к состоянию из копии. Для отката P1: остановить службу, вернуть `app/Classroom.Host`, `app/wwwroot`, `app/libe_sqlite3.so`, `app/Classroom.Host.staticwebassets.endpoints.json` из `/root/classroom-rollback-p1-20261224T220117Z/` в `/opt/classroom-server/`, вернуть `db/manager.db` (удалив `manager.db-wal` и `manager.db-shm` в рабочем каталоге), затем `systemctl start classroom-server`.
