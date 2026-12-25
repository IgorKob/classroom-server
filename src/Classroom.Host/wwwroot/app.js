(() => {
  'use strict';

  const AUTH_KEY = 'classroom.ui.session';
  const el = id => document.getElementById(id);
  const ctx = {
    auth: sessionStorage.getItem(AUTH_KEY) || '',
    user: null,
    view: 'classrooms',
    data: { classrooms: [], workstations: [], batches: [], policies: [], files: [], audits: [], users: [], students: [], studentLogins: [], leases: {}, deliveries: [], staffDirectory: [], staffInbox: [], staffOutbox: [] },
    pcFilter: 'all',
    busy: false,
    toastTimer: 0,
  };

  const dateFmt = new Intl.DateTimeFormat('ru-RU', { day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit' });
  const timeFmt = new Intl.DateTimeFormat('ru-RU', { hour: '2-digit', minute: '2-digit', second: '2-digit' });
  const stampFmt = new Intl.DateTimeFormat('ru-RU', { day: 'numeric', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit' });

  const esc = value => String(value ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const shortId = value => value ? String(value).slice(0, 8) : '—';
  const fmtDate = value => value ? dateFmt.format(new Date(value)) : '—';
  const fmtTime = value => value ? timeFmt.format(new Date(value)) : '—';
  const fmtStamp = value => value ? stampFmt.format(new Date(value)) : '—';
  const size = value => {
    if (value < 1024) return `${value} Б`;
    if (value < 1024 * 1024) return `${(value / 1024).toFixed(1)} КБ`;
    return `${(value / 1024 / 1024).toFixed(1)} МБ`;
  };
  const pct = value => `${Math.max(0, Math.min(100, Number(value) || 0))}%`;
  const nowText = () => stampFmt.format(new Date());

  const stateClass = status => ({
    online: 'state--ok', active: 'state--ok', succeeded: 'state--ok', completed: 'state--ok', applied: 'state--ok', ready: 'state--ok', downloaded: 'state--ok',
    offline: 'state--muted', expired: 'state--muted', cancelled: 'state--muted', unassigned: 'state--muted',
    pending: 'state--pending', queued: 'state--pending', awaiting_upload: 'state--pending', awaiting_lan: 'state--pending',
    running: 'state--progress', transferring: 'state--progress', downloading: 'state--progress', uploading: 'state--progress',
    unresponsive: 'state--warn', revoked: 'state--warn', rejected: 'state--warn', disabled: 'state--warn',
    failed: 'state--warn', partial: 'state--warn', timed_out: 'state--warn', unknown: 'state--warn', drift: 'state--warn', error: 'state--warn',
  }[status] || 'state--muted');

  const statusText = {
    online: 'в сети', offline: 'не в сети', unresponsive: 'не отвечает', pending: 'ожидает', revoked: 'отозван', rejected: 'отклонён', disabled: 'отключён',
    active: 'активен', queued: 'в очереди', running: 'выполняется', succeeded: 'выполнено', partial: 'частично', failed: 'ошибка',
    timed_out: 'тайм-аут', expired: 'истекло', cancelled: 'отменено', unknown: 'неизвестно',
    completed: 'завершено', awaiting_upload: 'ожидает загрузки', awaiting_lan: 'ожидает LAN', ready: 'готово', downloading: 'загрузка',
    transferring: 'передача', uploading: 'загрузка', downloaded: 'доставлено', applied: 'применено', drift: 'расхождение', error: 'ошибка', unassigned: 'не назначено',
  };
  const stateLabel = status => statusText[status] || status || '—';
  const badge = status => `<span class="state ${stateClass(status)}">${esc(stateLabel(status))} <span class="raw">${esc(status || '')}</span></span>`;

  const roleText = role => ({ admin: 'Администратор', teacher: 'Преподаватель', student: 'Студент' }[role] || role);

  function toast(message, isError = false) {
    const node = el('toast');
    node.textContent = message;
    node.classList.toggle('toast--error', isError);
    node.hidden = false;
    clearTimeout(ctx.toastTimer);
    ctx.toastTimer = setTimeout(() => { node.hidden = true; }, 4200);
  }

  function api(path, options = {}) {
    const init = { method: options.method || 'GET', headers: {} };
    if (!options.anon && ctx.auth) init.headers.Authorization = 'Bearer ' + ctx.auth;
    if (options.body !== undefined) {
      init.headers['Content-Type'] = 'application/json';
      init.body = JSON.stringify(options.body);
    }
    return fetch('/api/v1/' + path, init).then(async response => {
      const text = await response.text();
      let data = null;
      if (text) { try { data = JSON.parse(text); } catch { data = null; } }
      if (response.status === 401 && !options.anon) expireSession();
      if (!response.ok) {
        const error = new Error(data?.error?.message || `Ошибка сервера (${response.status})`);
        error.code = data?.error?.code || '';
        throw error;
      }
      return data;
    }).catch(error => {
      if (error instanceof TypeError) throw new Error('Сервер недоступен');
      throw error;
    });
  }

  function expireSession() {
    ctx.auth = '';
    ctx.user = null;
    sessionStorage.removeItem(AUTH_KEY);
    showLogin('Сессия истекла. Войдите снова.');
  }

  function showLogin(message) {
    el('app-shell').hidden = true;
    el('login-screen').hidden = false;
    el('login-pass').value = '';
    const error = el('login-error');
    error.hidden = !message;
    error.textContent = message || '';
    setTimeout(() => el('login-pass').focus(), 0);
  }

  async function enterApp() {
    el('login-screen').hidden = true;
    el('app-shell').hidden = false;
    el('side-user').textContent = ctx.user.displayName || ctx.user.username || ctx.user.id;
    el('nav-journal').hidden = ctx.user.role !== 'admin';
    el('nav-students').hidden = ctx.user.role !== 'admin';
    el('nav-employees').hidden = ctx.user.role !== 'admin';
    const requested = location.hash.slice(1);
    const allowed = ctx.user.role === 'admin' ? ['classrooms', 'workstations', 'commands', 'policies', 'files', 'students', 'employees', 'deliveries', 'staff-files', 'journal']
      : ['classrooms', 'workstations', 'commands', 'policies', 'files', 'deliveries', 'staff-files'];
    ctx.view = allowed.includes(requested) ? requested : 'classrooms';
    applyNav();
    await loadAll();
  }

  function allowedViews() {
    return ctx.user?.role === 'admin' ? ['classrooms', 'workstations', 'commands', 'policies', 'files', 'students', 'employees', 'deliveries', 'staff-files', 'journal']
      : ['classrooms', 'workstations', 'commands', 'policies', 'files', 'deliveries', 'staff-files'];
  }

  function applyNav() {
    document.querySelectorAll('.nav-link').forEach(link => {
      if (link.dataset.nav === ctx.view) link.setAttribute('aria-current', 'page');
      else link.removeAttribute('aria-current');
    });
    el('crumb-current').textContent = {
      classrooms: 'Аудитории', workstations: 'ПК', commands: 'Команды', policies: 'Политики', files: 'Файлы',
      students: 'Студенты', employees: 'Сотрудники', deliveries: 'Сообщения', 'staff-files': 'Сотрудникам', journal: 'Журнал',
    }[ctx.view] || 'Аудитории';
  }

  function setView(view) {
    if (!ctx.user || !allowedViews().includes(view)) { view = 'classrooms'; }
    ctx.view = view;
    applyNav();
    render();
    loadAll();
  }

  function setCount(id, count) {
    const node = el(id);
    if (node) node.textContent = count > 0 ? String(count) : '';
  }

  function updateCounts() {
    setCount('count-classrooms', ctx.data.classrooms.length);
    setCount('count-workstations', ctx.data.workstations.length);
    setCount('count-commands', ctx.data.batches.length);
    setCount('count-policies', ctx.data.policies.length);
    setCount('count-files', ctx.data.files.length);
    setCount('count-students', ctx.data.students.length);
    setCount('count-employees', ctx.data.users.length);
    setCount('count-deliveries', ctx.data.deliveries.length);
    setCount('count-staff-files', (ctx.data.staffInbox || []).filter(item => item.status === 'ready').length);
  }

  async function loadAll(silent = false) {
    if (ctx.busy || !ctx.user) return;
    ctx.busy = true;
    try {
      const [rooms, pcs, unassigned, batches, policies, files] = await Promise.all([
        api('classrooms'), api('workstations'), api('workstations/unassigned'),
        api('batches?limit=100'), api('policies'), api('file-transfers'),
      ]);
      const allPcs = pcs.concat(unassigned.filter(pc => !pcs.some(item => item.id === pc.id)));
      const [users, deliveries, staffDirectory, staffInbox, staffOutbox] = await Promise.all([
        ctx.user.role === 'admin' ? api('users') : [],
        api('deliveries?limit=100'),
        api('staff-directory'),
        api('staff-transfers?box=inbox'),
        api('staff-transfers?box=outbox'),
      ]);
      const leases = {};
      await Promise.all(rooms.map(async room => {
        try { leases[room.id] = await api('classrooms/' + encodeURIComponent(room.id) + '/lease'); }
        catch { leases[room.id] = null; }
      }));
      let audits = [];
      if (ctx.user.role === 'admin') audits = await api('audit?limit=200');
      let students = [];
      let studentLogins = [];
      if (ctx.user.role === 'admin') {
        [students, studentLogins] = await Promise.all([api('students'), api('students/activity?limit=100')]);
      }
      ctx.data = { classrooms: rooms, workstations: allPcs, batches, policies, files, audits, users, students, studentLogins, leases, deliveries, staffDirectory, staffInbox, staffOutbox };
      el('api-status').textContent = 'API подключён';
      el('api-mark').classList.remove('live-mark--down');
      updateCounts();
      render();
    } catch (error) {
      el('api-status').textContent = 'API недоступен';
      el('api-mark').classList.add('live-mark--down');
      if (!silent) toast(error.message, true);
    } finally {
      ctx.busy = false;
    }
  }

  function roomName(id) {
    const room = ctx.data.classrooms.find(item => item.id === id);
    return room ? `${room.number} · ${room.name}` : 'не назначена';
  }

  function pcName(id) {
    const pc = ctx.data.workstations.find(item => item.id === id);
    return pc ? (pc.displayName || pc.name) : shortId(id);
  }

  function userName(id) {
    const user = ctx.data.users.find(item => item.id === id);
    return user ? (user.displayName || user.username) : 'преподаватель';
  }

  function pageHead(title, actions = '') {
    return `<header class="page-head"><h1>${esc(title)}</h1>${actions ? `<div class="head-actions">${actions}</div>` : ''}</header>`;
  }

  function stat(label, value) {
    return `<div class="stat" role="listitem"><span class="stat-label">${esc(label)}</span><span class="stat-value">${esc(value)}</span></div>`;
  }

  function empty(text) { return `<p class="empty-state">${esc(text)}</p>`; }

  function modalBase(title, subtitle, body) {
    el('modal-title').textContent = title;
    el('modal-subtitle').textContent = '';
    el('modal-body').innerHTML = body;
    if (!el('modal').open) el('modal').showModal();
  }

  function formError(id, message) {
    const node = el(id);
    if (!node) return;
    node.hidden = !message;
    node.textContent = message || '';
  }

  function closeModal() { if (el('modal').open) el('modal').close(); }

  function renderClassrooms() {
    const rooms = ctx.data.classrooms;
    const pcs = ctx.data.workstations;
    const online = pcs.filter(pc => pc.availability === 'online').length;
    const leases = Object.values(ctx.data.leases).filter(lease => lease && lease.active);
    const alerts = [];
    pcs.filter(pc => pc.registrationStatus === 'pending').slice(0, 4).forEach(pc => alerts.push({
      title: `${pc.displayName || pc.name} ожидает подтверждения`,
      meta: `registrationStatus: pending · ${pc.registrationMethod || 'admin_approval'}`,
      view: 'workstations',
      link: 'ПК',
    }));
    pcs.filter(pc => pc.availability === 'unresponsive').slice(0, 4).forEach(pc => alerts.push({
      title: `${pc.displayName || pc.name} не отвечает`,
      meta: `availability: unresponsive · ${roomName(pc.classroomId)}`,
      view: 'workstations',
      link: 'ПК',
    }));
    ctx.data.batches.filter(batch => ['failed', 'partial'].includes(batch.status)).slice(0, 3).forEach(batch => alerts.push({
      title: `Группа ${shortId(batch.id)}: ${stateLabel(batch.status)}`,
      meta: `command.status · ${batch.commands.length} получателей`,
      view: 'commands',
      link: 'Команды',
    }));
    const cards = rooms.map(room => {
      const roomPcs = pcs.filter(pc => pc.classroomId === room.id);
      const roomOnline = roomPcs.filter(pc => pc.availability === 'online').length;
      const lease = ctx.data.leases[room.id];
      const activeLease = lease && lease.active;
      const mine = activeLease && lease.holderId === ctx.user.id;
      let leaseAction = '';
      if (ctx.user.role === 'teacher') {
        if (activeLease && mine) leaseAction = `<button class="btn btn-secondary btn-sm" type="button" data-action="release-lease" data-id="${esc(room.id)}">Освободить</button>`;
        else if (!activeLease) leaseAction = `<button class="btn btn-primary btn-sm" type="button" data-action="acquire-lease" data-id="${esc(room.id)}">Взять управление</button>`;
        else leaseAction = `<button class="btn btn-secondary btn-sm" type="button" disabled>Занято</button>`;
      } else if (ctx.user.role === 'admin' && activeLease) {
        leaseAction = `<button class="btn btn-danger btn-sm" type="button" data-action="force-release" data-id="${esc(room.id)}">Снять аренду</button>`;
      }
      const adminActions = ctx.user.role === 'admin'
        ? `<button class="btn btn-secondary btn-sm" type="button" data-action="delete-classroom" data-id="${esc(room.id)}">Удалить</button><button class="btn btn-danger btn-sm" type="button" data-action="purge-classroom" data-id="${esc(room.id)}">Удалить навсегда</button>`
        : '';
      return `<article class="room-card">
        <div class="room-head"><span class="room-no">${esc(room.number)}</span>${activeLease ? '<span class="state state--ok">аренда</span>' : '<span class="state state--muted">свободна</span>'}</div>
        <h3 class="room-name">${esc(room.name)}</h3>
        <p class="room-desc">${roomPcs.length} ПК${roomPcs.length ? ` · ${roomOnline} в сети` : ''}${roomPcs.length - roomOnline ? ` · ${roomPcs.length - roomOnline} не в сети` : ''}</p>
        <dl class="room-facts">
          <div><dt>layout</dt><dd>${esc(room.width)} × ${esc(room.height)}</dd></div>
          <div><dt>версия</dt><dd>${esc(room.version)}</dd></div>
          <div><dt>обновлена</dt><dd>${esc(fmtDate(room.updatedAt))}</dd></div>
        </dl>
        ${activeLease ? `<div class="room-lease"><span><strong>${mine ? 'Вы' : esc(ctx.user.role === 'admin' ? userName(lease.holderId) : 'Преподаватель')}</strong> · сеанс управления</span><span class="nowrap">до ${esc(fmtTime(lease.expiresAt))}</span></div>` : ''}
        <div class="form-actions" style="margin-top:14px"><button class="btn btn-secondary btn-sm" type="button" data-action="room-layout" data-id="${esc(room.id)}">Схема</button>${leaseAction}${adminActions}</div>
      </article>`;
    }).join('');
    const actions = [
      ctx.user.role === 'admin' ? '<button class="btn btn-secondary" type="button" data-action="new-classroom">Новая аудитория</button>' : '',
      '<a class="btn btn-secondary" href="#workstations">Все ПК</a>',
      '<a class="btn btn-primary" href="#commands">Новая команда</a>',
    ].join('');
    return `${pageHead('Аудитории', actions)}
      <div class="stats" role="list" aria-label="Сводка по аудиториям">
        ${stat('Аудитории', rooms.length, 'в реестре')}
        ${stat('ПК в реестре', pcs.length, `${pcs.filter(pc => pc.registrationStatus === 'active').length} активных · ${pcs.filter(pc => pc.registrationStatus === 'pending').length} ожидает`)}
        ${stat('В сети', online, `из ${pcs.length} зарегистрированных`)}
        ${stat('Активные аренды', leases.length, leases.length ? `до ${fmtTime(Math.max(...leases.map(lease => lease.expiresAt)))}` : 'свободно')}
      </div>
      <div class="section-head"><h2>Реестр кабинетов</h2></div>
      ${rooms.length ? `<div class="room-grid">${cards}</div>` : empty('Аудиторий пока нет. Создайте первую аудиторию, чтобы начать.')}
      ${alerts.length ? `<div class="attention" aria-labelledby="attention-title"><div class="attention-head"><h2 id="attention-title">Требует внимания</h2><span class="n">${alerts.length}</span></div><ul class="attention-list">${alerts.map(item => `<li><span class="mark" aria-hidden="true"></span><div><p><strong>${esc(item.title)}</strong></p><p class="att-meta">${esc(item.meta)}</p></div><a class="text-link" href="#${item.view}">${esc(item.link)} <svg class="icon icon--sm" aria-hidden="true"><use href="#i-arrow"></use></svg></a></li>`).join('')}</ul></div>` : ''}`;
  }

  function renderWorkstations() {
    const all = ctx.data.workstations;
    const visible = all.filter(pc => ctx.pcFilter === 'all' || (ctx.pcFilter === 'online' || ctx.pcFilter === 'offline' || ctx.pcFilter === 'unresponsive' ? pc.availability === ctx.pcFilter : pc.registrationStatus === ctx.pcFilter));
    const filter = (key, label, count) => `<button class="chip" type="button" data-action="pc-filter" data-filter="${key}" aria-pressed="${ctx.pcFilter === key}">${esc(label)} <span class="n">${count}</span></button>`;
    const rows = visible.map(pc => {
      const status = pc.availability || 'offline';
      const action = pc.registrationStatus === 'pending'
        ? `<button class="btn btn-primary btn-sm" type="button" data-action="approve-pc" data-id="${esc(pc.id)}">Принять в аудиторию</button>`
        : ctx.user.role !== 'admin' ? ''
        : (pc.registrationStatus === 'revoked' || pc.registrationStatus === 'rejected' || pc.adminStatus === 'disabled')
          ? `<button class="btn btn-secondary btn-sm" type="button" data-action="enable-pc" data-id="${esc(pc.id)}">Разрешить</button>`
          : `<button class="btn btn-danger btn-sm" type="button" data-action="revoke-pc" data-id="${esc(pc.id)}">Отозвать</button>`;
      return `<tr data-state="${esc(status)}">
        <td data-label="ПК"><span class="name">${esc(pc.displayName || pc.name)}</span><span class="sub mono">${esc(pc.id)}${pc.ipAddress ? ' · ' + esc(pc.ipAddress) : ''}</span></td>
        <td data-label="Аудитория">${pc.classroomId ? esc(roomName(pc.classroomId)) : '<span class="muted">не назначена</span>'}</td>
        <td data-label="Связь">${pc.registrationStatus === 'pending' ? '<span class="state state--pending">ожидает подтверждения</span>' : pc.adminStatus === 'disabled' ? badge('disabled') : badge(status)}</td>
        <td data-label="Регистрация"><code class="mono">${esc(pc.registrationStatus)}</code></td>
        <td data-label="Клиент">${pc.clientVersion ? esc(pc.clientVersion) : '<span class="muted">нет данных</span>'}${pc.osInfo ? `<span class="sub">${esc(pc.osInfo)}</span>` : ''}</td>
        <td data-label="Последний контакт"><time class="mono">${esc(fmtTime(pc.lastSeenAt))}</time></td>
        <td data-label="Действия"><div class="row-actions">${action}</div></td>
      </tr>`;
    }).join('');
    const actions = [
      ctx.user.role === 'admin' ? '<button class="btn btn-secondary" type="button" data-action="registration-key">Ключ регистрации</button>' : '',
      '<button class="btn btn-secondary" type="button" data-action="refresh">Обновить</button>',
    ].join('');
    return `${pageHead('ПК', actions)}
      <div class="stats" role="list" aria-label="Сводка по ПК">
        ${stat('Всего ПК', all.length, `${all.filter(pc => pc.registrationStatus === 'active').length} активных`)}
        ${stat('В сети', all.filter(pc => pc.availability === 'online').length, 'подключены сейчас')}
        ${stat('Ожидают', all.filter(pc => pc.registrationStatus === 'pending').length, 'подтверждение администратора')}
        ${stat('Проблемы связи', all.filter(pc => pc.availability === 'unresponsive' || pc.adminStatus === 'disabled').length, 'unresponsive / disabled')}
      </div>
      <div class="section-head"><h2>Рабочие станции</h2></div>
      <div class="toolbar" style="margin-bottom:12px"><div class="chips" aria-label="Фильтр ПК">
        ${filter('all', 'Все', all.length)}${filter('online', 'В сети', all.filter(pc => pc.availability === 'online').length)}${filter('offline', 'Не в сети', all.filter(pc => pc.availability === 'offline').length)}${filter('unresponsive', 'Не отвечают', all.filter(pc => pc.availability === 'unresponsive').length)}${filter('pending', 'Ожидают', all.filter(pc => pc.registrationStatus === 'pending').length)}
      </div></div>
      ${visible.length ? `<div class="panel panel--table"><div class="table-wrap"><table class="table"><thead><tr><th>ПК</th><th>Аудитория</th><th>Связь</th><th>Регистрация</th><th>Клиент</th><th>Последний контакт</th><th class="actions-col">Действия</th></tr></thead><tbody>${rows}</tbody></table></div></div>` : empty('ПК по этому фильтру не найдены.')}`;
  }

  const batchFinal = new Set(['succeeded', 'failed', 'partial', 'cancelled', 'expired', 'timed_out']);
  const commandDone = new Set(['succeeded', 'failed', 'timed_out', 'cancelled', 'expired']);

  function renderCommands() {
    const batches = ctx.data.batches;
    const running = batches.filter(batch => !batchFinal.has(batch.status) && batch.status !== 'unknown').length;
    const good = batches.filter(batch => batch.status === 'succeeded').length;
    const needAttention = batches.filter(batch => ['failed', 'partial', 'unknown'].includes(batch.status)).length;
    const actions = '<button class="btn btn-primary" type="button" data-action="new-command">Новая команда</button><button class="btn btn-secondary" type="button" data-action="refresh">Обновить</button>';
    const rows = batches.map(batch => {
      const list = batch.commands || [];
      const done = list.filter(command => commandDone.has(command.status)).length;
      const progress = list.length ? Math.round(done * 100 / list.length) : 0;
      const counts = {};
      list.forEach(command => { counts[command.status] = (counts[command.status] || 0) + 1; });
      const summary = Object.entries(counts).map(([status, count]) => `${stateLabel(status)}: ${count}`).join(' · ');
      const active = !batchFinal.has(batch.status) && batch.status !== 'unknown';
      const canRetry = ['failed', 'partial', 'timed_out', 'expired', 'cancelled'].includes(batch.status);
      const controls = [
        active ? `<button class="btn btn-secondary btn-sm" type="button" data-action="cancel-batch" data-id="${esc(batch.id)}">Отменить</button>` : '',
        canRetry ? `<button class="btn btn-secondary btn-sm" type="button" data-action="retry-batch" data-id="${esc(batch.id)}">Повторить</button>` : '',
      ].filter(Boolean).join('') || '<span class="muted">—</span>';
      return `<tr>
        <td data-label="Создана"><time class="mono">${esc(fmtDate(batch.createdAt))}</time><span class="sub mono">${esc(shortId(batch.id))}</span></td>
        <td data-label="Команда"><span class="name">${esc(list[0]?.module || '—')}.${esc(list[0]?.action || '—')}</span><span class="sub">${esc(summary || 'нет получателей')}</span></td>
        <td data-label="Режим"><code class="mono">${esc(batch.mode)}</code><span class="sub">${list.length} получ.</span></td>
        <td data-label="Статус">${badge(batch.status)}<span class="bar bar--state" aria-hidden="true"><span style="width:${progress}%"></span></span><span class="sub mono">${done} / ${list.length}</span></td>
        <td data-label="Дата завершения"><time class="mono">${esc(fmtDate(batch.completedAt))}</time></td>
        <td data-label="Действия"><div class="row-actions">${controls}</div></td>
      </tr>`;
    }).join('');
    return `${pageHead('Команды', actions)}
      <div class="stats" role="list" aria-label="Сводка по командам">
        ${stat('Всего групп', batches.length, 'загружено последних 100')}
        ${stat('Выполняются', running, 'queued / running')}
        ${stat('Успешно', good, 'все получатели ответили')}
        ${stat('Требуют внимания', needAttention, 'failed / partial / unknown')}
      </div>
      <div class="section-head"><h2>Последние группы</h2></div>
      ${batches.length ? `<div class="panel panel--table"><div class="table-wrap"><table class="table"><thead><tr><th>Создана</th><th>Команда</th><th>Режим</th><th>Статус</th><th>Завершено</th><th>Действия</th></tr></thead><tbody>${rows}</tbody></table></div></div>` : empty('Команд пока нет. Создайте первую групповую операцию.')}`;
  }

  function renderPolicies() {
    const policies = ctx.data.policies;
    const actions = '<button class="btn btn-primary" type="button" data-action="new-policy">Новая политика</button><button class="btn btn-secondary" type="button" data-action="refresh">Обновить</button>';
    const cards = policies.map(policy => {
      const description = policy.description || 'Без описания';
      return `<article class="room-card">
        <div class="room-head"><span class="room-no">${esc(policy.type)}</span><span class="state state--muted">v${esc(policy.currentRevision)}</span></div>
        <h3 class="room-name">${esc(policy.name)}</h3>
        <p class="room-desc">${esc(description)}</p>
        <dl class="room-facts">
          <div><dt>схема</dt><dd>${esc(policy.schemaVersion ?? '—')}</dd></div>
          <div><dt>обновлена</dt><dd>${esc(fmtDate(policy.updatedAt))}</dd></div>
          <div><dt>sha256</dt><dd>${esc((policy.sha256 || '').slice(0, 12) || '—')}…</dd></div>
        </dl>
        <p class="panel-footnote" style="margin-top:14px">Параметры и назначения доступны через API политик.</p>
      </article>`;
    }).join('');
    return `${pageHead('Политики', actions)}
      <div class="stats stats--3" role="list" aria-label="Сводка по политикам">
        ${stat('Политики', policies.length, 'в реестре')}
        ${stat('Редакции', policies.reduce((sum, policy) => sum + (policy.currentRevision || 0), 0), 'суммарно')}
        ${stat('Типы', new Set(policies.map(policy => policy.type)).size, 'различных типов')}
      </div>
      <div class="section-head"><h2>Реестр политик</h2></div>
      ${policies.length ? `<div class="room-grid">${cards}</div>` : empty('Политик пока нет. Создайте первую политику.')}`;
  }

  function renderFiles() {
    const files = ctx.data.files;
    const actions = '<button class="btn btn-secondary" type="button" data-action="refresh">Обновить</button>';
    const rows = files.map(file => {
      const progress = file.sizeBytes ? Math.min(100, Math.round(file.bytesDone * 100 / file.sizeBytes)) : 0;
      return `<tr>
        <td data-label="Файл"><span class="name">${esc(file.fileName)}</span><span class="sub mono">${esc(shortId(file.id))}</span></td>
        <td data-label="Маршрут"><span class="name">${esc(pcName(file.senderWorkstationId))} → ${esc(pcName(file.recipientWorkstationId))}</span><span class="sub mono">${esc(file.transport)}</span></td>
        <td data-label="Размер">${esc(size(file.sizeBytes))}<span class="sub">${esc(fmtDate(file.createdAt))}</span></td>
        <td data-label="Статус">${badge(file.status)}<span class="bar bar--state" aria-hidden="true"><span style="width:${progress}%"></span></span><span class="sub mono">${progress}%</span></td>
        <td data-label="Хранить до"><time class="mono">${esc(fmtDate(file.expiresAt))}</time></td>
      </tr>`;
    }).join('');
    return `${pageHead('Файлы', actions)}
      <div class="stats stats--3" role="list" aria-label="Сводка по файлам">
        ${stat('Передачи', files.length, 'в списке')}
        ${stat('Завершено', files.filter(file => file.status === 'completed').length, 'успешные передачи')}
        ${stat('Активные', files.filter(file => ['awaiting_upload', 'awaiting_lan', 'ready', 'downloading', 'transferring', 'uploading'].includes(file.status)).length, 'ещё выполняются')}
      </div>
      <div class="section-head"><h2>Передачи файлов</h2></div>
      ${files.length ? `<div class="panel panel--table"><div class="table-wrap"><table class="table"><thead><tr><th>Файл</th><th>Маршрут</th><th>Размер</th><th>Статус</th><th>Хранить до</th></tr></thead><tbody>${rows}</tbody></table></div></div>` : empty('Передач файлов пока нет.')}`;
  }

  function auditBadge(result) {
    const map = { success: 'state--ok', failed: 'state--warn', failure: 'state--warn', warning: 'state--warn', requested: 'state--pending' };
    const text = { success: 'успешно', failed: 'ошибка', failure: 'ошибка', warning: 'предупреждение', requested: 'запрошено' }[result] || result || '—';
    return `<span class="state ${map[result] || 'state--muted'}">${esc(text)}</span>`;
  }

  function renderJournal() {
    if (ctx.user.role !== 'admin') return pageHead('Журнал');
    const audits = ctx.data.audits || [];
    const rows = audits.map(item => {
      const actor = item.actorType === 'user' ? (item.actorId ? userName(item.actorId) : 'пользователь') : item.actorType;
      const target = item.targetType ? `${item.targetType}: ${shortId(item.targetId)}` : '—';
      return `<tr>
        <td data-label="Время"><time class="mono">${esc(fmtDate(item.at))}</time></td>
        <td data-label="Кто"><span class="name">${esc(actor)}</span><span class="sub">${esc(item.actorRole || item.actorType)}</span></td>
        <td data-label="Действие"><code class="mono">${esc(item.action)}</code><span class="sub">${esc(target)}</span></td>
        <td data-label="Результат">${auditBadge(item.result)}${item.error ? `<span class="sub">${esc(item.error)}</span>` : ''}</td>
      </tr>`;
    }).join('');
    return `${pageHead('Журнал', '<button class="btn btn-secondary" type="button" data-action="refresh">Обновить</button>')}
      <div class="section-head"><h2>Аудит</h2></div>
      ${audits.length ? `<div class="panel panel--table"><div class="table-wrap"><table class="table"><thead><tr><th>Время</th><th>Кто</th><th>Действие</th><th>Результат</th></tr></thead><tbody>${rows}</tbody></table></div></div>` : empty('Записей аудита пока нет.')}`;
  }

  function renderStudents() {
    if (ctx.user.role !== 'admin') return pageHead('Студенты');
    const students = ctx.data.students || [];
    const activity = ctx.data.studentLogins || [];
    const today = new Date();
    today.setHours(0, 0, 0, 0);
    const logins = activity.filter(item => item.action === 'student.login' && item.result === 'success');
    const todayCount = logins.filter(item => item.at >= today.getTime()).length;
    const activeSessions = students.filter(item => item.activeSession).length;

    const activityRows = activity.map(item => {
      const details = item.details || {};
      const student = students.find(entry => entry.id === item.actorId);
      const who = details.displayName || student?.displayName || 'Неизвестный студент';
      const login = details.username || student?.username || '—';
      const eventName = item.action === 'student.logout' ? 'Выход' : 'Вход';
      return `<tr>
        <td data-label="Время"><time class="mono">${esc(fmtStamp(item.at))}</time></td>
        <td data-label="Студент"><span class="name">${esc(who)}</span><span class="sub mono">${esc(login)}</span></td>
        <td data-label="Событие"><span class="name">${eventName}</span></td>
        <td data-label="Результат">${auditBadge(item.result)}${item.error ? `<span class="sub mono">${esc(item.error)}</span>` : ''}</td>
        <td data-label="IP-адрес"><span class="mono">${esc(item.ip || '—')}</span></td>
      </tr>`;
    }).join('');

    const studentRows = students.map(student => {
      const action = student.status === 'active'
        ? `<button class="btn btn-danger btn-sm" type="button" data-action="disable-student" data-id="${esc(student.id)}">Отключить</button>`
        : `<button class="btn btn-secondary btn-sm" type="button" data-action="enable-student" data-id="${esc(student.id)}">Включить</button>`;
      return `<tr>
        <td data-label="Студент"><span class="name">${esc(student.displayName || student.username)}</span><span class="sub mono">${esc(student.id)}</span></td>
        <td data-label="Логин"><code class="mono">${esc(student.username)}</code></td>
        <td data-label="Статус">${badge(student.status)}<span class="sub">${student.activeSession ? 'сеанс активен' : 'активного сеанса нет'}</span></td>
        <td data-label="Последний вход"><time class="mono">${esc(fmtStamp(student.lastLoginAt))}</time></td>
        <td data-label="Действия"><div class="row-actions">${action}</div></td>
      </tr>`;
    }).join('');

    return `${pageHead('Студенты', '<button class="btn btn-primary" type="button" data-action="new-student">Добавить студента</button><button class="btn btn-secondary" type="button" data-action="refresh">Обновить</button>')}
      <div class="stats" role="list" aria-label="Сводка по студентам">
        ${stat('Профили', students.length, `${students.filter(student => student.status === 'active').length} активных`)}
        ${stat('Активные сеансы', activeSessions, 'действующий вход студента')}
        ${stat('Входов сегодня', todayCount, 'успешные входы')}
        ${stat('Последнее событие', activity.length ? fmtDate(activity[0].at) : '—', 'вход или выход')}
      </div>
      <p class="panel-footnote" style="margin:0 0 16px">Профили, активные сеансы, входы и выходы обновляются автоматически.</p>
      <div class="section-head"><h2>Входы и выходы студентов</h2></div>
      ${activity.length ? `<div class="panel panel--table"><div class="table-wrap"><table class="table"><thead><tr><th>Время</th><th>Студент</th><th>Событие</th><th>Результат</th><th>IP-адрес</th></tr></thead><tbody>${activityRows}</tbody></table></div></div>` : empty('Событий входа и выхода студентов пока нет.')}
      <div class="section-head"><h2>Профили студентов</h2></div>
      ${students.length ? `<div class="panel panel--table"><div class="table-wrap"><table class="table"><thead><tr><th>Студент</th><th>Логин</th><th>Статус</th><th>Последний вход</th><th class="actions-col">Действия</th></tr></thead><tbody>${studentRows}</tbody></table></div></div>` : empty('Профилей студентов пока нет. Добавьте первый профиль.')}`;
  }

  function deliveryLabel(status) {
    return { draft: 'ожидает файл', ready: 'отправлено', waiting: 'ожидает', delivered: 'доставлено',
      failed: 'ошибка', partial: 'частично', cancelled: 'отменено', expired: 'истекло' }[status] || status;
  }

  function formatBytes(bytes) {
    const value = Number(bytes) || 0;
    if (value < 1024) return value + ' Б';
    if (value < 1024 * 1024) return (value / 1024).toFixed(1).replace('.', ',') + ' КБ';
    return (value / 1024 / 1024).toFixed(1).replace('.', ',') + ' МБ';
  }

  function renderDeliveries() {
    const rows = ctx.data.deliveries.map(delivery => {
      const targets = delivery.targets || [];
      const recipients = targets.map(target =>
        `<span class="sub">${esc(target.displayName || target.workstationId)} — ${esc(deliveryLabel(target.status))}${target.error ? ' · ' + esc(target.error) : ''}</span>`
      ).join('') || '<span class="muted">нет получателей</span>';
      const attachment = delivery.attachment
        ? `<span class="sub">${esc(delivery.attachment.fileName)} · ${esc(formatBytes(delivery.attachment.sizeBytes))}${delivery.attachment.uploaded ? '' : ' · не загружен'}</span>`
        : '';
      const author = ctx.user.role === 'admin' ? userName(delivery.initiatorId)
        : delivery.initiatorId === ctx.user.id ? (ctx.user.displayName || ctx.user.username) : 'сотрудник';
      return `<tr>
        <td data-label="Создано"><time class="mono">${esc(fmtDate(delivery.createdAt))}</time></td>
        <td data-label="Автор">${esc(author)}</td>
        <td data-label="Сообщение"><span class="name">${esc(delivery.text || 'Файл')}</span>${attachment}</td>
        <td data-label="Получатели">${recipients}</td>
        <td data-label="Статус">${badge(deliveryLabel(delivery.status))}${delivery.retryOf ? `<span class="sub mono">повтор ${esc(shortId(delivery.retryOf))}</span>` : ''}</td>
      </tr>`;
    }).join('');
    return `${pageHead('Сообщения', '<button class="btn btn-secondary" type="button" data-action="refresh">Обновить</button>')}
      <p class="panel-footnote" style="margin:0 0 16px">Текст и вложения, отправленные преподавателями выбранным ПК.</p>
      ${rows ? `<div class="panel panel--table"><div class="table-wrap"><table class="table"><thead><tr><th>Создано</th><th>Автор</th><th>Сообщение</th><th>Получатели</th><th>Статус</th></tr></thead><tbody>${rows}</tbody></table></div></div>` : empty('Сообщений пока нет.')}`;
  }

  function staffStatusLabel(status) {
    return { uploading: 'загрузка на сервер', ready: 'на сервере · ожидает получателя', downloaded: 'доставлено',
      expired: 'истекло', cancelled: 'отменено' }[status] || status;
  }

  function renderStaffFiles() {
    const inbox = ctx.data.staffInbox || [];
    const outbox = ctx.data.staffOutbox || [];
    const row = (item, incoming) => {
      const person = incoming ? (item.senderName || 'Сотрудник') : (item.recipientName || 'Сотрудник');
      const downloadable = item.status === 'ready' || item.status === 'downloaded';
      const actions = [
        downloadable ? `<button class="btn btn-secondary btn-sm" type="button" data-action="download-staff-file" data-id="${esc(item.id)}" data-name="${esc(item.fileName)}">Скачать</button>` : '',
        !incoming && item.state === 'ready' ? `<button class="btn btn-danger btn-sm" type="button" data-action="cancel-staff-file" data-id="${esc(item.id)}">Отменить</button>` : '',
      ].filter(Boolean).join('') || '<span class="muted">—</span>';
      return `<tr>
        <td data-label="${incoming ? 'От кого' : 'Кому'}"><span class="name">${esc(person)}</span><span class="sub">${esc(fmtStamp(item.createdAt))}</span></td>
        <td data-label="Файл"><span class="name">${esc(item.fileName)}</span><span class="sub">${esc(formatBytes(item.sizeBytes))}${item.comment ? ' · ' + esc(item.comment) : ''}</span></td>
        <td data-label="Статус">${badge(item.status)}${item.downloadedAt ? `<span class="sub">скачано ${esc(fmtStamp(item.downloadedAt))}</span>` : ''}</td>
        <td data-label="Действия"><div class="row-actions">${actions}</div></td>
      </tr>`;
    };
    const table = (items, incoming) => items.length
      ? `<div class="panel panel--table"><div class="table-wrap"><table class="table"><thead><tr><th>${incoming ? 'От кого' : 'Кому'}</th><th>Файл</th><th>Статус</th><th class="actions-col">Действия</th></tr></thead><tbody>${items.map(item => row(item, incoming)).join('')}</tbody></table></div></div>`
      : empty(incoming ? 'Входящих файлов пока нет.' : 'Вы ещё не отправляли файлы сотрудникам.');
    const actions = `<button class="btn btn-primary" type="button" data-action="new-staff-file">Отправить файл</button><button class="btn btn-secondary" type="button" data-action="refresh">Обновить</button>`;
    return `${pageHead('Сотрудникам', actions)}
      <p class="panel-footnote" style="margin:0 0 16px">Файлы хранятся на сервере и доступны только отправителю, получателю и администратору.</p>
      <div class="section-head"><h2>Входящие</h2><span class="n">${inbox.length}</span></div>
      ${table(inbox, true)}
      <div class="section-head" style="margin-top:24px"><h2>Исходящие</h2><span class="n">${outbox.length}</span></div>
      ${table(outbox, false)}`;
  }

  function renderEmployees() {
    const users = ctx.data.users || [];
    const rows = users.map(user => {
      const rooms = (user.classroomIds || []).map(roomName).join(', ') || '—';
      const active = user.status === 'active' && !user.deletedAt;
      const purge = user.id === ctx.user.id ? '' : `<button class="btn btn-danger btn-sm" type="button" data-action="purge-employee" data-id="${esc(user.id)}">Удалить навсегда</button>`;
      const action = `<div class="row-actions"><button class="btn btn-secondary btn-sm" type="button" data-action="edit-employee" data-id="${esc(user.id)}">Изменить</button>
        <button class="btn ${active ? 'btn-danger' : 'btn-secondary'} btn-sm" type="button" data-action="${active ? 'disable-employee' : 'enable-employee'}" data-id="${esc(user.id)}">${active ? 'Отключить' : 'Включить'}</button>${purge}</div>`;
      return `<tr>
        <td data-label="Сотрудник"><span class="name">${esc(user.displayName || user.username)}</span><span class="sub mono">${esc(user.username)}</span></td>
        <td data-label="Роль">${user.role === 'admin' ? 'Администратор' : 'Преподаватель'}</td>
        <td data-label="Аудитории">${esc(rooms)}</td>
        <td data-label="Статус">${badge(active ? 'active' : 'disabled')}</td>
        <td data-label="Последний вход"><time class="mono">${esc(fmtStamp(user.lastLoginAt))}</time></td>
        <td data-label="Действия">${action}</td>
      </tr>`;
    }).join('');
    return `${pageHead('Сотрудники', '<button class="btn btn-primary" type="button" data-action="new-employee">Добавить преподавателя</button><button class="btn btn-secondary" type="button" data-action="refresh">Обновить</button>')}
      <p class="panel-footnote" style="margin:0 0 16px">Учётные записи преподавателей и администраторов. Начальный пароль передаётся сотруднику вне панели.</p>
      ${users.length ? `<div class="panel panel--table"><div class="table-wrap"><table class="table"><thead><tr><th>Сотрудник</th><th>Роль</th><th>Аудитории</th><th>Статус</th><th>Последний вход</th><th class="actions-col">Действия</th></tr></thead><tbody>${rows}</tbody></table></div></div>` : empty('Сотрудников пока нет.')}`;
  }

  function roomLayoutSvg(room) {
    const layout = room.layout;
    if (!layout || layout.schemaVersion !== 3) return '<p class="empty-state">Схема ещё не создана в редакторе.</p>';
    const width = Number(room.width), height = Number(room.height);
    if (!(width > 0) || !(height > 0)) return '<p class="empty-state">Некорректный размер аудитории.</p>';
    const color = value => /^#[0-9a-f]{6}$/i.test(value || '') ? value : '#264e4d';
    const groups = Array.isArray(layout.groups) ? layout.groups : [];
    const groupFor = id => groups.filter(group => Array.isArray(group.workstationIds) && group.workstationIds.includes(id));
    const objects = Array.isArray(layout.objects) ? layout.objects : [];
    const parts = [`<rect x="2" y="2" width="${width - 4}" height="${height - 4}" fill="#fff" stroke="#294c4c" stroke-width="4"/>`];
    const openings = objects.filter(item => item && item.type === 'opening');
    openings.forEach(item => {
      const offset = Number(item.offset), length = Number(item.length);
      if (!Number.isFinite(offset) || !Number.isFinite(length)) return;
      const horizontal = item.edge === 'top' || item.edge === 'bottom';
      const x1 = horizontal ? offset - length / 2 : item.edge === 'left' ? 0 : width;
      const x2 = horizontal ? offset + length / 2 : x1;
      const y1 = horizontal ? (item.edge === 'top' ? 0 : height) : offset - length / 2;
      const y2 = horizontal ? y1 : offset + length / 2;
      parts.push(`<line x1="${x1}" y1="${y1}" x2="${x2}" y2="${y2}" stroke="#fff" stroke-width="12"/>`);
      parts.push(`<line x1="${x1}" y1="${y1}" x2="${x2}" y2="${y2}" stroke="${item.opening === 'window' ? '#317b94' : '#264e4d'}" stroke-width="${item.opening === 'window' ? 6 : 3}"/>`);
      if (item.opening === 'door') {
        const leaf = Math.min(length, width / 6);
        parts.push(`<path d="M ${x1} ${y1} l 0 ${leaf}" fill="none" stroke="#264e4d" stroke-width="3"/>`);
      }
    });
    objects.filter(item => item && item.type === 'line').forEach(item => {
      if (!Array.isArray(item.points) || item.points.length < 2) return;
      const points = item.points.map(point => `${Number(point[0])},${Number(point[1])}`).join(' ');
      parts.push(item.line === 'passage'
        ? `<polyline points="${points}" fill="none" stroke="#b7cfcc" stroke-width="${Number(item.width) || 24}" stroke-linecap="round" stroke-linejoin="round" opacity=".65"/>`
        : `<polyline points="${points}" fill="none" stroke="#4e6665" stroke-width="2" stroke-dasharray="7 5"/>`);
    });
    objects.filter(item => item && item.type === 'piece').forEach(item => {
      const x = Number(item.x), y = Number(item.y), w = Number(item.w), h = Number(item.h), r = Number(item.rotation) || 0;
      const label = esc(item.label || '');
      parts.push(`<g transform="rotate(${r} ${x} ${y})">${item.shape === 'ellipse'
        ? `<ellipse cx="${x}" cy="${y}" rx="${w / 2}" ry="${h / 2}" fill="#f2f6f5" stroke="#7f9694" stroke-width="2"/>`
        : `<rect x="${x - w / 2}" y="${y - h / 2}" width="${w}" height="${h}" rx="4" fill="#f2f6f5" stroke="#7f9694" stroke-width="2"/>`}
        <text x="${x}" y="${y}" text-anchor="middle" dominant-baseline="middle" font-size="13" fill="#294c4c">${label}</text></g>`);
    });
    objects.filter(item => item && item.type === 'workstation').forEach(item => {
      const x = Number(item.x), y = Number(item.y), r = Number(item.rotation) || 0;
      const w = 64, h = 36, memberships = groupFor(item.workstationId);
      const pc = ctx.data.workstations.find(candidate => candidate.id === item.workstationId);
      const label = esc((pc?.displayName || pc?.name || item.workstationId || 'ПК').slice(0, 12));
      const stroke = memberships.length ? color(memberships[0].color) : '#496c6a';
      const dots = memberships.map((group, index) => `<circle cx="${x - w / 2 + 8 + index * 10}" cy="${y + h / 2 - 6}" r="3" fill="${color(group.color)}"/>`).join('');
      parts.push(`<g transform="rotate(${r} ${x} ${y})"><rect x="${x - w / 2}" y="${y - h / 2}" width="${w}" height="${h}" rx="7" fill="#eef6f4" stroke="${stroke}" stroke-width="${memberships.length ? 3 : 1.5}"/><text x="${x}" y="${y - 2}" text-anchor="middle" dominant-baseline="middle" font-size="12" fill="#173a39">${label}</text>${dots}</g>`);
    });
    const legend = groups.map(group => `<span style="display:inline-flex;align-items:center;gap:6px;margin-right:14px"><i style="width:10px;height:10px;border-radius:2px;background:${color(group.color)}"></i>${esc(group.name)}</span>`).join('');
    return `<div style="overflow:auto;max-height:68vh"><svg viewBox="0 0 ${width} ${height}" role="img" aria-label="Схема аудитории" style="display:block;width:100%;min-width:520px;height:auto">${parts.join('')}</svg></div>${legend ? `<p class="panel-footnote">${legend}</p>` : ''}`;
  }

  function render() {
    if (!ctx.user) return;
    const renderers = { classrooms: renderClassrooms, workstations: renderWorkstations, commands: renderCommands, policies: renderPolicies, files: renderFiles, students: renderStudents, employees: renderEmployees, deliveries: renderDeliveries, 'staff-files': renderStaffFiles, journal: renderJournal };
    el('loading-note').hidden = true;
    el('view-root').innerHTML = (renderers[ctx.view] || renderClassrooms)();
  }

  function newKey(prefix) {
    const value = crypto.randomUUID ? crypto.randomUUID() : Date.now().toString(36) + '-' + Math.random().toString(36).slice(2);
    return prefix + '-' + value;
  }

  function attachModalForm(handler) {
    const form = el('modal-form');
    if (!form) return;
    form.addEventListener('submit', async event => {
      event.preventDefault();
      const submit = form.querySelector('button[type="submit"]');
      const errorNode = form.querySelector('.form-error');
      if (submit) submit.disabled = true;
      if (errorNode) errorNode.hidden = true;
      try {
        const message = await handler(form);
        if (message) {
          closeModal();
          toast(message);
          await loadAll(true);
        }
      } catch (error) {
        if (errorNode) { errorNode.hidden = false; errorNode.textContent = error.message; }
        else toast(error.message, true);
      } finally {
        if (submit) submit.disabled = false;
      }
    });
  }

  function modalActions(label = 'Сохранить', extra = '') {
    return `<p class="form-error" role="alert" hidden></p><div class="modal-actions">${extra}<button class="btn btn-secondary" type="button" data-close-modal>Отмена</button><button class="btn btn-primary" type="submit">${esc(label)}</button></div>`;
  }

  function showClassroomModal() {
    modalBase('Новая аудитория', 'Название, номер и размеры рабочей области.', `<form id="modal-form">
      <div class="field"><label for="room-name">Название</label><input id="room-name" name="name" type="text" maxlength="128" required placeholder="Информатика"></div>
      <div class="field"><label for="room-number">Номер</label><input id="room-number" name="number" type="text" maxlength="32" required placeholder="204"></div>
      <div class="field-row">
        <div class="field"><label for="room-width">Ширина</label><input id="room-width" name="width" type="number" min="100" max="10000" value="1200" required></div>
        <div class="field"><label for="room-height">Высота</label><input id="room-height" name="height" type="number" min="100" max="10000" value="800" required></div>
      </div>
      ${modalActions('Создать')}
    </form>`);
    attachModalForm(async form => {
      const data = new FormData(form);
      await api('classrooms', {
        method: 'POST',
        body: { name: String(data.get('name') || '').trim(), number: String(data.get('number') || '').trim(), width: Number(data.get('width')), height: Number(data.get('height')), layout: { objects: [] } },
      });
      return 'Аудитория создана';
    });
  }

  function showCommandModal() {
    const pcs = ctx.data.workstations.filter(pc => pc.registrationStatus === 'active' && pc.adminStatus === 'active');
    const rooms = ctx.data.classrooms;
    const pcOptions = pcs.map(pc => `<option value="${esc(pc.id)}">${esc(pc.displayName || pc.name)}${pc.classroomId ? ' · ' + esc(roomName(pc.classroomId)) : ''}</option>`).join('');
    const roomOptions = rooms.map(room => `<option value="${esc(room.id)}">${esc(room.number)} · ${esc(room.name)}</option>`).join('');
    const requestKey = newKey('ui-command');
    modalBase('Новая команда', 'Адресат, действие и режим доставки.', `<form id="modal-form">
      <div class="field"><label for="cmd-pcs">ПК</label><select id="cmd-pcs" multiple size="5" ${pcs.length ? '' : 'disabled'}>${pcOptions || '<option disabled>Нет активных ПК</option>'}</select></div>
      <div class="field"><label for="cmd-rooms">Аудитории</label><select id="cmd-rooms" multiple size="4" ${rooms.length ? '' : 'disabled'}>${roomOptions || '<option disabled>Нет аудиторий</option>'}</select></div>
      <div class="field"><label class="check"><input id="cmd-all" type="checkbox"> Все доступные аудитории</label></div>
      <div class="field-row">
        <div class="field"><label for="cmd-module">Модуль</label><input id="cmd-module" name="module" type="text" value="test" maxlength="64" required></div>
        <div class="field"><label for="cmd-action">Действие</label><input id="cmd-action" name="action" type="text" value="ping" maxlength="96" required></div>
      </div>
      <div class="field"><label for="cmd-params">Параметры JSON</label><textarea id="cmd-params" name="parameters" spellcheck="false">{}</textarea></div>
      <div class="field-row">
        <div class="field"><label for="cmd-mode">Режим</label><select id="cmd-mode" name="mode"><option value="immediate">immediate</option><option value="deferred">deferred</option></select></div>
        <div class="field"><label for="cmd-ttl">Срок, секунд</label><input id="cmd-ttl" name="ttlSeconds" type="number" min="1" max="2592000" value="300" required></div>
      </div>
      ${modalActions('Отправить')}
    </form>`);
    attachModalForm(async form => {
      const pcsSelected = Array.from(el('cmd-pcs').selectedOptions).filter(option => option.value).map(option => option.value);
      const roomsSelected = Array.from(el('cmd-rooms').selectedOptions).filter(option => option.value).map(option => option.value);
      const allAllowed = el('cmd-all').checked;
      if (!pcsSelected.length && !roomsSelected.length && !allAllowed) throw new Error('Выберите хотя бы один ПК, аудиторию или «Все доступные».');
      let parameters;
      try { parameters = JSON.parse(el('cmd-params').value || '{}'); }
      catch { throw new Error('Параметры должны быть корректным JSON.'); }
      if (!parameters || Array.isArray(parameters) || typeof parameters !== 'object') throw new Error('Параметры должны быть JSON-объектом.');
      const result = await api('commands', {
        method: 'POST',
        body: {
          mode: el('cmd-mode').value, module: el('cmd-module').value.trim(), action: el('cmd-action').value.trim(), parameters,
          targets: { workstationIds: pcsSelected, classroomIds: roomsSelected, allAllowed },
          ttlSeconds: Number(el('cmd-ttl').value), idempotencyKey: requestKey,
        },
      });
      setTimeout(() => { if (ctx.user && !el('modal').open) loadAll(true); }, 1500);
      return `Команда создана: ${result.commands.length} получател${result.commands.length === 1 ? 'ь' : 'ей'}`;
    });
  }

  function showPolicyModal() {
    modalBase('Новая политика', 'Тип, имя и параметры JSON. Сервер сохранит первую редакцию.', `<form id="modal-form">
      <div class="field"><label for="policy-type">Тип</label><input id="policy-type" name="type" type="text" maxlength="64" required placeholder="exam-mode"></div>
      <div class="field"><label for="policy-name">Название</label><input id="policy-name" name="name" type="text" maxlength="128" required placeholder="Режим экзамена"></div>
      <div class="field"><label for="policy-desc">Описание</label><input id="policy-desc" name="description" type="text" maxlength="2000" placeholder="Необязательно"></div>
      <div class="field"><label for="policy-params">Параметры JSON</label><textarea id="policy-params" name="parameters" spellcheck="false">{}</textarea></div>
      ${modalActions('Создать')}
    </form>`);
    attachModalForm(async form => {
      let parameters;
      try { parameters = JSON.parse(el('policy-params').value || '{}'); }
      catch { throw new Error('Параметры должны быть корректным JSON.'); }
      if (!parameters || Array.isArray(parameters) || typeof parameters !== 'object') throw new Error('Параметры должны быть JSON-объектом.');
      await api('policies', {
        method: 'POST',
        body: { type: el('policy-type').value.trim(), name: el('policy-name').value.trim(), description: el('policy-desc').value.trim(), parameters, schemaVersion: 1 },
      });
      return 'Политика создана';
    });
  }

  function showStudentModal() {
    modalBase('Новый студент', 'Профиль для входа в клиенте студента.', `<form id="modal-form">
      <div class="field"><label for="student-username">Логин</label><input id="student-username" name="username" type="text" minlength="3" maxlength="64" pattern="[A-Za-z0-9_.\\-]+" required autocomplete="off" placeholder="student01"></div>
      <div class="field"><label for="student-name">Имя и фамилия</label><input id="student-name" name="displayName" type="text" maxlength="128" required placeholder="Анна Студентова"></div>
      <div class="field"><label for="student-secret">Пароль</label><input id="student-secret" name="password" type="password" minlength="8" maxlength="256" required autocomplete="new-password"></div>
      <p class="panel-footnote">Передайте студенту логин и пароль. Войти с ними в панель администратора нельзя.</p>
      ${modalActions('Создать')}
    </form>`);
    attachModalForm(async form => {
      const data = new FormData(form);
      await api('students', {
        method: 'POST',
        body: {
          username: String(data.get('username') || '').trim(),
          displayName: String(data.get('displayName') || '').trim(),
          password: String(data.get('password') || ''),
        },
      });
      return 'Профиль студента создан';
    });
  }

  function showRoomLayout(roomId) {
    const room = ctx.data.classrooms.find(item => item.id === roomId);
    if (!room) return;
    modalBase(`${room.number} · ${room.name}`, '', roomLayoutSvg(room));
  }

  function showEmployeeModal(userId) {
    const user = userId ? ctx.data.users.find(item => item.id === userId) : null;
    const rooms = ctx.data.classrooms.map(room => {
      const selected = user && (user.classroomIds || []).includes(room.id) ? 'selected' : '';
      return `<option value="${esc(room.id)}" ${selected}>${esc(room.number)} · ${esc(room.name)}</option>`;
    }).join('');
    modalBase(user ? 'Профиль сотрудника' : 'Новый преподаватель', '', `<form id="modal-form">
      <div class="field"><label for="employee-username">Логин</label><input id="employee-username" name="username" type="text" minlength="3" maxlength="64" pattern="[A-Za-z0-9_.\\-]+" required autocomplete="off" value="${esc(user?.username || '')}" ${user ? 'readonly' : ''}></div>
      <div class="field"><label for="employee-name">Имя</label><input id="employee-name" name="displayName" type="text" maxlength="128" required value="${esc(user?.displayName || '')}"></div>
      <div class="field-row">
        <div class="field"><label for="employee-role">Роль</label><select id="employee-role" name="role"><option value="teacher" ${user?.role === 'admin' ? '' : 'selected'}>Преподаватель</option><option value="admin" ${user?.role === 'admin' ? 'selected' : ''}>Администратор</option></select></div>
        <div class="field"><label for="employee-secret">Пароль${user ? '' : ' *'}</label><input id="employee-secret" name="password" type="password" minlength="8" maxlength="256" autocomplete="new-password" ${user ? '' : 'required'}></div>
      </div>
      <div class="field"><label for="employee-rooms">Аудитории преподавателя</label><select id="employee-rooms" multiple size="5">${rooms || '<option disabled>Нет аудиторий</option>'}</select></div>
      <p class="panel-footnote">Для администратора список аудиторий не применяется. Пароль не показывается после сохранения.</p>
      ${modalActions(user ? 'Сохранить' : 'Создать')}
    </form>`);
    attachModalForm(async form => {
      const secret = String(new FormData(form).get('password') || '');
      const body = {
        displayName: el('employee-name').value.trim(),
        role: el('employee-role').value,
        classroomIds: Array.from(el('employee-rooms').selectedOptions).map(option => option.value),
      };
      if (secret) body.password = secret;
      if (user) {
        await api('users/' + encodeURIComponent(user.id), { method: 'PATCH', body });
        return 'Профиль сотрудника сохранён';
      }
      body.username = el('employee-username').value.trim();
      await api('users', { method: 'POST', body });
      return 'Профиль преподавателя создан';
    });
  }

  function showRegistrationKeyModal() {
    if (!ctx.data.classrooms.length) { toast('Сначала создайте аудиторию', true); return; }
    const options = ctx.data.classrooms.map(room => `<option value="${esc(room.id)}">${esc(room.number)} · ${esc(room.name)}</option>`).join('');
    modalBase('Ключ регистрации', 'Ключ активирует новый ПК в выбранной аудитории.', `<form id="modal-form">
      <div class="field"><label for="key-room">Аудитория</label><select id="key-room" name="classroomId" required>${options}</select></div>
      <div class="field-row">
        <div class="field"><label for="key-ttl">Срок действия, секунд</label><input id="key-ttl" name="ttlSeconds" type="number" min="60" max="2592000" value="3600" required></div>
        <div class="field"><label for="key-uses">Максимум ПК</label><input id="key-uses" name="maxUses" type="number" min="1" max="10000" value="1" required></div>
      </div>
      ${modalActions('Создать ключ')}
    </form>`);
    attachModalForm(async form => {
      const result = await api('registration-keys', {
        method: 'POST', body: { classroomId: el('key-room').value, ttlSeconds: Number(el('key-ttl').value), maxUses: Number(el('key-uses').value) },
      });
      el('modal-title').textContent = 'Ключ создан';
      el('modal-body').innerHTML = `<pre class="code-box" id="new-registration-key">${esc(result.key)}</pre>
        <div class="modal-actions"><button class="btn btn-secondary" type="button" data-copy-key="${esc(result.key)}">Скопировать</button><button class="btn btn-primary" type="button" data-close-modal>Готово</button></div>`;
      return null;
    });
  }

  function showApproveModal(pcId) {
    const pc = ctx.data.workstations.find(item => item.id === pcId);
    if (!pc) return;
    if (!ctx.data.classrooms.length) { toast('Сначала создайте аудиторию', true); return; }
    const options = ctx.data.classrooms.map(room => `<option value="${esc(room.id)}" ${room.id === pc.classroomId ? 'selected' : ''}>${esc(room.number)} · ${esc(room.name)}</option>`).join('');
    modalBase('Принять ПК в аудиторию', pc.displayName || pc.name, `<form id="modal-form">
      <div class="field"><label for="approve-room">Аудитория</label><select id="approve-room" name="classroomId" required>${options}</select></div>
      ${modalActions('Принять в аудиторию')}
    </form>`);
    attachModalForm(async () => {
      await api('workstations/' + encodeURIComponent(pcId) + '/claim', { method: 'POST', body: { classroomId: el('approve-room').value } });
      return 'ПК принят в аудиторию';
    });
  }

  function uploadStaffFile(id, file) {
    return new Promise((resolve, reject) => {
      const xhr = new XMLHttpRequest();
      xhr.open('PUT', '/api/v1/staff-transfers/' + encodeURIComponent(id) + '/content');
      xhr.setRequestHeader('Authorization', 'Bearer ' + ctx.auth);
      xhr.setRequestHeader('Content-Type', 'application/octet-stream');
      const submit = el('modal-form')?.querySelector('button[type="submit"]');
      if (submit) submit.textContent = 'Загрузка на сервер: 0%';
      xhr.upload.onprogress = event => {
        if (event.lengthComputable && submit) submit.textContent = `Загрузка на сервер: ${Math.round(event.loaded * 100 / event.total)}%`;
      };
      xhr.onload = () => {
        if (xhr.status >= 200 && xhr.status < 300) { resolve(); return; }
        let message = `Не удалось загрузить файл на сервер (${xhr.status})`;
        try {
          const payload = JSON.parse(xhr.responseText);
          if (payload?.error?.message) message = payload.error.message;
        } catch { /* ответ не JSON */ }
        if (xhr.status === 401) expireSession();
        reject(new Error(message));
      };
      xhr.onerror = () => reject(new Error('Не удалось загрузить файл на сервер'));
      xhr.send(file);
    });
  }

  async function downloadStaffFile(id, fileName) {
    const response = await fetch('/api/v1/staff-transfers/' + encodeURIComponent(id) + '/content', {
      headers: { Authorization: 'Bearer ' + ctx.auth },
    });
    if (!response.ok) {
      let message = `Не удалось скачать файл (${response.status})`;
      try {
        const payload = await response.json();
        if (payload?.error?.message) message = payload.error.message;
      } catch { /* ответ не JSON */ }
      if (response.status === 401) expireSession();
      throw new Error(message);
    }
    const blob = await response.blob();
    const url = URL.createObjectURL(blob);
    const link = document.createElement('a');
    link.href = url;
    link.download = fileName || 'file';
    document.body.appendChild(link);
    link.click();
    link.remove();
    setTimeout(() => URL.revokeObjectURL(url), 1500);
  }

  function showStaffFileModal() {
    const directory = ctx.data.staffDirectory || [];
    if (!directory.length) { toast('Нет других активных сотрудников для отправки', true); return; }
    const options = directory.map(user => `<option value="${esc(user.id)}">${esc(user.displayName || user.role)} · ${esc(roleText(user.role))}</option>`).join('');
    modalBase('Файл сотруднику', 'Файл будет загружен на сервер и доступен только получателю, отправителю и администратору.', `<form id="modal-form">
      <div class="field"><label for="staff-recipient">Получатель</label><select id="staff-recipient" name="recipientId" required>${options}</select></div>
      <div class="field"><label for="staff-comment">Комментарий</label><textarea id="staff-comment" name="comment" maxlength="2000" rows="3" placeholder="Необязательно"></textarea></div>
      <div class="field"><label for="staff-file">Файл</label><input id="staff-file" name="file" type="file" required></div>
      <p class="form-hint">После загрузки файл ожидает получателя и будет удалён по истечении срока хранения.</p>
      ${modalActions('Отправить файл')}
    </form>`);
    attachModalForm(async () => {
      const file = el('staff-file')?.files?.[0];
      if (!file) throw new Error('Выберите файл');
      const metadata = await api('staff-transfers', {
        method: 'POST',
        body: { recipientId: el('staff-recipient').value, comment: el('staff-comment').value.trim(), fileName: file.name, sizeBytes: file.size },
      });
      try {
        await uploadStaffFile(metadata.id, file);
      } catch (error) {
        try { await api('staff-transfers/' + encodeURIComponent(metadata.id) + '/cancel', { method: 'POST' }); } catch { /* уже истекла или удалена */ }
        throw error;
      }
      return 'Файл отправлен сотруднику';
    });
  }

  async function handleAction(action, data, button) {
    if (!action) return;
    if (action === 'pc-filter') { ctx.pcFilter = data.filter || 'all'; render(); return; }
    if (action === 'refresh') { if (button) button.disabled = true; await loadAll(); if (button) button.disabled = false; return; }
    if (action === 'new-classroom') { showClassroomModal(); return; }
    if (action === 'room-layout') { showRoomLayout(data.id); return; }
    if (action === 'delete-classroom') {
      const room = ctx.data.classrooms.find(item => item.id === data.id);
      if (!room || !confirm(`Удалить аудиторию «${room.name}»? Она будет скрыта и может быть восстановлена.`)) return;
      await api('classrooms/' + encodeURIComponent(room.id), { method: 'DELETE' });
      toast('Аудитория удалена');
      await loadAll(true);
      return;
    }
    if (action === 'purge-classroom') {
      const room = ctx.data.classrooms.find(item => item.id === data.id);
      if (!room || !confirm(`Удалить аудиторию «${room.name}» навсегда из базы данных? Схема, ключи и все ПК этой аудитории, их команды и телеметрия будут удалены; восстановить нельзя.`)) return;
      await api('classrooms/' + encodeURIComponent(room.id) + '/permanent', { method: 'DELETE' });
      toast('Аудитория удалена навсегда');
      await loadAll(true);
      return;
    }
    if (action === 'new-employee') { showEmployeeModal(); return; }
    if (action === 'edit-employee') { showEmployeeModal(data.id); return; }
    if (action === 'disable-employee') {
      const user = ctx.data.users.find(item => item.id === data.id);
      if (!user || !confirm(`Отключить профиль «${user.displayName || user.username}»?`)) return;
      await api('users/' + encodeURIComponent(user.id), { method: 'PATCH', body: { status: 'disabled' } });
      toast('Профиль отключён');
      await loadAll(true);
      return;
    }
    if (action === 'enable-employee') {
      await api('users/' + encodeURIComponent(data.id), { method: 'PATCH', body: { status: 'active' } });
      toast('Профиль включён');
      await loadAll(true);
      return;
    }
    if (action === 'purge-employee') {
      const user = ctx.data.users.find(item => item.id === data.id);
      if (!user || user.id === ctx.user.id) return;
      if (!confirm(`Удалить сотрудника «${user.displayName || user.username}» навсегда из базы данных? Связанные сессии, ключи, команды и доставки будут удалены; восстановить нельзя.`)) return;
      await api('users/' + encodeURIComponent(user.id) + '/permanent', { method: 'DELETE' });
      toast('Сотрудник удалён навсегда');
      await loadAll(true);
      return;
    }
    if (action === 'new-student') { showStudentModal(); return; }
    if (action === 'new-staff-file') { showStaffFileModal(); return; }
    if (action === 'download-staff-file') {
      await downloadStaffFile(data.id, data.name || 'file');
      toast('Файл скачан');
      await loadAll(true);
      return;
    }
    if (action === 'cancel-staff-file') {
      if (!confirm('Отменить передачу файла сотруднику?')) return;
      await api('staff-transfers/' + encodeURIComponent(data.id) + '/cancel', { method: 'POST' });
      toast('Передача отменена');
      await loadAll(true);
      return;
    }
    if (action === 'new-command') { showCommandModal(); return; }
    if (action === 'new-policy') { showPolicyModal(); return; }
    if (action === 'registration-key') { showRegistrationKeyModal(); return; }
    if (action === 'approve-pc') { showApproveModal(data.id); return; }
    if (action === 'revoke-pc') {
      const pc = ctx.data.workstations.find(item => item.id === data.id);
      if (!pc || !confirm(`Отозвать доступ ПК «${pc.displayName || pc.name}»?`)) return;
      await api('workstations/' + encodeURIComponent(pc.id), { method: 'PATCH', body: { registrationStatus: 'revoked' } });
      toast('Доступ ПК отозван');
      await loadAll(true);
      return;
    }
    if (action === 'enable-pc') {
      await api('workstations/' + encodeURIComponent(data.id), { method: 'PATCH', body: { registrationStatus: 'active', adminStatus: 'active' } });
      toast('Доступ ПК разрешён');
      await loadAll(true);
      return;
    }
    if (action === 'disable-student') {
      const student = ctx.data.students.find(item => item.id === data.id);
      if (!student || !confirm(`Отключить профиль студента «${student.displayName || student.username}»?`)) return;
      await api('students/' + encodeURIComponent(student.id), { method: 'PATCH', body: { status: 'disabled' } });
      toast('Профиль студента отключён');
      await loadAll(true);
      return;
    }
    if (action === 'enable-student') {
      await api('students/' + encodeURIComponent(data.id), { method: 'PATCH', body: { status: 'active' } });
      toast('Профиль студента включён');
      await loadAll(true);
      return;
    }
    if (action === 'acquire-lease') {
      await api('classrooms/' + encodeURIComponent(data.id) + '/lease', { method: 'POST', body: { ttlSeconds: 300 } });
      toast('Управление аудиторией получено на 5 минут');
      await loadAll(true);
      return;
    }
    if (action === 'release-lease') {
      await api('classrooms/' + encodeURIComponent(data.id) + '/lease', { method: 'DELETE' });
      toast('Управление аудиторией освобождено');
      await loadAll(true);
      return;
    }
    if (action === 'force-release') {
      if (!confirm('Снять аренду аудитории с преподавателя?')) return;
      await api('classrooms/' + encodeURIComponent(data.id) + '/lease/force-release', { method: 'POST' });
      toast('Аренда снята');
      await loadAll(true);
      return;
    }
    if (action === 'cancel-batch') {
      if (!confirm('Отменить незавершённые команды этой группы?')) return;
      const result = await api('batches/' + encodeURIComponent(data.id) + '/cancel', { method: 'POST' });
      toast(result.errors?.length ? `Отменено: ${result.cancelled}; не удалось: ${result.errors.length}` : `Отменено команд: ${result.cancelled}`);
      await loadAll(true);
      return;
    }
    if (action === 'retry-batch') {
      if (!confirm('Повторить неуспешные команды этой группы?')) return;
      await api('batches/' + encodeURIComponent(data.id) + '/retry', { method: 'POST', body: { idempotencyKey: newKey('ui-retry') } });
      toast('Повторная группа создана');
      await loadAll(true);
      return;
    }
  }

  function bindStaticHandlers() {
    el('login-form').addEventListener('submit', async event => {
      event.preventDefault();
      const button = el('login-submit');
      const error = el('login-error');
      error.hidden = true;
      button.disabled = true;
      try {
        const result = await api('auth/login', { method: 'POST', anon: true, body: { username: el('login-user').value.trim(), password: el('login-pass').value } });
        ctx.auth = result.token;
        sessionStorage.setItem(AUTH_KEY, result.token);
        ctx.user = result.user;
        await enterApp();
      } catch (failure) {
        error.hidden = false;
        error.textContent = failure.message;
        el('login-pass').focus();
      } finally {
        button.disabled = false;
      }
    });
    el('logout-button').addEventListener('click', async () => {
      try { await api('auth/logout', { method: 'POST' }); } catch { /* сессия уже могла истечь */ }
      ctx.auth = '';
      ctx.user = null;
      sessionStorage.removeItem(AUTH_KEY);
      showLogin('Вы вышли из системы.');
    });
    el('view-root').addEventListener('click', async event => {
      const copy = event.target.closest('[data-copy-key]');
      if (copy) {
        try { await navigator.clipboard.writeText(copy.dataset.copyKey); toast('Ключ скопирован'); }
        catch { toast('Не удалось скопировать ключ', true); }
        return;
      }
      const button = event.target.closest('[data-action]');
      if (!button) return;
      try { await handleAction(button.dataset.action, button.dataset, button); }
      catch (failure) { toast(failure.message, true); }
    });
    el('modal').addEventListener('click', async event => {
      const copy = event.target.closest('[data-copy-key]');
      if (copy) {
        try { await navigator.clipboard.writeText(copy.dataset.copyKey); toast('Ключ скопирован'); }
        catch { toast('Не удалось скопировать ключ', true); }
        return;
      }
      if (event.target === el('modal') || event.target.closest('[data-close-modal]')) closeModal();
    });
    window.addEventListener('hashchange', () => {
      if (!ctx.user) return;
      const requested = location.hash.slice(1);
      setView(allowedViews().includes(requested) ? requested : 'classrooms');
    });
    setInterval(() => {
      if (!ctx.user || ctx.busy || el('modal').open || document.visibilityState !== 'visible') return;
      if (ctx.view === 'workstations' || ctx.view === 'commands' || ctx.view === 'files' || ctx.view === 'students' || ctx.view === 'staff-files') loadAll(true);
    }, 8000);
  }

  async function initialize() {
    if (location.search) history.replaceState(null, '', location.pathname + location.hash);
    bindStaticHandlers();
    if (!ctx.auth) { showLogin(); return; }
    try {
      const me = await api('auth/me');
      if (me.kind !== 'user' || !me.user) throw new Error('Нужен вход пользователя');
      ctx.user = me.user;
      await enterApp();
    } catch (failure) {
      ctx.auth = '';
      sessionStorage.removeItem(AUTH_KEY);
      showLogin(failure.code === 'AUTH_INVALID' ? 'Сессия истекла. Войдите снова.' : '');
    }
  }

  initialize();
})();
