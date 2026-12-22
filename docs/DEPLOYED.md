# Развёрнутый экземпляр

- Адрес: `https://48.102.49.100:7443`, WebSocket: `wss://48.102.49.100:7443/ws`.
- Сервис: `classroom-server.service`, пользователь `classroom`, файл `/opt/classroom-server/Classroom.Host`.
- TLS: серверный сертификат с SAN `IP:48.102.49.100`; публичный CA — `deploy/certs/classroom-server-ca.crt`.
- Администратор: `admin`. Начальный пароль создан случайно и лежит только на сервере: `/etc/classroom-server/bootstrap-admin-password.txt` (root, 0600). В репозиторий и переписку он не копируется.
- База: `/var/lib/classroom-server/manager.db` от прежнего прототипа. Перед обновлением снята проверенная копия и сохранён старый бинарник: `/root/classroom-rollback-20261222T191316Z/`.
- Администратору сброшен пароль на новый формат, старые сессии отозваны. Пароли остальных учётных записей прототипа несовместимы с новой схемой хеширования — их нужно задать заново через `PATCH /api/v1/users/{id}`.
- Временные файлы: `/var/lib/classroom-server/files`; резервные копии: `/var/lib/classroom-server/backups`.

Проверка с машины администратора:

```bash
curl --cacert deploy/certs/classroom-server-ca.crt --ssl-no-revoke \
  https://48.102.49.100:7443/readyz
```

Смоук-проверка прошла по TLS/WSS: вход администратора, регистрация ПК, команда `test.ping`, ack/progress/result и успешное завершение группы.

Откат: остановить `classroom-server`, вернуть `Classroom.Server` из каталога rollback и старую unit-копию, восстановить `manager.db` из той же копии (предварительно удалить `manager.db-wal` и `manager.db-shm`), затем `systemctl daemon-reload` и запуск. Пароль старого прототипа при этом вернётся к состоянию из копии.
