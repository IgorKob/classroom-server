Classroom Server 1.1.0 — Windows x64

Запустите ClassroomServerSetup-1.1.0.exe.
Установщик не подписан: SmartScreen может показать предупреждение.

После установки откройте в меню «Пуск» ярлык Classroom Server.
Сервер запустится, а панель управления откроется в браузере:
http://127.0.0.1:7443/ui
Пароль администратора создаётся при первом запуске:
%LOCALAPPDATA%\Programs\Classroom Server\data\bootstrap-admin-password.txt

Остановить сервер: закрыть окно Classroom Server или Ctrl+C в нём.
Удаление: «Установленные приложения» Windows; каталог data остаётся.

Если установлена версия 1.0.0, сначала закройте окно её сервера.
Данные и пароль при обновлении сохраняются.

Для HTTPS/LAN см. docs/OPERATIONS.md в репозитории.
Проверка файла: SHA256SUMS.txt.
