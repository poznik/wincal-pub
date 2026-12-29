'use strict';

// ── Мост с приложением ─────────────────────────────────────────────────
// Принимающая сторона — Bridge.cs и MainWindow.xaml.cs.
const bridge = window.chrome?.webview;
const send = (type, payload = null) => {
  if (privacyUi.permits(type)) bridge?.postMessage({ type, payload });
};

const $ = id => document.getElementById(id);

// ── Состояние ──────────────────────────────────────────────────────────
let calendars = [];
let events = [];
let syncSources = [];
let awaitingSync = false;
let pendingSync = null;
let settings = {
  zoom: 1, inspectorPinned: true, sidebarCollapsed: false, secondMonitor: false, hidden: [], minimizeTo: 'tray',
  updateAuto: true, updateEvery: 'day',
  hideMonitorNight: false, expandMonitorHours: false, monitorDayStart: 7, monitorDayEnd: 22,
  orderByCalendar: false, calendarOrder: [],
  filterMonitorCalendars: false, monitorCalendarIds: [],
  mutedCalendarIds: [],
};

const MIN_HOUR = 64.75, MAX_HOUR = 104;        // 64.75 — из референса
const ZOOM_MIN = 0.45, ZOOM_MAX = 3, ZOOM_STEP = 1.25;
let HOUR = MIN_HOUR;

let dayOffset = 0;                              // 0 — сегодня
let anchorDay = startOfDay(new Date());         // какая дата считается сегодняшней
let selectedId = null;

// Границы загруженного окна: за ними день пуст не потому, что встреч нет,
// а потому что данные не запрашивались
let loadedFrom = null, loadedTo = null;

// Слепок содержимого сетки — по нему решаем, нужна ли перерисовка
let lastSignature = null;
let calendarSignature = null;

const win       = $('window');
const scroller  = $('scroller');
const grid      = $('grid');
const layer     = $('events');
const nowline   = $('nowline');
const zoomInBtn = $('zoom-in');
const zoomOutBtn= $('zoom-out');

// ── Время и даты ───────────────────────────────────────────────────────
const MONTHS = ['января','февраля','марта','апреля','мая','июня',
                'июля','августа','сентября','октября','ноября','декабря'];
const MONTHS_NOM = ['январь','февраль','март','апрель','май','июнь',
                    'июль','август','сентябрь','октябрь','ноябрь','декабрь'];
const WEEKDAYS = ['воскресенье','понедельник','вторник','среда','четверг','пятница','суббота'];
const WD_SHORT = ['Пн','Вт','Ср','Чт','Пт','Сб','Вс'];

const pad = n => String(n).padStart(2, '0');
const clamp = (v, lo, hi) => Math.min(Math.max(v, lo), hi);

function startOfDay(d) { const c = new Date(d); c.setHours(0, 0, 0, 0); return c; }

// Даты в разметке храним в локальном исчислении. toISOString() отдаёт UTC, и
// в зоне UTC+4 полночь уезжает на предыдущие сутки — клик по числу выбирал
// соседний день.
const isoLocal = d => `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`;
const parseLocal = s => { const [y, m, d] = s.split('-').map(Number); return new Date(y, m - 1, d); };
const daysBetween = (a, b) => Math.round((startOfDay(a) - startOfDay(b)) / 86400000);
function sameDay(a, b) { return startOfDay(a).getTime() === startOfDay(b).getTime(); }
function shownDate() { const d = new Date(anchorDay); d.setDate(d.getDate() + dayOffset); return d; }
function isToday() { return dayOffset === 0; }
function outsideWindow(day) {
  return (loadedFrom && day < startOfDay(loadedFrom)) || (loadedTo && day >= loadedTo);
}
const RANGE_ERROR = 'Выбери время в загруженном периоде календаря';
function outsideInterval(start, end) {
  return (loadedFrom && start < loadedFrom) || (loadedTo && end > loadedTo);
}

const hhmm = d => `${pad(d.getHours())}:${pad(d.getMinutes())}`;
const minutesOf = d => d.getHours() * 60 + d.getMinutes();
const y = minutes => minutes / 60 * HOUR;

// Единственная запись в работе. Ключ встречи может измениться при сохранении,
// поэтому ответ сопоставляется с запросом по отдельному одноразовому номеру.
const replyTo = new Map([
  ['createResult', 'createEvent'], ['deleteResult', 'deleteEvent'],
  ['updateResult', 'updateEvent'], ['moveResult', 'moveEvent'], ['copyResult', 'copyEvent'],
  ['remindersResult', 'setReminders'], ['responded', 'respond'], ['respondFailed', 'respond'],
]);
let activeWrite = null;
const writing = (type, id) => activeWrite?.type === type && (id === undefined || activeWrite.id === id);

// При сбое перечитывания последняя достоверная встреча остаётся занятой.
// Старую версию больше нельзя открывать, повторно менять или удалять.
const waitingForRead = new Map();
const READ_PENDING = 'Изменение сохранено. Жду обновления календаря.';
const awaitingRead = e => !!e && !!e.revision && waitingForRead.get(e.id)?.revision === e.revision;
function readPendingMessage(event = null) {
  const uncertain = event ? waitingForRead.get(event.id)?.partial : [...waitingForRead.values()].some(item => item.partial);
  return uncertain ? 'Результат переноса не подтверждён. Обнови оба календаря.' : READ_PENDING;
}

const readAfter = (s, since, full) => s && !s.failed && (
  Date.parse(s.fullSuccessStartedUtc ?? s.fullSuccessUtc) >= since ||
  (!full && Date.parse(s.lastSuccessStartedUtc ?? s.lastSuccessUtc) >= since));

function protectOriginal(operation, result) {
  if (operation.type === 'copyEvent' || !operation.id || !operation.revision) return;
  const since = Date.parse(result.pendingSinceUtc) || Date.now();
  if (result.partial) {
    // Удаление могло пройти, а повторное чтение — нет. Защищаем только
    // прежнюю версию, если она осталась в снимке и источник её не подтвердил.
    const source = syncSources.find(s => s.group === operation.group);
    if (result.sourceId || readAfter(source, since, true) ||
        !events.some(e => e.id === operation.id && e.revision === operation.revision)) return;
  } else if (!result.ok || result.id || result.awaitingSync === false) return;
  waitingForRead.set(operation.id, { ...operation, savedAt: since, partial: !!result.partial,
    full: result.partial || result.pendingFull !== false });
  if (selectedId === operation.id && !editing) clearSelection();
}

function busyWriting() {
  if (!activeWrite) return false;
  toast('Дождись завершения текущего изменения');
  return true;
}

function write(type, payload) {
  if (privacyUi.active || busyWriting()) return false;
  const operationId = crypto.randomUUID();
  const target = events.find(e => e.id === payload.id);
  activeWrite = { type, id: payload.id, operationId, revision: payload.revision,
    group: calendars.find(c => c.id === target?.calendarId)?.group };
  send(type, { ...payload, operationId });
  return true;
}

// ── Приём сообщений ────────────────────────────────────────────────────
bridge?.addEventListener('message', e => {
  const { type, payload } = e.data ?? {};
  const operation = activeWrite;
  if (replyTo.has(type)) {
    if (!operation || operation.type !== replyTo.get(type) || operation.operationId !== payload?.operationId) return;
    activeWrite = null;
    if (payload.ok) {
      awaitingSync = !!payload.awaitingSync;
      pendingSync = awaitingSync ? {
        since: Date.parse(payload.pendingSinceUtc) || Date.now(),
        full: !!payload.pendingFull, groups: payload.pendingGroups ?? [],
      } : null;
    }
    protectOriginal(operation, payload);
    planner.render();
    if (privacyUi.finishSuspendedWrite(payload)) return;
    if (transferUi.finish(payload)) return;
  }
  if (privacyUi.active && ['accounts', 'showUpdates', 'accountsResult', 'meetingSettings',
    'localReminderResult', 'previewFailed', 'changes', 'invitationDetails'].includes(type)) return;
  switch (type) {
    // Кнопка разворачивания объявлена неклиентской областью, поэтому :hover
    // до неё не доходит — подсветку включает приложение
    case 'maxButtonHover':
      $('win-max').classList.toggle('hover', !!payload);
      break;

    case 'theme':
      document.body.classList.toggle('dark', !!payload?.dark);
      // Без Mica под окном ничего нет: полупрозрачные панели показали бы
      // чужие окна, поэтому в этом режиме они становятся сплошными.
      document.body.classList.toggle('no-mica', !payload?.mica);
      break;
    case 'settings': applySettings(payload); break;
    case 'busyIntervals': planner.busyIntervals(payload); break;
    case 'weekReport': if (weekShown()) weekUi.receive(payload); break;
    case 'searchResults': if (!privacyUi.active) searchUi.receive(payload); break;
    case 'changes': changesUi.receive(payload); planner.render(); break;
    case 'invitationDetails': invitationsUi.receive(payload); break;
    case 'transferPreview': transferUi.receive(payload); break;
    case 'privacy': privacyUi.apply(payload); break;
    case 'meetingSettings': meetingSettings.apply(payload); break;
    case 'chooseMeeting':
      if (privacyUi.permits('joinMeeting')) joinUi.choose(payload.events);
      break;
    case 'joinUnavailable': toast(payload.message); break;
    case 'updateStatus': showUpdate(payload); break;
    case 'state':    applyState(payload); break;
    case 'resetSession': resetSession(); break;
    case 'localReminderResult': planner.reminderResult(payload); break;
    case 'previewFailed': toast('Не удалось показать пример уведомления'); break;
    case 'refreshDone':
      planner.refreshDone(payload?.ok);
      invitationsUi.refreshDone(payload?.ok);
      break;
    case 'focusEvent': if (!transferUi.opened && !$('notify-overlay').open) planner.focus(payload); break;
    case 'eventUnavailable': toast('Встреча больше недоступна'); break;
    case 'syncStatus': {
      const sources = payload?.sources ?? [];
      const changed = sources.map(s => s.group).join() !== syncSources.map(s => s.group).join();
      syncSources = sources;
      const grouped = privacyUi.mode === 'maximum';
      if (pendingSync && sources.length) {
        const { groups, since, full } = pendingSync;
        const affected = grouped || !groups.length ? sources : groups.map(g => sources.find(s => s.group === g));
        if (affected.every(s => readAfter(s, since, full))) {
          pendingSync = null;
          awaitingSync = false;
        }
      }
      // Дальняя встреча ждёт именно полного опроса её источника.
      for (const [id, saved] of waitingForRead) {
        const source = sources.find(s => s.group === (grouped ? 'Календари' : saved.group));
        if (readAfter(source, saved.savedAt, saved.full))
          waitingForRead.delete(id);
      }
      if (changed) renderCalendars();
      else updateSyncLabels();
      planner.render();
      break;
    }
    case 'respondFailed':
    case 'responded': {
      const id = operation.id;
      if (id === selectedId) $('my-status')?.classList.remove('status-sending');
      if (type === 'respondFailed')
        toast(payload?.message || 'Не удалось ответить на приглашение');
      else toast(payload.notify ? 'Ответ отправлен организатору' : 'Ответ записан в календаре');
      break;
    }

    case 'accounts': openAccounts(payload); break;
    case 'notificationScreens':
      notificationScreens = payload?.screens ?? [];
      if (accountsOverlay.classList.contains('open')) showNotificationScreens();
      break;
    case 'showUpdates':
      if (!accountsOverlay.classList.contains('open')) openAccounts(payload);
      showSettingsSection('updates');
      break;

    case 'accountsResult':
      accountsBusy(false);
      if (payload?.ok && payload?.close) closeAccounts();
      else if (payload?.ok) {
        $('acc-ok').textContent = payload?.message ?? 'Подключение работает';
        $('acc-ok').style.display = '';
      } else {
        $('acc-error').textContent = payload?.message ?? 'Не получилось';
        $('acc-error').style.display = '';
      }
      break;

    case 'deleteResult':
      applyDeletingMarks();
      $('delete-cancel').disabled = false;
      $('delete-scope').disabled = false;
      if (payload?.ok) {
        deleteOverlay.classList.remove('open');
        deleteTarget = null;
        if (selectedId === operation.id) clearSelection();
      } else {
        showDeleteScope();
        $('delete-error').textContent = payload?.message ?? 'Не удалось удалить событие';
        $('delete-error').style.display = '';
      }
      break;

    case 'updateResult':
      finishEdit(payload);
      break;

    case 'remindersResult':
      finishReminders(payload, operation.id);
      break;

    case 'createResult':
      resetSaveButton();
      hideGhost();
      if (payload?.ok) {
        overlay.classList.remove('open');
        if (monitor.active) relayout();
        toast('Событие создано');
      } else {
        $('new-error').textContent = payload?.message ?? 'Не удалось создать событие';
        $('new-error').style.display = '';
      }
      break;
  }
});

// После смены учётки старые карточки и черновики больше нельзя отправить.
// Номер операции защищает новую сессию от запоздалого ответа предыдущей.
function resetSession() {
  privacyUi.reset();
  activeWrite = pendingSync = null;
  awaitingSync = false;
  waitingForRead.clear();
  clearDisplay(false);
  renderDay();
}

// Смена режима приватности очищает те же данные на экране, но не отменяет
// уже отправленную запись и ожидание свежего снимка от сервера.
function clearDisplay(keepDraft = true) {
  weekUi.reset();
  searchUi.reset();
  transferUi.reset();
  editing = pendingEdit = pendingReminders = null;
  clearTimeout(toastTimer);
  moveDrag = deleteTarget = newEventDate = null;
  openUpdates = false;
  joinUi.reset();
  meetingSettings.reset(keepDraft);
  closeAccounts();
  monitor.toggleCalendars(false);
  hideGhost();
  ghost.style.removeProperty('--c');
  ghost.style.removeProperty('--bg');
  resetSaveButton();
  document.querySelectorAll('.overlay.open, .context-menu.open, .picker.open, .toast.open')
    .forEach(el => el.classList.remove('open'));
  for (const id of ['new-calendar', 'default-calendar', 'event-move-list', 'calendar-order', 'ghost',
    'monitor-calendars', 'notification-calendars', 'delete-what', 'scope-what', 'edit-notify-what', 'toast',
    'new-error', 'new-reminder', 'new-when', 'slot-warning', 'delete-error', 'acc-error', 'acc-ok', 'insp-status'])
    $(id).replaceChildren();
  for (const id of ['new-calendar', 'new-reminder', 'default-calendar']) delete $(id).dataset.value;
  accountsOverlay.querySelectorAll('input[type="text"]').forEach(input => { input.value = ''; });
  updatePasswordHints();
  $('scope-note').textContent = SCOPE_NOTE;
  $('new-subject').value = $('new-start').value = $('new-end').value = '';
  $('new-next-day').checked = false;
  $('new-end-label').textContent = 'Окончание на следующий день';
  calendars = [];
  events = [];
  syncSources = [];
  loadedFrom = loadedTo = lastSignature = calendarSignature = null;
  planner.reset();
  monitor.render(false, '');
  clearSelection();
  renderCalendars();
}

function applySettings(s) {
  if (!s) return;
  const visibilityChanged = s.hidden && JSON.stringify(s.hidden) !== JSON.stringify(settings.hidden);
  settings = { ...settings, ...s };
  const { monitorDayStart: start, monitorDayEnd: end } = settings;
  if (!Number.isInteger(start) || !Number.isInteger(end) || start < 0 || end > 24 || start >= end) {
    settings.monitorDayStart = 7;
    settings.monitorDayEnd = 22;
  }
  if (visibilityChanged) { renderCalendars(); renderEvents(); }
  if (accountsOverlay.classList.contains('open')) showNotificationSettings();
  setView(settings.secondMonitor ? 'monitor' : 'day');
}

/**
 * Свернуть или развернуть список календарей. Кнопка переезжает вместе с
 * состоянием: в свёрнутом виде колонка сайдбара нулевой ширины и всё, что
 * внутри неё, недоступно — включая саму кнопку, которой разворачивают.
 */
const compact = matchMedia('(max-width: 1099px)');
compact.addEventListener('change', () => {
  monitor.toggleCalendars(false);
  applySidebar(monitor.active || settings.sidebarCollapsed);
  relayout();
});

function applySidebar(collapsed) {
  collapsed ||= compact.matches;
  win.classList.toggle('collapsed', !!collapsed);
  document.querySelector('.sidebar').inert = collapsed && !monitor.active && !compact.matches;
  $('toggle-sidebar').setAttribute('aria-expanded', String(!collapsed || win.classList.contains('show-calendars')));
  const titlebar = document.querySelector('.titlebar');
  const host = collapsed ? document.querySelector('.toolbar-left') : document.querySelector('.sidebar');
  if (titlebar && titlebar.parentElement !== host) host.prepend(titlebar);
}

function applyState(s) {
  s = privacyUi.snapshot(s);
  planner.receive(s);
  const previous = events;
  loadedFrom = s?.loadedFrom ? new Date(s.loadedFrom) : null;
  loadedTo = s?.loadedTo ? new Date(s.loadedTo) : null;
  calendars = s?.calendars ?? [];
  events = (s?.events ?? []).map(e => {
    const start = new Date(e.startLocal);
    const end = new Date(e.endLocal);
    // У события на весь день важны даты. Сдвиг часов из-за часового пояса
    // не должен добавлять к отпуску утро ещё одного дня.
    if (e.allDay) {
      start.setHours(0, 0, 0, 0);
      end.setHours(0, 0, 0, 0);
      if (end <= start) end.setTime(new Date(start.getFullYear(), start.getMonth(), start.getDate() + 1).getTime());
    }
    return { ...e, start, end };
  });
  joinUi.reconcile(events, s?.monitorEvents);
  transferUi.reconcile();
  invitationsUi.reconcile();
  const sidebar = JSON.stringify(calendars);
  if (calendarSignature !== sidebar) {
    calendarSignature = sidebar;
    renderCalendars();
    if (accountsOverlay.classList.contains('open')) {
      fillDefaultCalendar();
      if (!$('calendar-order').parentElement.hidden) showCalendarOrder();
      if (!$('monitor-calendars').parentElement.hidden) showMonitorSettings();
      if (!$('notification-mode').parentElement.hidden) showNotificationSettings();
    }
    if (overlay.classList.contains('open') && !writing('createEvent'))
      refreshCalendarChoice($('new-calendar'));
    if (editing && !writing('updateEvent')) refreshCalendarChoice($('edit-calendar'), editing.event.calendarId);
  }
  $('out-of-range').style.display = outsideWindow(shownDate()) ? '' : 'none';

  // Сдвиг границ опроса и обновление темы не меняют геометрию сетки.
  // На открытой дате сравниваем только видимые события.
  const visible = visibleEvents();
  const signature = JSON.stringify([
    isoLocal(shownDate()),
    visible.map(e => [e.id, e.response, e.calendarId, e.startLocal, e.endLocal,
                     e.location, e.allDay, e.recurring]),
    calendars.map(c => [c.id, c.color]),
  ]);
  const changed = signature !== lastSignature;
  lastSignature = signature;

  if (changed) relayout(null, renderEvents(visible, true));
  else {
    reconcileSelection(visible);
    const old = new Map(previous.map(e => [e.id, e.subject]));
    const renamed = visible.filter(e => e.subject !== old.get(e.id));
    if (renamed.length) updateSubjects(renamed);
  }
  planner.afterState();
  privacyUi.afterState();
  if (weekShown()) weekUi.render(shownDate());
  searchUi.snapshot();
}

function updateSubjects(renamed) {
  const byId = new Map(renamed.map(e => [e.id, e.subject]));
  const changed = [];
  for (const card of document.querySelectorAll('#events .ev, #allday-items .ev')) {
    const subject = byId.get(card.dataset.id);
    if (subject === undefined) continue;
    card.querySelector('.ev-title').textContent = subject;
    if (!card.classList.contains('allday-item')) {
      card.title = card.title.split('\n', 1)[0] + '\n' + subject;
      changed.push(card);
    }
  }
  fitEventTitles(changed);
}

function saveSettings() { send('saveSettings', settings); }

// ── Выбор календаря ────────────────────────────────────────────────────
// Календарь всюду показывается одинаково: цветной кубик и подпись
// с источником и названием — чтобы было видно, куда попадёт
// событие, ещё до раскрытия списка.
const calendarGroup = c => c.group === 'iCloud' ? 'Apple' : c.group;

const cube = color => `<span class="cube" style="background:${esc(color)}"></span>`;

// У отсутствующих источников остаются свои места. Новые календари идут в конец.
function calendarOrderIds() {
  return [...new Set([...settings.calendarOrder, ...calendars.map(c => c.id)])];
}

function calendarRank(order) {
  const ranks = new Map(order.map((id, i) => [id, i]));
  return e => ranks.get(e.calendarId) ?? ranks.size;
}

function calendarLabel(cal) {
  if (!cal) return '<span class="picker-group">Первый в списке</span>';
  return `${cube(cal.color)}<span class="picker-group">${esc(calendarGroup(cal))}/</span>${esc(cal.name)}`;
}

/**
 * Превратить контейнер в список выбора календаря.
 * Выбранное значение лежит в data-value, читается через pickerValue().
 */
function renderPicker(el, items, value, { allowEmpty = false } = {}) {
  el.dataset.value = value ?? '';
  const current = items.find(c => c.id === value);

  const options = items
    .map(c => `<button data-id="${esc(c.id)}" class="${c.id === value ? 'on' : ''}">${calendarLabel(c)}</button>`)
    .join('');
  const empty = allowEmpty
    ? `<button data-id="" class="${value ? '' : 'on'}">${calendarLabel(null)}</button>`
    : '';

  el.innerHTML = `
    <button type="button" class="picker-value">${current || allowEmpty ? calendarLabel(current) : 'Выбери календарь'}</button>
    <div class="picker-menu">${empty}${options}</div>`;

  el.querySelector('.picker-value').addEventListener('click', e => {
    e.stopPropagation();
    document.querySelectorAll('.picker.open').forEach(p => { if (p !== el) p.classList.remove('open'); });
    el.classList.toggle('open');
  });

  el.querySelectorAll('.picker-menu button').forEach(button => {
    button.addEventListener('click', () => {
      el.classList.remove('open');
      renderPicker(el, items, button.dataset.id || null, { allowEmpty });
      el.dispatchEvent(new Event('change'));
    });
  });
}

const pickerValue = el => el.dataset.value || '';

function calendarChoices(original) {
  return calendars.filter(c => c.id === original || c.canCreate !== false);
}

function refreshCalendarChoice(el, original = null) {
  const items = calendarChoices(original);
  const choice = items.some(c => c.id === pickerValue(el)) ? pickerValue(el) : null;
  renderPicker(el, items, choice);
  if (original) syncAttendeesCard();
}

// Клик мимо закрывает раскрытый список
addEventListener('click', e => {
  if (!e.target.closest('.picker')) document.querySelectorAll('.picker.open')
    .forEach(p => p.classList.remove('open'));
}, true);

// ── Сайдбар ────────────────────────────────────────────────────────────
const CHECK = `<svg viewBox="0 0 12 12" fill="none" stroke="#fff" stroke-width="2.1"
  stroke-linecap="round" stroke-linejoin="round"><path d="M2.5 6.2l2.2 2.2 4.8-5"/></svg>`;

function renderCalendars() {
  const box = $('cal-groups');
  const focused = box.contains(document.activeElement) && document.activeElement.dataset.cal;
  box.innerHTML = '';
  if (privacyUi.mode === 'maximum') {
    $('inbox-count').textContent = '';
    updateSyncLabels();
    return;
  }

  for (const group of ['iCloud', 'Exchange']) {
    const items = calendars.filter(c => c.group === group);
    if (!items.length && !syncSources.some(s => s.group === group)) continue;

    box.insertAdjacentHTML('beforeend', `<div class="group-title">${group}
      <button class="sync-label" data-source="${group}"></button></div>`);
    for (const cal of items) {
      const off = settings.hidden.includes(cal.id);
      box.insertAdjacentHTML('beforeend', `
        <button type="button" class="cal-row ${off ? 'off' : ''}" data-cal="${esc(cal.id)}" aria-pressed="${!off}">
          <span class="chk" style="color:${esc(cal.color)}; background:${off ? 'transparent' : esc(cal.color)}">${CHECK}</span>
          <span class="cal-name">${esc(cal.name)}</span>
          <span class="cal-meta">${cal.pending ? `<span class="cal-count">${cal.pending}</span>` : ''}</span>
        </button>`);
    }
  }

  box.querySelectorAll('.cal-row').forEach(row => {
    if (row.dataset.cal === focused) row.focus({ preventScroll: true });
    row.addEventListener('click', () => {
      const id = row.dataset.cal;
      settings.hidden = settings.hidden.includes(id)
        ? settings.hidden.filter(x => x !== id)
        : [...settings.hidden, id];
      saveSettings();
      renderCalendars();
      renderEvents();
      if (monitor.active) relayout();
    });
  });

  const pending = calendars.reduce((sum, c) => sum + (c.pending ?? 0), 0);
  $('inbox-count').textContent = pending || '';
  updateSyncLabels();
}

// Одиночный сбой обычно проходит за минуту. Пока данные свежие, оставляем
// время на месте. Нет данных или отклонён вход — предупреждаем сразу.
const STALE_MINUTES = 3;
function updateSyncLabels() {
  const warnings = [];
  for (const source of syncSources) {
    const label = document.querySelector(`.sync-label[data-source="${source.group}"]`);
    if (!label) continue;
    const last = source.lastSuccessUtc && new Date(source.lastSuccessUtc);
    const minutes = last ? Math.max(0, Math.floor((Date.now() - last) / 60000)) : 0;
    const delayed = minutes >= STALE_MINUTES;
    const error = source.authFailed || (!last && source.failed);
    const time = last ? hhmm(last) : '';
    const age = minutes < 60 ? `${minutes} мин` : minutes < 1440
      ? `${Math.floor(minutes / 60)} ч` : `${Math.floor(minutes / 1440)} дн.`;
    label.textContent = source.authFailed ? 'Ошибка входа'
      : error ? 'Нет данных'
      : delayed ? `Задержка ${age}`
      : last ? time : 'Загрузка…';
    label.classList.toggle('delayed', delayed && !error);
    label.classList.toggle('failed', error);
    const detail = last ? `Последнее обновление — ${longDate(last)}, ${time}` : 'Данные ещё не получены';
    const reason = source.authFailed ? 'Проверь данные для входа.'
      : source.failed ? 'Не удалось обновить календарь.' : '';
    label.title = [source.group, detail, reason].filter(Boolean).join(' · ');
    label.setAttribute('aria-label', label.title);
    if (delayed || error) warnings.push(`${source.group} — ${label.textContent}`);
  }
  const toggle = $('toggle-sidebar');
  toggle.classList.toggle('sync-warning', warnings.length > 0);
  toggle.title = ['Скрыть или показать календари', ...warnings].join('\n');
}

// ── Мини-календарь ─────────────────────────────────────────────────────
function renderMini(target, monthDate) {
  const first = new Date(monthDate.getFullYear(), monthDate.getMonth(), 1);
  // неделя начинается с понедельника
  const shift = (first.getDay() + 6) % 7;
  const start = new Date(first);
  start.setDate(1 - shift);

  const today = new Date();
  const picked = shownDate();
  let html = WD_SHORT.map(w => `<span class="wd">${w}</span>`).join('');

  for (let i = 0; i < 42; i++) {
    const d = new Date(start);
    d.setDate(start.getDate() + i);
    const cls = [
      d.getMonth() !== monthDate.getMonth() ? 'out' : '',
      sameDay(d, today) ? 'today' : '',
      !sameDay(d, today) && sameDay(d, picked) ? 'picked' : '',
    ].filter(Boolean).join(' ');
    html += `<button class="${cls}" data-date="${isoLocal(d)}" aria-label="${longDate(d)}" tabindex="${sameDay(d, picked) ? 0 : -1}"
      aria-pressed="${sameDay(d, picked)}">${d.getDate()}</button>`;
  }

  const focused = target.contains(document.activeElement) && document.activeElement.dataset.date;
  target.innerHTML = html;
  target.querySelectorAll('[data-date]').forEach(cell => {
    if (cell.dataset.date === focused) cell.focus({ preventScroll: true });
    cell.addEventListener('click', () => {
      dayOffset = daysBetween(parseLocal(cell.dataset.date), anchorDay);
      renderDay();
    });
  });
}

$('mini-grid').addEventListener('keydown', e => {
  const delta = { ArrowLeft: -1, ArrowRight: 1, ArrowUp: -7, ArrowDown: 7 }[e.key];
  if (!delta || !e.target.dataset.date) return;
  e.preventDefault();
  shiftDay(delta);
  $('mini-grid').querySelector('[aria-pressed="true"]').focus({ preventScroll: true });
});

// ── Год ────────────────────────────────────────────────────────────────
/**
 * Номер недели по ISO 8601: неделя начинается с понедельника, первая в году —
 * та, в которую попало 4 января. Так же считают Outlook и macOS.
 */
function isoWeek(date) {
  const d = new Date(date.getFullYear(), date.getMonth(), date.getDate());
  // Четверг своей недели задаёт и год, и номер — на нём держится весь счёт
  d.setDate(d.getDate() + 3 - ((d.getDay() + 6) % 7));

  const firstThursday = new Date(d.getFullYear(), 0, 4);
  firstThursday.setDate(firstThursday.getDate() + 3 - ((firstThursday.getDay() + 6) % 7));

  return 1 + Math.round((d - firstThursday) / (7 * 24 * 3600 * 1000));
}

/**
 * Картина года: двенадцать месяцев с номерами недель. Обзор, а не навигация —
 * дни здесь не нажимаются, день выбирают в мини-календаре.
 */
function renderYear() {
  const year = shownDate().getFullYear();
  const today = new Date();
  $('year-title').textContent = `${year}`;

  const months = [];
  for (let m = 0; m < 12; m++) {
    const first = new Date(year, m, 1);
    const start = new Date(year, m, 1 - (first.getDay() + 6) % 7);   // с понедельника

    // Угол сетки пуст: над номерами недель подписи нет
    let cells = '<span></span>' + WD_SHORT.map(w => `<span class="wd">${w}</span>`).join('');

    for (let w = 0; w < 6; w++) {
      const rowStart = new Date(start);
      rowStart.setDate(start.getDate() + w * 7);
      // Шестая строка нужна не каждому месяцу — лишнюю не рисуем
      if (w > 0 && rowStart.getMonth() !== m) break;

      cells += `<span class="wk">${isoWeek(rowStart)}</span>`;
      for (let i = 0; i < 7; i++) {
        const d = new Date(rowStart);
        d.setDate(rowStart.getDate() + i);
        cells += d.getMonth() === m
          ? `<span class="${sameDay(d, today) ? 'today' : ''}"
                   data-date="${isoLocal(d)}">${d.getDate()}</span>`
          : '<span></span>';   // дни соседних месяцев в году не показываются
      }
    }

    months.push(`<div class="year-month">
        <div class="year-month-name">${MONTHS_NOM[m]}</div>
        <div class="year-grid">${cells}</div>
      </div>`);
  }

  $('year-months').innerHTML = months.join('');
}

const yearShown = () => document.body.classList.contains('year-view');
const weekShown = () => document.body.classList.contains('week-view');

function setView(view) {
  document.querySelectorAll('[data-view]').forEach(button => {
    button.classList.toggle('on', button.dataset.view === view);
    button.setAttribute('aria-pressed', String(button.dataset.view === view));
  });
  document.body.classList.toggle('year-view', view === 'year');
  if (weekShown() && view !== 'week') weekUi.reset();
  document.body.classList.toggle('week-view', view === 'week');
  monitor.switchTo(view === 'monitor');
  applySidebar(monitor.active || settings.sidebarCollapsed);
  applyInspectorVisibility();
  planner.render();
  if (yearShown()) renderYear();
  else if (weekShown()) weekUi.render(shownDate());
  else relayout();
}

document.querySelectorAll('[data-view]').forEach(button => {
  button.addEventListener('click', () => {
    const view = button.dataset.view;
    if (view === 'week' && editing) { toast('Сначала заверши правку встречи'); return; }
    if ((view === 'day' || view === 'monitor') && settings.secondMonitor !== (view === 'monitor')) {
      settings.secondMonitor = view === 'monitor';
      saveSettings();
    }
    setView(view);
  });
});

function showDayView() {
  if (weekShown()) setView('day');
  if (yearShown()) setView(settings.secondMonitor ? 'monitor' : 'day');
}

// Клик по числу в году открывает этот день. Обработчик один на всю сетку:
// чисел в году под четыре сотни, вешать слушателя на каждое незачем.
$('year-months').addEventListener('click', e => {
  const cell = e.target.closest('span[data-date]');
  if (!cell) return;

  dayOffset = daysBetween(parseLocal(cell.dataset.date), anchorDay);
  showDayView();
  renderDay();
});

// ── День ───────────────────────────────────────────────────────────────
function renderDay() {
  const d = shownDate();
  $('day-title').innerHTML =
    `<b>${d.getDate()} ${MONTHS[d.getMonth()]}</b> <span>${d.getFullYear()} г.</span>`;
  $('day-title').classList.toggle('this-year', d.getFullYear() === new Date().getFullYear());
  $('day-weekday').textContent = WEEKDAYS[d.getDay()];

  const monthTitle = `${MONTHS_NOM[d.getMonth()]} ${d.getFullYear()} г.`;
  $('mini-title').textContent = monthTitle;
  renderMini($('mini-grid'), d);
  if (monitor.active) monitor.selectDay(d);
  renderHours();
  const segments = renderEvents(visibleEvents(), true);

  // Год смотрит на ту же дату: листание мини-календаря меняет и его
  if (yearShown()) renderYear();

  $('out-of-range').style.display = outsideWindow(d) ? '' : 'none';

  grid.classList.toggle('today', isToday());
  if (!monitor.active && isToday()) autoCenter = true;
  relayout(null, segments);

  // Дата локальная: toISOString отдаёт UTC и в зоне UTC+4 уводит на сутки назад
  send('selectDay', { date: isoLocal(d) });
  if (weekShown()) weekUi.render(d);
}

function renderHours() {
  if (grid.querySelector('.hour-row')) return;      // строим один раз
  let rows = '';
  for (let h = 0; h < 24; h++)
    rows += `<div class="hour-row"><div class="hour-label">${pad(h)}:00</div><div class="hour-line"></div></div>`;
  grid.insertAdjacentHTML('afterbegin', rows);
}

// ── События ────────────────────────────────────────────────────────────
const ICON_PIN   = `<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.3"><path d="M8 14.5s5-4.6 5-8a5 5 0 0 0-10 0c0 3.4 5 8 5 8z"/><circle cx="8" cy="6.4" r="1.9"/></svg>`;
const ICON_REP   = `<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.4" stroke-linecap="round"><path d="M3 8a5 5 0 0 1 8.5-3.5M13 8a5 5 0 0 1-8.5 3.5"/><path d="M11.2 1.8v3.1H8.1M4.8 14.2v-3.1h3.1"/></svg>`;

function visibleEvents(includeHidden = false) {
  const day = shownDate();
  const next = new Date(day);
  next.setDate(day.getDate() + 1);
  // Конец исключительный. Событие до полуночи не занимает следующий день.
  return events.filter(e => (includeHidden || planner.revealed(e.id) || !settings.hidden.includes(e.calendarId))
    && e.start < next && (e.end > day || e.start >= day));
}

// Только сетка видит отрезок. Панель, правка и ответы работают с исходной встречей.
function timedSegments(list) {
  const day = shownDate();
  return list.filter(e => !e.allDay).map(e => ({
    ...e,
    fromMin: e.start < day ? 0 : minutesOf(e.start),
    toMin: sameDay(e.end, day) ? minutesOf(e.end) : 1440,
  }));
}

function stateClass(e) {
  switch (e.response) {
    case 'tentative': return 'tentative';
    case 'noreply':   return 'noreply';
    default:          return 'accepted';
  }
}

// Высота = длительность точно. Любая фиксированная поправка сильнее всего
// искажает короткие события.
const durationMin = e => Math.max(e.toMin - e.fromMin, 1);
const boxHeight = e => Math.max(durationMin(e) / 60 * HOUR, 11);

// Продолжаем часовые линии внутри карточки. Шаг общий с сеткой, поэтому
// при масштабировании не приходится пересоздавать разметку.
function eventHours(e) {
  let lines = '';
  for (let m = Math.ceil(e.fromMin / 60) * 60; m < e.toMin; m += 60) {
    lines += `<span class="ev-hour" style="top:calc(var(--hour-h) * ${m - e.fromMin} / 60)"></span>`;
  }
  return lines;
}

// Проверяем реальный текст: две встречи одной ширины могут требовать
// разной раскладки. Читаем размеры всей группы перед каждой сменой стиля.
function fitEventTitles(cards) {
  for (const card of cards) {
    card.classList.remove('fit-title', 'title-only');
    for (const detail of card.querySelectorAll('.ev-sub[hidden]')) detail.hidden = false;
  }
  const tight = [];
  const clippedDetails = [];
  for (const card of cards) {
    const title = card.querySelector('.ev-title');
    const { height, bottom } = card.getBoundingClientRect();
    if (!height) continue;
    // В коротких карточках единственная строка центрируется с переменным отступом.
    const padding = card.classList.contains('short') ? 0 : parseFloat(getComputedStyle(card).paddingBottom);
    const limitY = bottom - padding;
    if (title.scrollWidth <= title.clientWidth && title.getBoundingClientRect().bottom <= limitY) {
      // Время окончания может поместиться, даже если адрес уйдёт за край.
      for (const detail of card.querySelectorAll('.ev-sub')) {
        const rect = detail.getBoundingClientRect();
        if (rect.height && rect.bottom > limitY) clippedDetails.push(detail);
      }
      continue;
    }
    // Оставляем по 2 пикселя с краёв. При высоте от 28 пикселей сохраняем
    // две строки, а в самых низких карточках бережём размер шрифта.
    const available = Math.max(11, height - 4);
    const rowLimit = height >= 28 ? Math.floor(available / 2) : available;
    const limit = Math.min(16, Math.max(12, rowLimit - 1));
    const size = Math.min(parseFloat(getComputedStyle(card).fontSize), limit);
    const step = Math.min(rowLimit, Math.round(size * 1.08));
    tight.push({ card, size, step, rows: Math.floor(available / step) });
  }
  for (const detail of clippedDetails) detail.hidden = true;
  for (const { card, size, step, rows } of tight) {
    card.style.setProperty('--title-size', size + 'px');
    card.style.setProperty('--title-step', step + 'px');
    card.style.setProperty('--title-rows', rows);
    card.classList.add('fit-title');
  }
  // Начало занимает место только в первой строке. Если места всё ещё
  // не хватает, отдаём названию и её целиком.
  const clipped = tight.filter(({ card, step }) => {
    const text = card.querySelector('.ev-content');
    // У системного шрифта глифы могут выходить за строку на пару пикселей.
    return text.scrollHeight > text.clientHeight + step / 2 || text.scrollWidth > text.clientWidth;
  });
  for (const { card } of clipped) card.classList.add('title-only');
}

document.fonts.addEventListener('loadingdone', () => fitEventTitles(layer.querySelectorAll('.ev')));

const eventSizes = new ResizeObserver(entries => {
  fitEventTitles(entries.map(e => e.target));
});

function renderEvents(visible = visibleEvents(), deferLayout = false) {
  reconcileSelection(visible);
  const segments = layout(timedSegments(visible));
  monitor.setDayEvents(segments);
  eventSizes.disconnect();
  layer.innerHTML = '';

  // Порядок вставки задаёт наложение: раннее и длинное ложится ниже
  for (const e of segments) {
    const cal = calendars.find(c => c.id === e.calendarId);
    const color = cal?.color ?? '#8e8e93';
    const start = asTime(e.fromMin);
    const end = e.toMin === 1440 ? '24:00' : asTime(e.toMin);
    const sub = [];
    if (durationMin(e) >= 45)
      sub.push(`<div class="ev-sub ev-end">до ${end}</div>`);
    // Ссылку на созвон в блоке не показываем: в рабочих встречах место — это
    // почти всегда адрес созвона, и он занимал вторую строку у каждой. Сама
    // ссылка есть в панели события и в уведомлении.
    if (e.location && !/^https?:\/\//i.test(e.location))
      sub.push(`<div class="ev-sub">${ICON_PIN}${esc(e.location)}</div>`);
    layer.insertAdjacentHTML('beforeend', `
      <div class="ev ${stateClass(e)} ${e.id === selectedId ? 'selected' : ''}" data-id="${esc(e.id)}"
           title="${start} — ${end}&#10;${esc(e.subject)}"
           data-end="${e.toMin}" style="--c:${esc(color)}; --bg:${tint(color)}; --from:${e.fromMin}">
        <div class="ev-guides" aria-hidden="true">
          ${eventHours(e)}
          <span class="ev-now"></span>
        </div>
        ${e.recurring ? `<span class="ev-repeat">${ICON_REP}</span>` : ''}
        <div class="ev-content">
          <time class="ev-start">${start}<span class="ev-till">–${end}</span></time>
          <div class="ev-details">
            <div class="ev-title">${esc(e.subject)}</div>
            ${sub.join('')}
          </div>
        </div>
      </div>`);
    eventSizes.observe(layer.lastElementChild, { box: 'border-box' });
  }

  renderAllDay(visible.filter(e => e.allDay));
  if (!deferLayout) { positionEvents(segments); markPast(); }
  if (writing('deleteEvent') || writing('moveEvent')) applyDeletingMarks();
  planner.render();
  return segments;
}

function renderAllDay(list) {
  const box = $('allday-items');
  box.innerHTML = list.map(e => {
    const color = calendars.find(c => c.id === e.calendarId)?.color ?? '#8e8e93';
    return `<button type="button" class="ev ${stateClass(e)} allday-item ${e.id === selectedId ? 'selected' : ''}" data-id="${esc(e.id)}"
              style="--c:${esc(color)}; --bg:${tint(color)}">
              <span class="ev-title">${esc(e.subject)}</span>
            </button>`;
  }).join('');
  // полосы «весь день» не должно быть видно, когда в ней пусто
  $('allday').classList.toggle('empty', list.length === 0);
}

// Группируем встречи по времени начала.
// Продлеваем группу при каждом пересечении. Касание границ её не продлевает.
function* overlapGroups(sorted) {
  let group = [], end = null;
  for (const e of sorted) {
    if (end && e.start >= end) {
      yield group;
      group = [];
    }
    if (!group.length || e.end > end) end = e.end;
    group.push(e);
  }
  if (group.length) yield group;
}

/**
 * Раскладка пересечений: события делят ширину на колонки.
 *
 * Считается кластерами — группами событий, связанных пересечениями. Все
 * события кластера получают одинаковую ширину, поэтому колонки выстраиваются
 * ровно и ничто не оказывается спрятанным под соседом.
 */
function layout(list) {
  const sorted = [...list].sort((a, b) => a.start - b.start || b.end - a.end);
  const order = settings.orderByCalendar ? calendarOrderIds() : [];
  const rank = calendarRank(order);

  for (const cluster of overlapGroups(sorted)) {
    // Границы группы определяет время. Внутри неё сначала раскладываем
    // календари по приоритету, сохраняя порядок по времени в каждом из них.
    if (order.length) cluster.sort((a, b) => rank(a) - rank(b));
    let firstOfRank = 0;
    let ends = [];  // когда освободятся колонки текущего приоритета
    let width = 0;
    for (const [i, e] of cluster.entries()) {
      if (i && rank(e) !== rank(cluster[i - 1])) {
        firstOfRank = i;
        ends = [];
      }
      // Начинаем справа от встреч более высокого приоритета. Они могут
      // начинаться позже текущей, поэтому проверяем обе границы.
      // При одновременном начале уже проверенные колонки всё ещё заняты.
      const previous = cluster[i - 1];
      let col = !firstOfRank && previous && +previous.start === +e.start ? previous._col : 0;
      for (let j = 0; j < firstOfRank; j++) {
        const other = cluster[j];
        if (other.end > e.start && other.start < e.end) col = Math.max(col, other._col + 1);
      }
      // При равном приоритете по-прежнему берём первую свободную колонку.
      while (ends[col] > e.start) col++;
      ends[col] = e.end;
      e._col = col;
      width = Math.max(width, col + 1);
    }
    const columns = Array.from({ length: width }, () => []);
    for (const e of cluster) columns[e._col].push(e);
    for (const e of cluster) {
      e._cols = width;
      // Сколько колонок занять на втором мониторе, если справа никто не мешает.
      let right = e._col + 1;
      while (right < width && !columns[right].some(o => o.start < e.end && o.end > e.start)) right++;
      e._span = right - e._col;
    }
  }

  return sorted;
}

function positionEvents(segments = layout(timedSegments(visibleEvents()))) {
  const daytime = monitor.active && !settings.expandMonitorHours;
  const from = daytime ? monitor.firstHour() * 60 : 0;
  const to = daytime ? monitor.endHour() * 60 : 1440;
  // Для каждой карточки ищем сегмент один раз по ключу, независимо от их порядка.
  const byId = new Map(segments.map(e => [e.id, e]));
  layer.querySelectorAll('.ev').forEach(el => {
    const e = byId.get(el.dataset.id);
    if (!e) return;
    const h = boxHeight(e);
    const width = 100 / (e._cols || 1);
    el.style.top = y(e.fromMin) + 'px';
    el.style.height = Math.min(h, y(1440 - e.fromMin)) + 'px';
    el.style.left = `${width * (e._col || 0)}%`;
    el.style.width = `calc(${width * (monitor.active ? e._span || 1 : 1)}% - 4px)`;
    el.classList.toggle('short', h < (monitor.active ? 44 : 36));
    el.classList.toggle('snug', monitor.active && h >= 44 && h < 62);
    el.classList.toggle('compact', monitor.active && h < 24);
    el.classList.toggle('tiny', h < 14);
    el.classList.toggle('outside-hours', daytime && (e.toMin <= from || e.fromMin >= to));
    el.classList.toggle('crosses-hours', daytime && (e.fromMin < from || e.toMin > to));
  });
  placeMoved();
}

// ── Инспектор ──────────────────────────────────────────────────────────
let autoCenter = true;

function applyInspectorVisibility() {
  const visible = monitor.active || settings.inspectorPinned || selectedId !== null || planner.isOpen();
  win.classList.toggle('no-inspector', !visible);
  document.querySelector('.inspector').inert = !visible;
  $('toggle-inspector').classList.toggle('on', settings.inspectorPinned);
}

function select(id) {
  // Пока открыта правка, панель занята формой: случайный клик по сетке не
  // должен стирать набранное. Выйти можно «Отменой» или сохранением
  if (editing) return;
  const item = id && events.find(e => e.id === id);
  if (awaitingRead(item)) { toast(readPendingMessage(item)); return; }
  planner.onSelect(id);
  const event = id ? visibleEvents().find(e => e.id === id) : null;
  selectedId = event?.id ?? null;
  document.querySelectorAll('#events .ev, #allday-items .ev').forEach(el =>
    el.classList.toggle('selected', el.dataset.id === selectedId));
  renderInspector(event);
  $('panel-scroll').scrollTop = 0;
  applyInspectorVisibility();
}

function clearSelection() {
  select(null);
}

let inspectorSignature = null;
const inspectorData = e => JSON.stringify([e, calendars.find(c => c.id === e.calendarId)]);

function reconcileSelection(visible = visibleEvents()) {
  // Меню тоже хранит ссылку на созвон из старого снимка.
  if (eventMenu.classList.contains('open') && deleteTarget) {
    const current = visible.find(e => e.id === deleteTarget.id);
    if (!current || current.joinUrl !== deleteTarget.joinUrl || current.canRespond !== deleteTarget.canRespond ||
        current.revision !== deleteTarget.revision || current.canDelete !== deleteTarget.canDelete ||
        current.canEdit !== deleteTarget.canEdit || current.recurring !== deleteTarget.recurring ||
        current.canMove !== deleteTarget.canMove || current.canCopy !== deleteTarget.canCopy)
      eventMenu.classList.remove('open');
    else deleteTarget = current;
  }
  if (!selectedId || editing) return;
  const event = visible.find(e => e.id === selectedId);
  if (!event) {
    // При переносе новый ключ приходит после снимка. Пока ждём его,
    // не оставляем старые ссылки и кнопки на экране.
    if (writing('setReminders', selectedId) || writing('moveEvent', selectedId)
        || (moveDrag?.phase === 'saving' && moveDrag.id === selectedId)) {
      renderInspector(null);
    } else clearSelection();
  } else if (inspectorData(event) !== inspectorSignature) {
    renderInspector(event);
  }
}

function renderInspector(e) {
  inspectorSignature = e ? inspectorData(e) : null;
  const body = $('insp-body');
  const status = $('insp-status');
  const bar = $('insp-edit');

  body.inert = false;
  body.classList.remove('edit-form');
  bar.style.display = e?.canEdit ? '' : 'none';
  bar.innerHTML = e?.canEdit ? `<button id="edit-open">Изменить</button>` : '';
  $('edit-open')?.addEventListener('click', () => openEdit(e));

  if (!e) {
    body.replaceChildren();
    status.style.display = 'none';
    planner.render();
    return;
  }

  const parts = ['<div id="event-hero"></div>'];

  // Место показываем отдельно от ссылки: в корпоративных встречах там лежит
  // адрес созвона, но бывает и настоящий адрес или переговорка
  if (e.location && e.location !== e.joinUrl)
    parts.push(`<div class="card"><div class="field-label">Место</div>
      <div class="field-text">${esc(e.location)}</div></div>`);
  if (!e.masked) parts.push(joinUi.materials(e));

  const last = e.allDay ? new Date(e.end.getTime() - 1) : e.end;
  const spansDays = !sameDay(e.start, last);
  const when = e.allDay ? 'весь день' : spansDays ? hhmm(e.start) : `${hhmm(e.start)} — ${hhmm(e.end)}`;
  const rows = [`<div class="row"><span>${esc(longDate(e.start))}</span><span>${when}</span></div>`];
  if (spansDays) rows.push(`<div class="row"><span>${esc(longDate(last))}</span><span>${e.allDay ? 'включительно' : hhmm(e.end)}</span></div>`);
  if (e.recurrenceText) rows.push(`<div class="row"><span>Повтор: ${esc(e.recurrenceText)}</span></div>`);
  if (!e.masked) rows.push(...reminderRows(e));
  parts.push(`<div class="card">${rows.join('')}</div>`);

  if (e.attendees?.length) {
    parts.push(`<div class="card">${e.attendees.map(attendeeRow).join('')}</div>`);
  }
  if (e.body && e.body.trim() !== e.joinUrl) {
    parts.push(`<div class="card">
      <div class="field-label">Описание</div>
      <div class="field-text body">${esc(e.body)}</div>
    </div>`);
  }

  body.innerHTML = parts.join('');
  planner.render();
  bindReminders(e);
  if (writing('setReminders', e.id))
    body.querySelectorAll('.rem-pick').forEach(p => p.classList.add('rem-saving'));

  // «Мой статус» есть только у встреч Exchange с приглашением
  status.style.display = e.canRespond ? '' : 'none';
  if (e.canRespond) {
    status.innerHTML = statusBar(e);
    $('my-status').classList.toggle('status-sending', writing('respond', e.id));
    bindStatusMenu();
  }
}

const RESPONSE_ICON = {
  accepted:  ['#34c759', '✓'],
  tentative: ['#ff9500', '?'],
  declined:  ['#ff3b30', '×'],
  unknown:   ['#b0b0b4', '?'],
};

function attendeeRow(a) {
  const [color, glyph] = RESPONSE_ICON[a.response] ?? RESPONSE_ICON.unknown;
  return `<div class="att">
    <svg viewBox="0 0 16 16" fill="none"><circle cx="8" cy="8" r="7" stroke="${color}" stroke-width="1.4"/>
      <text x="8" y="11.5" text-anchor="middle" font-size="9" font-weight="700" fill="${color}">${glyph}</text></svg>
    ${esc(a.name)}${a.optional ? ' <span class="opt">(необязательно)</span>' : ''}
    ${a.organizer ? ' <span class="opt">(организатор)</span>' : ''}
  </div>`;
}

const RESPONSE_LABEL = {
  accepted: 'Принято', tentative: 'Возможно', declined: 'Отклонено', noreply: 'Нет ответа',
};

const badge = (kind, size = 14) => {
  const [color, glyph] = RESPONSE_ICON[kind] ?? RESPONSE_ICON.unknown;
  return `<svg width="${size}" height="${size}" viewBox="0 0 16 16" fill="none">
    <circle cx="8" cy="8" r="7" stroke="${color}" stroke-width="1.4"/>
    <text x="8" y="11.5" text-anchor="middle" font-size="9" font-weight="700" fill="${color}">${glyph}</text></svg>`;
};

function statusBar(e) {
  const choices = attr => ['accepted', 'tentative', 'declined']
    .map(kind => `<button data-${attr}="${kind}">${badge(kind, 15)}${RESPONSE_LABEL[kind]}</button>`)
    .join('');
  return `<div class="status-row">
      <span class="lbl">Мой статус:</span>
      <div class="response-picker">
        <button class="status-pick" id="my-status" aria-controls="status-menu" aria-expanded="false">
          ${badge(e.response)}${RESPONSE_LABEL[e.response] ?? 'Нет ответа'} ⌄
        </button>
        <div class="status-menu" id="status-menu">
          ${e.recurring ? '<small>Только эта дата</small>' : ''}
          ${choices('response')}
          ${e.recurring ? '<small>Весь ряд</small>' + choices('response-series') : ''}
        </div>
      </div>
    </div>`;
}

function bindStatusMenu() {
  const pick = $('my-status'), menu = $('status-menu');
  const show = on => {
    menu.classList.toggle('open', on);
    pick.setAttribute('aria-expanded', String(on));
  };
  pick.addEventListener('click', () => {
    show(!menu.classList.contains('open'));
    if (menu.classList.contains('open')) menu.querySelector('button').focus();
  });
  pick.parentElement.addEventListener('keydown', e => {
    if (e.key !== 'Escape' || !menu.classList.contains('open')) return;
    e.stopPropagation();
    show(false);
    pick.focus();
  });
  menu.addEventListener('click', e => {
    const button = e.target.closest('button');
    if (!button) return;
    show(false);
    pick.focus();
    invitationsUi.open(events.find(x => x.id === selectedId),
      button.dataset.responseSeries ?? button.dataset.response, 'responseSeries' in button.dataset);
  });
}

addEventListener('click', e => {
  if (e.target.closest('.response-picker')) return;
  $('status-menu')?.classList.remove('open');
  $('my-status')?.setAttribute('aria-expanded', 'false');
}, true);

function longDate(d) {
  return `${WEEKDAYS[d.getDay()]}, ${d.getDate()} ${MONTHS[d.getMonth()]} ${d.getFullYear()} г.`;
}

// ── Напоминания ────────────────────────────────────────────────────────
// По напоминаниям приходят уведомления о встрече: у события без них
// уведомления нет. В покое строка выглядит как в референсе — «Напомнить за
// 5 мин до начала», — а меняется по нажатию, сразу, без формы правки.
// Напоминание личное: писем при его смене нет, и вопроса про оповещение тоже.
const REMINDER_CHOICES = [0, 5, 10, 15, 30, 60, 120, 1440, 2880];
const MAX_REMINDERS = 5;     // в iCloud их сколько угодно, но в панели хватит пяти
let pendingReminders = null; // {id, reminders} — ждёт ответа «весь ряд или эту»

/** «15 мин», «1 ч 30 мин», «2 дня» — как в уведомлении. */
function reminderSpan(minutes) {
  if (minutes >= 1440 && minutes % 1440 === 0) {
    const days = minutes / 1440;
    const [d10, d100] = [days % 10, days % 100];
    const word = d10 === 1 && d100 !== 11 ? 'день'
      : d10 >= 2 && d10 <= 4 && (d100 < 12 || d100 > 14) ? 'дня' : 'дней';
    return `${days} ${word}`;
  }
  if (minutes < 60) return `${minutes} мин`;
  const h = Math.floor(minutes / 60), m = minutes % 60;
  return m ? `${h} ч ${m} мин` : `${h} ч`;
}

const reminderText = m =>
  m === 0 ? 'Напомнить в начале встречи'
  : m > 0 ? `Напомнить за ${reminderSpan(m)} до начала`
  : `Напомнить через ${reminderSpan(-m)} после начала`;

const reminderChoice = m => m === null ? 'Не напоминать'
  : m === 0 ? 'В начале встречи' : `За ${reminderSpan(m)}`;

/**
 * Строки напоминаний для карточки с датой. У события на весь день блока нет:
 * уведомлений о таких не бывает. Где несколько напоминаний не поддерживаются
 * (Exchange), строки «Добавить» нет.
 */
function reminderRows(e) {
  if (e.allDay) return [];
  const list = e.reminders ?? [];
  const editable = e.canSetReminders;
  const row = (text, index, muted) => editable
    ? `<div class="picker rem-pick" data-index="${index}">
         <button type="button" class="row rem ${muted ? 'muted' : ''}" aria-haspopup="menu">
           <span>${text}</span><span class="rem-chev">⌄</span></button>
         <div class="picker-menu" role="menu"></div>
       </div>`
    : `<div class="row ${muted ? 'muted' : ''}"><span>${text}</span></div>`;

  const rows = list.map((m, i) => row(reminderText(m), i, false));
  if (!list.length) rows.push(row('Без напоминания', 0, true));
  else if (editable && e.multipleReminders && list.length < MAX_REMINDERS)
    rows.push(row('Добавить напоминание', list.length, true));
  return rows;
}

function bindReminders(e) {
  const list = e.reminders ?? [];
  document.querySelectorAll('#insp-body .rem-pick').forEach(pick => {
    const index = Number(pick.dataset.index);
    const current = index < list.length ? list[index] : null;
    const others = list.filter((_, i) => i !== index);

    // Нестандартное значение — «за 20 мин» из Outlook — тоже в списке, иначе
    // его не было бы видно отмеченным
    const values = [...new Set([...REMINDER_CHOICES, ...(current !== null ? [current] : [])])]
      .sort((a, b) => a - b)
      .filter(m => !others.includes(m));
    const choices = [...(index < list.length || !list.length ? [null] : []), ...values];

    pick.querySelector('.picker-menu').innerHTML = choices.map(m =>
      `<button type="button" role="menuitem" data-minutes="${m ?? ''}" class="${m === current ? 'on' : ''}">${
        reminderChoice(m)}</button>`).join('');

    pick.querySelector('.rem').addEventListener('click', ev => {
      ev.stopPropagation();
      document.querySelectorAll('.picker.open').forEach(p => { if (p !== pick) p.classList.remove('open'); });
      pick.classList.toggle('open');
    });

    pick.querySelectorAll('.picker-menu button').forEach(button =>
      button.addEventListener('click', () => {
        pick.classList.remove('open');
        const minutes = button.dataset.minutes === '' ? null : Number(button.dataset.minutes);
        const next = [...list];
        if (minutes === null) next.splice(index, 1);
        else next[index] = minutes;
        changeReminders(e, [...new Set(next)].sort((a, b) => b - a));
      }));
  });
}

function changeReminders(e, reminders) {
  if (busyWriting()) return;
  const same = reminders.length === (e.reminders ?? []).length
    && reminders.every((m, i) => m === e.reminders[i]);
  if (same) return;

  pendingReminders = { id: e.id, revision: e.revision, reminders };
  if (e.recurring) askScope(e, 'Поменяется только напоминание — остальное в событии останется как было.');
  else sendReminders(false);
}

function sendReminders(wholeSeries) {
  if (!pendingReminders) return;
  const sent = write('setReminders', { ...pendingReminders, wholeSeries });
  pendingReminders = null;
  if (!sent) return;

  // Приглушаем строки до ответа, в том числе при смене ключа события.
  document.querySelectorAll('#insp-body .rem-pick').forEach(p => p.classList.add('rem-saving'));
}

/** Ответ приложения. К этому моменту календарь уже перечитан. */
function finishReminders(result, id) {
  if (!result?.ok) toast(result?.message ?? 'Не удалось изменить напоминание');
  if (editing || selectedId !== id) return;
  // В Exchange у встречи после правки новый ключ — его присылает приложение
  reselect(result?.ok ? result.id : id);
}

addEventListener('keydown', e => {
  if (e.key !== 'Escape') return;
  document.querySelectorAll('.rem-pick.open').forEach(p => p.classList.remove('open'));
  if (pendingReminders && scopeOverlay.classList.contains('open')) cancelEditQuestions();
});

// ── Правка события ─────────────────────────────────────────────────────
// Форма открывается на месте карточек события. Отправляется только то, что
// изменили: описание приходит очищенным текстом, и запись его обратно без
// нужды стёрла бы вёрстку приглашения.
let editing = null;          // {id, event, attendees, attendeesLocked}
let pendingEdit = null;      // собранная правка, ждущая ответов на вопросы

const BODY_LIMIT = 4000;     // длиннее тело приходит обрезанным — см. CleanBody
const isExchangeCalendar = id => id.startsWith('exchange:');
const isEmail = s => /^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(s);
const localStamp = (date, time) => `${date}T${time}:00`;

function openEdit(e, draftEdit = null) {
  if (privacyUi.active || busyWriting() || moveDrag) return;
  // Состав правится по адресам; участника без адреса ни оставить, ни убрать
  // осознанно нельзя, поэтому такой список только показываем
  const attendees = (e.attendees ?? []).map(a => ({ ...a }));
  editing = {
    id: e.id,
    event: e,
    attendees,
    attendeesLocked: attendees.some(a => !a.email),
  };
  planner.render();
  $('panel-scroll').scrollTop = 0;

  const calendarLock = attendees.length ? 'Встречи с участниками нельзя переносить или копировать.'
    : !transferUi.allowed(e) ? 'Для этой встречи смена календаря недоступна.'
    : e.recurring ? 'Для всего ряда выбери другой календарь в контекстном меню встречи.' : '';
  const truncated = (e.body?.length ?? 0) > BODY_LIMIT;

  const body = $('insp-body');
  body.classList.add('edit-form');
  body.innerHTML = `
    <div class="card">
      <div class="field-label">Тема</div>
      <input id="edit-subject" class="edit-subject" type="text" maxlength="200">
      <div class="field-label">Календарь</div>
      <div class="picker ${calendarLock ? 'locked' : ''}" id="edit-calendar"></div>
      ${calendarLock ? `<div class="edit-hint">${calendarLock}</div>` : ''}
    </div>
    <div class="card">
      <div class="field-label">Начало</div>
      <div class="edit-when">
        <input id="edit-start-date" type="date"><input id="edit-start-time" type="time" step="300">
      </div>
      <div class="field-label">Окончание</div>
      <div class="edit-when">
        <input id="edit-end-date" type="date"><input id="edit-end-time" type="time" step="300">
      </div>
    </div>
    <div class="card" id="edit-attendees-card">
      <div class="field-label">Участники</div>
      <div id="edit-attendees"></div>
      ${editing.attendeesLocked
        ? `<div class="edit-hint">У части участников нет адреса — состав правится в Outlook.</div>`
        : `<input id="edit-attendee-new" class="att-add" type="text" spellcheck="false"
                  placeholder="Добавить по адресу почты">`}
    </div>
    <div class="card">
      <div class="field-label">Описание</div>
      <textarea id="edit-body" ${truncated ? 'disabled' : ''}></textarea>
      ${truncated ? `<div class="edit-hint">Описание длинное и показано не целиком — здесь не правится.</div>` : ''}
    </div>
    <div class="edit-error" id="edit-error" style="display:none"></div>`;

  $('edit-subject').value = e.subject;
  $('edit-start-date').value = isoLocal(e.start);
  $('edit-start-time').value = hhmm(e.start);
  $('edit-end-date').value = isoLocal(e.end);
  $('edit-end-time').value = hhmm(e.end);
  $('edit-body').value = e.body ?? '';
  // Поля HTML сами нормализуют переносы строк и показывают время без секунд.
  // Сравниваем с тем, что было в форме, а не с исходным текстом сервера.
  editing.initial = editFields();
  if (draftEdit) {
    editing.attendees = draftEdit.attendees;
    for (const [id, value] of Object.entries(draftEdit.fields)) $(id).value = value;
  }

  // Свой календарь в списке есть всегда, даже если писать в него нельзя
  const options = calendarChoices(e.calendarId);
  const choice = draftEdit?.calendar ?? e.calendarId;
  renderPicker($('edit-calendar'), options, options.some(c => c.id === choice) ? choice : null);
  $('edit-calendar').inert = !!calendarLock;
  $('edit-calendar').addEventListener('change', syncAttendeesCard);

  // Сдвиг начала тянет за собой окончание — длительность встречи сохраняется
  let length = e.end - e.start;
  const readStart = () => new Date(localStamp($('edit-start-date').value, $('edit-start-time').value));
  const readEnd = () => new Date(localStamp($('edit-end-date').value, $('edit-end-time').value));
  if (draftEdit && readEnd() > readStart()) length = readEnd() - readStart();
  for (const id of ['edit-start-date', 'edit-start-time'])
    $(id).addEventListener('change', () => {
      const start = readStart();
      if (isNaN(start)) return;
      const end = new Date(start.getTime() + length);
      $('edit-end-date').value = isoLocal(end);
      $('edit-end-time').value = hhmm(end);
    });
  for (const id of ['edit-end-date', 'edit-end-time'])
    $(id).addEventListener('change', () => {
      const span = readEnd() - readStart();
      if (span > 0) length = span;
    });

  $('edit-attendee-new')?.addEventListener('keydown', ev => {
    if (ev.key !== 'Enter') return;
    ev.preventDefault();
    addAttendeeFromInput();
  });

  renderEditAttendees();
  syncAttendeesCard();

  $('insp-status').style.display = 'none';
  const bar = $('insp-edit');
  bar.style.display = '';
  bar.innerHTML = `<button id="edit-cancel">Отмена</button>
    <button id="edit-save" class="primary">Сохранить</button>`;
  $('edit-cancel').addEventListener('click', closeEdit);
  $('edit-save').addEventListener('click', submitEdit);

  $('edit-subject').focus();
}

/** Участники есть только у встреч Exchange — в другом календаре блок прячем. */
function syncAttendeesCard() {
  const on = isExchangeCalendar(editing.event.calendarId)
    && isExchangeCalendar(pickerValue($('edit-calendar')));
  $('edit-attendees-card').style.display = on ? '' : 'none';
}

function renderEditAttendees() {
  const box = $('edit-attendees');
  box.innerHTML = editing.attendees.map((a, i) => {
    const removable = !editing.attendeesLocked && !a.organizer;
    return `<div class="att">
      ${badge(a.response, 15)}
      <span class="att-name" title="${esc(a.email ?? '')}">${esc(a.name || a.email)}${
        a.organizer ? ' <span class="opt">(организатор)</span>' : ''}${
        a.optional ? ' <span class="opt">(необязательно)</span>' : ''}</span>
      ${removable ? `<button class="att-remove" data-index="${i}" title="Убрать из встречи">×</button>` : ''}
    </div>`;
  }).join('') || `<div class="edit-hint" style="margin-top:0">Пока никого — это личный блок времени.</div>`;

  box.querySelectorAll('.att-remove').forEach(button =>
    button.addEventListener('click', () => {
      editing.attendees.splice(Number(button.dataset.index), 1);
      renderEditAttendees();
    }));
}

/** Перенести набранные адреса в список. Возвращает false, если адрес битый. */
function addAttendeeFromInput() {
  const input = $('edit-attendee-new');
  if (!input) return true;

  const typed = input.value.split(/[\s,;]+/).filter(Boolean);
  const broken = typed.find(address => !isEmail(address));
  if (broken) { editError(`Не похоже на адрес: ${broken}`); input.focus(); return false; }

  for (const address of typed) {
    const known = editing.attendees.some(a => a.email?.toLowerCase() === address.toLowerCase());
    if (!known) editing.attendees.push({ name: address, email: address, response: 'unknown' });
  }
  input.value = '';
  editError(null);
  renderEditAttendees();
  return true;
}

function editError(message) {
  const el = $('edit-error');
  if (!el) return;
  el.textContent = message ?? '';
  el.style.display = message ? '' : 'none';
}

function closeEdit() {
  if (!editing) return;
  const id = editing.id;
  editing = null;
  pendingEdit = null;
  // Событие могло исчезнуть, пока шла правка, — тогда панель просто пустеет
  const event = events.find(e => e.id === id);
  if (event && !awaitingRead(event)) select(id); else clearSelection();
  applyInspectorVisibility();
}

function editFields() {
  return {
    subject: $('edit-subject').value,
    body: $('edit-body').value,
    startLocal: localStamp($('edit-start-date').value, $('edit-start-time').value),
    endLocal: localStamp($('edit-end-date').value, $('edit-end-time').value),
  };
}

function submitEdit() {
  if (transferUi.opened || busyWriting() || !editing) return;
  const e = editing.event;
  if (awaitingRead(e)) { editError(readPendingMessage(e)); return; }
  const initial = editing.initial;
  const fields = editFields();
  if (!addAttendeeFromInput()) return;

  const subject = fields.subject.trim();
  if (!subject) { editError('Тема не может быть пустой'); $('edit-subject').focus(); return; }

  const calendarId = pickerValue($('edit-calendar'));
  if (!calendarId) { editError('Выбери доступный календарь'); return; }
  const changes = {};

  if (fields.subject !== initial.subject) changes.subject = subject;
  if (fields.startLocal !== initial.startLocal || fields.endLocal !== initial.endLocal) {
    const start = new Date(fields.startLocal), end = new Date(fields.endLocal);
    if (isNaN(start) || isNaN(end)) { editError('Проверь дату и время'); return; }
    if (end <= start) { editError('Окончание должно быть позже начала'); return; }
    changes.startLocal = fields.startLocal;
    changes.endLocal = fields.endLocal;
  }

  if (!$('edit-body').disabled && fields.body !== initial.body) changes.body = fields.body.trim();

  // Состав сравниваем по адресам: порядок и регистр значения не имеют
  const inExchange = isExchangeCalendar(e.calendarId) && isExchangeCalendar(calendarId);
  const key = list => list.map(a => (a.email ?? '').toLowerCase()).sort().join('\n');
  const peopleChanged = inExchange && !editing.attendeesLocked
    && key(editing.attendees) !== key(e.attendees ?? []);
  if (peopleChanged) changes.attendees = editing.attendees.map(a => a.email);

  const changed = Object.keys(changes).length > 0 || calendarId !== e.calendarId;
  if (!changed) { closeEdit(); return; }
  const payload = { id: e.id, revision: e.revision, calendarId, ...changes };

  editError(null);
  if (calendarId !== e.calendarId) {
    if (e.recurring || editing.attendees.length) {
      editError(e.recurring ? 'Ряд выбирается целиком в меню встречи.' : 'Убери участников до смены календаря.');
      return;
    }
    if (changes.startLocal && outsideInterval(new Date(changes.startLocal), new Date(changes.endLocal))) {
      editError(RANGE_ERROR);
      return;
    }
    transferUi.open(e, payload, true);
    return;
  }

  // Письмо может уйти только из Exchange и только когда во встрече есть люди
  const people = [...(e.attendees ?? []), ...editing.attendees].some(a => !a.organizer);
  pendingEdit = { payload, event: e, askNotify: inExchange && people };

  if (e.recurring) askScope(e);
  else askEditNotify();
}

const scopeOverlay = $('scope-overlay');
const editNotifyOverlay = $('edit-notify-overlay');
const SCOPE_NOTE = $('scope-note').textContent;

/** Вопрос «эту или весь ряд». Пояснение у правки и у напоминания своё. */
function askScope(e, note = SCOPE_NOTE) {
  $('scope-what').textContent = `«${e.subject}» повторяется.`;
  $('scope-note').textContent = note;
  scopeOverlay.classList.add('open');
  $('scope-one').focus();
}

function pickScope(wholeSeries) {
  scopeOverlay.classList.remove('open');
  if (pendingReminders) { sendReminders(wholeSeries); return; }
  if (!pendingEdit) return;
  pendingEdit.payload.wholeSeries = wholeSeries;
  askEditNotify();
}

function askEditNotify() {
  if (!pendingEdit) return;
  // Проверяем после выбора области, но до вопроса о рассылке. Дата всего
  // ряда не меняется. У одной встречи дата может выйти за пределы загрузки.
  const { startLocal, endLocal, wholeSeries } = pendingEdit.payload;
  if (!wholeSeries && startLocal && outsideInterval(new Date(startLocal), new Date(endLocal))) {
    pendingEdit = null;
    if (moveDrag) { cancelMove(); toast(RANGE_ERROR); }
    else editError(RANGE_ERROR);
    return;
  }
  if (!pendingEdit.askNotify) { sendEdit(false); return; }

  $('edit-notify-what').textContent = `«${pendingEdit.event.subject}»`
    + (pendingEdit.payload.wholeSeries ? ', весь ряд повторов' : '');
  editNotifyOverlay.classList.add('open');
  $('edit-notify-no').focus();
}

function sendEdit(notify) {
  editNotifyOverlay.classList.remove('open');
  if (!pendingEdit) return;

  if (!write('updateEvent', { ...pendingEdit.payload, notify })) return;
  pendingEdit = null;

  // Правку отправило перетаскивание — формы нет, ждёт сам блок
  if (moveDrag) { moveDrag.phase = 'saving'; positionEvents(); return; }
  lockEditForm();
}

function lockEditForm() {
  $('insp-body').inert = true;
  $('edit-save').disabled = true;
  $('edit-cancel').disabled = true;
  $('edit-save').textContent = 'Сохраняю…';
}

/** Отмена в любом из вопросов возвращает к форме: ничего ещё не отправлено. */
function cancelEditQuestions() {
  scopeOverlay.classList.remove('open');
  editNotifyOverlay.classList.remove('open');
  pendingEdit = null;
  pendingReminders = null;
  cancelMove();
}

$('scope-cancel').addEventListener('click', cancelEditQuestions);
$('scope-series').addEventListener('click', () => pickScope(true));
$('scope-one').addEventListener('click', () => pickScope(false));
$('edit-notify-cancel').addEventListener('click', cancelEditQuestions);
$('edit-notify-yes').addEventListener('click', () => sendEdit(true));
$('edit-notify-no').addEventListener('click', () => sendEdit(false));

for (const box of [scopeOverlay, editNotifyOverlay])
  box.addEventListener('mousedown', e => { if (e.target === box) cancelEditQuestions(); });

addEventListener('keydown', e => {
  if (e.key === 'Escape' && moveDrag && moveDrag.phase !== 'saving') { cancelEditQuestions(); return; }
  if (e.key !== 'Escape' || !editing) return;
  if (scopeOverlay.classList.contains('open') || editNotifyOverlay.classList.contains('open'))
    cancelEditQuestions();
  // Пока идёт сохранение, форму не бросаем: ответ сервера ещё придёт
  else if (!$('edit-save')?.disabled && !document.querySelector('.overlay.open')) closeEdit();
});

/** Ответ приложения на правку. К этому моменту календарь уже перечитан. */
function finishEdit(result) {
  if (moveDrag?.phase === 'saving') { finishMove(result); return; }
  if (!editing) return;

  if (!result?.ok) {
    $('insp-body').inert = false;
    $('edit-save').disabled = false;
    $('edit-cancel').disabled = false;
    $('edit-save').textContent = 'Сохранить';
    editError(result?.message ?? 'Не удалось сохранить событие');
    return;
  }

  editing = null;
  // У события после правки новый ключ — его присылает приложение
  if (result.id && events.some(e => e.id === result.id)) select(result.id);
  else clearSelection();
  applyInspectorVisibility();
}

// ── Масштаб и слежение за текущим моментом ─────────────────────────────
const baseHour = () => clamp(scroller.clientHeight / 24, MIN_HOUR, MAX_HOUR);
let plannedScroll = null;
let idleTimer = null;

function scrollTo(px) {
  grid.classList.toggle('daytime', monitor.active && !settings.expandMonitorHours && autoCenter);
  scroller.scrollTop = clamp(px, 0, scroller.scrollHeight - scroller.clientHeight);
  // Событие scroll может прийти и после следующего кадра, особенно при
  // изменении масштаба. Учитываем округление позиции самим браузером.
  plannedScroll = scroller.scrollTop;
}

function centerNow() {
  if (monitor.active) scrollTo(y(monitor.firstHour() * 60));
  else scrollTo(y(minutesOf(new Date())) - scroller.clientHeight / 2);
}
const centerMinute = () => (scroller.scrollTop + scroller.clientHeight / 2) / HOUR * 60;

function relayout(anchor = null, segments) {
  if (monitor.active && (moveDrag || dragging || draft || overlay.classList.contains('open'))) {
    if (segments) { positionEvents(segments); markPast(); }
    return;
  }
  HOUR = monitor.active ? monitor.hourHeight() : baseHour() * settings.zoom;
  grid.classList.toggle('dense', monitor.active && HOUR < 24);
  document.documentElement.style.setProperty('--hour-h', HOUR + 'px');
  positionEvents(segments);
  drawNow();

  zoomInBtn.disabled  = settings.zoom >= ZOOM_MAX - 1e-6;
  zoomOutBtn.disabled = settings.zoom <= ZOOM_MIN + 1e-6;

  if ((isToday() || monitor.active) && autoCenter && !moveDrag) centerNow();
  else if (anchor) scrollTo(anchor.minute / 60 * HOUR - anchor.offset);
}

// На втором мониторе законченные встречи приглушены, идущая остаётся яркой.
function markPast(now = new Date()) {
  layer.querySelectorAll('.ev').forEach(el =>
    el.classList.toggle('past', monitor.active && isToday() && el.dataset.end <= minutesOf(now)));
}

function drawNow() {
  const now = new Date();
  const first = monitor.active ? monitor.firstHour() : 0;
  const end = monitor.active ? monitor.endHour(now) : 24;
  const dense = grid.classList.contains('dense');
  const showNow = monitor.active && isToday() && (!autoCenter || monitor.withinDay(now));
  nowline.classList.toggle('outside-hours', monitor.active && !monitor.withinDay(now));
  grid.style.setProperty('--now-y', y(minutesOf(now)) + 'px');
  nowline.querySelector('b').textContent = hhmm(now);
  markPast(now);
  grid.querySelectorAll('.hour-label').forEach((label, hour) => {
    // В нижнее поле может попасть часть подписи следующего часа.
    label.parentElement.classList.toggle('outside-hours', hour > end);
    label.classList.toggle('alternate', dense && (hour - first) % 2 !== 0);
    label.classList.toggle('near-now', showNow && Math.abs(y(hour * 60 - minutesOf(now))) < 24);
  });
}

/**
 * Подогнать масштаб под остаток дня: от часа до текущего момента и до часа
 * после конца последнего события. Для не сегодняшнего дня — по первому и
 * последнему событию: «оставшегося» там нет.
 *
 * Если подгонять нечего (событий нет или все уже закончились), ничего не
 * трогаем — молча менять масштаб на произвольный было бы неожиданно.
 */
function fitDay() {
  const list = timedSegments(visibleEvents());
  if (!list.length) return;

  const now = minutesOf(new Date());
  const lastEnd = Math.max(...list.map(e => e.toMin));
  const firstStart = Math.min(...list.map(e => e.fromMin));

  const from = Math.max(0, (isToday() ? now : firstStart) - 60);
  const to = Math.min(24 * 60, lastEnd + 60);
  if (to - from < 30) return;

  const wantedHour = scroller.clientHeight / ((to - from) / 60);
  settings.zoom = clamp(wantedHour / baseHour(), ZOOM_MIN, ZOOM_MAX);
  saveSettings();

  autoCenter = false;           // показываем именно этот отрезок
  clearTimeout(idleTimer);
  relayout();
  scrollTo(from / 60 * HOUR);
}

function setZoom(next, anchor = null) {
  const keep = anchor ?? { minute: centerMinute(), offset: scroller.clientHeight / 2 };
  settings.zoom = clamp(next, ZOOM_MIN, ZOOM_MAX);
  saveSettings();
  relayout(keep);
}

// ── Дни ────────────────────────────────────────────────────────────────
function goToday() {
  // Пока открыт черновик, оставляем под ним исходный день, даже после сна.
  if (overlay.classList.contains('open')) return;
  dayOffset = 0;
  anchorDay = startOfDay(new Date());
  if (monitor.active) monitor.resetRange();
  autoCenter = true;
  renderDay();
}

function shiftDay(delta) { dayOffset += delta; renderDay(); }

/**
 * Листание мини-календаря — ровно на месяц, а не на 28 дней: иначе в длинных
 * месяцах заголовок перескакивает через один. Если в целевом месяце нет
 * такого числа (31 марта → апрель), берём последний день месяца.
 */
function shiftMonth(delta) {
  const d = shownDate();
  const target = new Date(d.getFullYear(), d.getMonth() + delta, d.getDate());
  const expected = new Date(d.getFullYear(), d.getMonth() + delta, 1).getMonth();
  if (target.getMonth() !== expected) target.setDate(0);
  dayOffset = daysBetween(target, anchorDay);
  renderDay();
}

// ── Обработчики ────────────────────────────────────────────────────────
// Перетаскивание, двойной клик по заголовку и изменение размера у краёв
// делает система: зоны объявлены в CSS через -webkit-app-region, а рамку
// для ресайза задаёт WindowChrome. Своей обработки мыши здесь нет намеренно —
// с ней не работали бы прилипание к краям и раскладки окон Windows 11.

$('win-min')  .addEventListener('click', () => send('minimizeWindow'));
$('win-max')  .addEventListener('click', () => send('toggleMaximizeWindow'));
$('win-close').addEventListener('click', () => send('closeWindow'));

$('toggle-sidebar').addEventListener('click', () => {
  if (monitor.active || compact.matches) { monitor.toggleCalendars(); return; }
  settings.sidebarCollapsed = !settings.sidebarCollapsed;
  applySidebar(settings.sidebarCollapsed);
  saveSettings();
  relayout();
});

$('toggle-inspector').addEventListener('click', () => {
  settings.inspectorPinned = !settings.inspectorPinned;
  if (!settings.inspectorPinned) clearSelection();
  saveSettings();
  applyInspectorVisibility();
  relayout();
});

$('day-prev') .addEventListener('click', () => shiftDay(-1));
$('day-next') .addEventListener('click', () => shiftDay(1));
$('day-today').addEventListener('click', () => { clearTimeout(idleTimer); goToday(); });
$('grid-prev') .addEventListener('click', () => shiftDay(-1));
$('grid-next') .addEventListener('click', () => shiftDay(1));
$('grid-today').addEventListener('click', () => { clearTimeout(idleTimer); goToday(); });
$('mini-prev')     .addEventListener('click', () => shiftMonth(-1));
$('mini-next')     .addEventListener('click', () => shiftMonth(1));

zoomInBtn .addEventListener('click', () => setZoom(settings.zoom * ZOOM_STEP));
zoomOutBtn.addEventListener('click', () => setZoom(settings.zoom / ZOOM_STEP));
$('zoom-fit').addEventListener('click', fitDay);

// Вид по умолчанию: обычный масштаб и снова следим за текущим моментом —
// иначе после подгонки день так и остался бы прокрученным вручную
$('zoom-reset').addEventListener('click', () => {
  clearTimeout(idleTimer);
  autoCenter = isToday();
  setZoom(1);
});

// Ctrl + колесо — масштаб вокруг точки под курсором. Без preventDefault
// движок отмасштабирует страницу целиком.
scroller.addEventListener('wheel', e => {
  if (!e.ctrlKey) return;
  e.preventDefault();
  if (monitor.active) return;
  const offset = e.clientY - scroller.getBoundingClientRect().top;
  const minute = (scroller.scrollTop + offset) / HOUR * 60;
  setZoom(settings.zoom * (e.deltaY < 0 ? 1.12 : 1 / 1.12), { minute, offset });
}, { passive: false });

for (const host of [layer, $('allday-items')]) host.addEventListener('click', e => {
  if (suppressClick) return;        // это было отпускание после перетаскивания
  const el = e.target.closest('.ev');
  if (el) select(el.dataset.id);
});

scroller.addEventListener('click', e => {
  if (suppressClick || e.target.closest('.ev')) return;
  clearSelection();
  applyInspectorVisibility();
});

scroller.addEventListener('scroll', () => {
  // Сетка уехала под неподвижным курсором — блок должен остаться под ним
  if (moveDrag?.phase === 'drag') dragTo();
  if (scroller.scrollTop === plannedScroll) return;
  plannedScroll = null;
  if (grid.classList.contains('daytime')) {
    grid.classList.remove('daytime');
    // При ручной прокрутке возвращаются детали пограничных встреч.
    // Размер самих карточек при этом не меняется, ResizeObserver не сработает.
    fitEventTitles(layer.querySelectorAll('.crosses-hours'));
  }
  autoCenter = false;
  clearTimeout(idleTimer);
  idleTimer = setTimeout(() => {
    autoCenter = true;
    if (monitor.active) relayout();
    else centerNow();
  }, 120_000);
});

// Ушёл на другой день и переключился на другое окно — через две минуты
// календарь сам вернётся на сегодня
const AWAY_MS = 120_000;
let awayTimer = null;
addEventListener('blur', () => {
  if (isToday()) return;
  clearTimeout(awayTimer);
  awayTimer = setTimeout(goToday, AWAY_MS);
});
addEventListener('focus', () => clearTimeout(awayTimer));

addEventListener('resize', () => relayout());

// ── Тик ────────────────────────────────────────────────────────────────
const TICK_MS = 30_000;
let lastTick = Date.now();

// Попадаем на смену минуты, даже если окно запущено в середине минуты.
function scheduleTick() {
  setTimeout(tick, TICK_MS - Date.now() % TICK_MS);
}

function tick() {
  scheduleTick();
  const now = Date.now();
  const gap = now - lastTick;
  lastTick = now;

  // Разрыв заметно больше периода — машина спала или приложение висело
  const wokeUp = gap > TICK_MS * 4;
  const rolledOver = !sameDay(new Date(), anchorDay);
  updateSyncLabels();
  if ((wokeUp || rolledOver) && !overlay.classList.contains('open')) { goToday(); return; }

  planner.render();
  drawNow();
  if (monitor.active) {
    if (autoCenter && (HOUR !== monitor.hourHeight() ||
        Math.abs(scroller.scrollTop - y(monitor.firstHour() * 60)) > 1)) relayout();
    return;
  }
  if (isToday() && autoCenter && !moveDrag) centerNow();
}
scheduleTick();

// ── Новое событие: рисуем промежуток прямо в сетке ─────────────────────
const SNAP_MIN = 15;                 // шаг округления времени
const MIN_DRAG_PX = 4;               // ниже этого считаем, что это клик, а не рисование

const ghost = $('ghost');
const overlay = $('new-overlay');

// Рисование и его результат — разные вещи. Черновик живёт, пока открыто окно
// создания, а отслеживание мыши должно кончаться на отпускании кнопки: иначе
// заготовка продолжает тянуться за курсором поверх открытого окна.
let dragging = null;                 // {anchorMin, startY, drawing}
let draft = null;                    // {fromMin, toMin}
let newEventDate = null;             // локальная дата, показанная в форме

function resetSaveButton() {
  overlay.querySelectorAll('input, .picker').forEach(el => { el.inert = false; });
  $('new-cancel').disabled = false;
  $('new-save').disabled = false;
  $('new-save').textContent = 'Создать';
}

const snap = m => Math.round(m / SNAP_MIN) * SNAP_MIN;
const minuteAtY = clientY =>
  clamp((clientY - grid.getBoundingClientRect().top) / HOUR * 60, 0, 24 * 60);

const asTime = m => `${pad(Math.floor(m / 60) % 24)}:${pad(Math.round(m) % 60)}`;

function showGhost(fromMin, toMin) {
  ghost.style.display = '';
  ghost.style.top = fromMin / 60 * HOUR + 'px';
  ghost.style.height = Math.max((Math.min(toMin, 1440) - fromMin) / 60 * HOUR, 2) + 'px';
  ghost.textContent = `${asTime(fromMin)} — ${toMin === 1440 ? '24:00' : asTime(toMin)}`;
}

function hideGhost() {
  ghost.style.display = 'none';
  ghost.classList.remove('pending');
  dragging = null;
  draft = null;
}

const ICON_HOURGLASS = `<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.4"
  stroke-linecap="round" stroke-linejoin="round"><path d="M4 2h8M4 14h8M5 2v2.6L8 8l3-3.4V2M5 14v-2.6L8 8l3 3.4V14"/></svg>`;

const ICON_TRASH = `<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.4"
  stroke-linecap="round" stroke-linejoin="round"><path d="M2.6 4.2h10.8M6.4 4.2V2.8h3.2v1.4M4 4.2l.7 8.4a1 1 0 0 0 1 .9h4.6a1 1 0 0 0 1-.9L12 4.2M6.6 6.8v4M9.4 6.8v4"/></svg>`;

scroller.addEventListener('mousedown', e => {
  // По событию — выбор, по кнопкам масштаба — их дело; рисуем только по пустому
  if (privacyUi.active || e.button !== 0 || editing || activeWrite || e.target.closest('.ev, .zoom')) return;

  dragging = { anchorMin: snap(minuteAtY(e.clientY)), startY: e.clientY, drawing: false };
  e.preventDefault();               // иначе тянется выделение текста
});

addEventListener('mousemove', e => {
  if (!dragging) return;
  if (!dragging.drawing && Math.abs(e.clientY - dragging.startY) < MIN_DRAG_PX) return;

  dragging.drawing = true;
  const current = snap(minuteAtY(e.clientY));
  draft = {
    fromMin: Math.min(dragging.anchorMin, current),
    toMin: Math.max(dragging.anchorMin, current),
  };
  showGhost(draft.fromMin, draft.toMin);
});

addEventListener('mouseup', () => {
  if (!dragging) return;

  const drew = dragging.drawing;
  dragging = null;                  // рисование кончилось вместе с кнопкой мыши

  if (!drew || !draft || draft.toMin - draft.fromMin < SNAP_MIN) { hideGhost(); return; }

  // Заготовку не убираем: она остаётся на сетке, пока идёт создание, чтобы
  // было видно, куда именно встанет событие
  openNewEvent(draft.fromMin, draft.toMin);
});

function openNewEvent(fromMin, toMin, fromSearch = false, saved = null) {
  if (privacyUi.active || overlay.classList.contains('open')) return;
  if (editing || moveDrag || busyWriting()) {
    hideGhost();
    if (editing) toast('Сначала заверши правку события');
    return;
  }
  const day = saved ? parseLocal(saved.date) : shownDate();
  if (!saved && outsideWindow(day)) {
    hideGhost();
    toast('Выбери день в загруженном периоде календаря');
    return;
  }
  newEventDate = isoLocal(day);
  planner.prepareDraft(fromSearch, saved?.searchOptions);
  clearTimeout(awayTimer);
  const writable = calendars.filter(c => c.canCreate !== false);
  if (!writable.length && !saved) {
    hideGhost();
    toast('Нет доступных календарей для записи');
    return;
  }
  // Календарь по умолчанию из настроек; если он исчез — первый доступный
  const preferred = writable.some(c => c.id === settings.defaultCalendarId)
    ? settings.defaultCalendarId
    : writable[0]?.id ?? null;
  renderPicker($('new-calendar'), writable, saved?.calendar ?? preferred);
  const remembered = settings.newEventReminder ?? 15;
  renderReminderPicker($('new-reminder'), saved ? saved.reminder : remembered >= 0 ? remembered : null);

  $('new-when').textContent = longDate(day);
  $('new-subject').value = saved?.subject ?? '';
  // Нарисованное мышью время — только предложение, его можно поправить
  $('new-start').value = saved?.start ?? asTime(fromMin);
  $('new-end').value = saved?.end ?? asTime(toMin);
  const tomorrow = new Date(day);
  tomorrow.setDate(day.getDate() + 1);
  $('new-next-day').checked = saved?.nextDay ?? (toMin >= 1440);
  $('new-end-label').textContent = `Окончание на следующий день, ${tomorrow.getDate()} ${MONTHS[tomorrow.getMonth()]}`;
  $('new-error').style.display = 'none';
  $('new-save').disabled = false;

  overlay.classList.add('open');
  if (saved && fromSearch) planner.validateDraft(readTime('new-start'), newEndMinutes());
  $('new-subject').focus();
}

/**
 * Выбор напоминания в окне создания. Значение — минуты до начала в
 * data-value, пустое — без напоминания.
 */
function renderReminderPicker(el, value) {
  el.dataset.value = value ?? '';
  const choices = [null, ...[...new Set([...REMINDER_CHOICES, ...(value !== null ? [value] : [])])]
    .sort((a, b) => a - b)];

  el.innerHTML = `
    <button type="button" class="picker-value">${reminderChoice(value)}</button>
    <div class="picker-menu">${choices.map(m =>
      `<button type="button" data-minutes="${m ?? ''}" class="${m === value ? 'on' : ''}">${
        reminderChoice(m)}</button>`).join('')}</div>`;

  el.querySelector('.picker-value').addEventListener('click', e => {
    e.stopPropagation();
    document.querySelectorAll('.picker.open').forEach(p => { if (p !== el) p.classList.remove('open'); });
    el.classList.toggle('open');
  });

  el.querySelectorAll('.picker-menu button').forEach(button =>
    button.addEventListener('click', () => {
      el.classList.remove('open');
      renderReminderPicker(el, button.dataset.minutes === '' ? null : Number(button.dataset.minutes));
    }));
}

/** Время из поля в минуты от полуночи; null, если поле пустое или битое. */
function readTime(id) {
  const value = $(id).value;
  if (!/^\d{1,2}:\d{2}$/.test(value)) return null;
  const [h, m] = value.split(':').map(Number);
  return h > 23 || m > 59 ? null : h * 60 + m;
}

function closeNewEvent() {
  if (writing('createEvent')) return;
  overlay.classList.remove('open');
  resetSaveButton();
  hideGhost();
  if (monitor.active) relayout();
}

function submitNewEvent() {
  if (activeWrite || !overlay.classList.contains('open')) return;
  const subject = $('new-subject').value.trim();
  if (!subject) { $('new-subject').focus(); return; }

  const fromMin = readTime('new-start');
  const toMin = newEndMinutes();
  const fail = message => {
    $('new-error').textContent = message;
    $('new-error').style.display = '';
  };

  if (fromMin === null || toMin === null) { fail('Проверь время начала и окончания'); return; }
  if (toMin <= fromMin) { fail('Окончание должно быть позже начала'); return; }
  if (toMin - fromMin > 1440) { fail('Событие может длиться не более суток'); return; }
  const day = parseLocal(newEventDate);
  const start = new Date(day), end = new Date(day);
  start.setMinutes(fromMin);
  end.setMinutes(toMin);
  if (outsideInterval(start, end)) { fail(RANGE_ERROR); return; }
  if (!planner.validateDraft(fromMin, toMin)) return;

  // Заготовка превращается в подобие будущей встречи: тема и цвет календаря
  // уже настоящие, но блок приглушён и помечен песочными часами
  const calendar = calendars.find(c => c.id === pickerValue($('new-calendar')));
  if (!calendar || calendar.canCreate === false) { fail('Выбери доступный календарь'); return; }
  const color = calendar?.color ?? '#8e8e93';

  showGhost(fromMin, toMin);
  ghost.classList.add('pending');
  ghost.style.setProperty('--c', color);
  ghost.style.setProperty('--bg', tint(color));
  ghost.innerHTML = `${ICON_HOURGLASS}<span>${esc(subject)}</span>`;

  $('new-error').style.display = 'none';
  $('new-save').disabled = true;
  $('new-cancel').disabled = true;
  $('new-save').textContent = 'Создаю…';
  overlay.querySelectorAll('input, .picker').forEach(el => { el.inert = true; });

  // Выбор напоминания запоминается: следующее событие предложит его же
  const reminderValue = pickerValue($('new-reminder'));
  const reminder = reminderValue === '' ? null : Number(reminderValue);
  if ((settings.newEventReminder ?? 15) !== (reminder ?? -1)) {
    settings.newEventReminder = reminder ?? -1;
    saveSettings();
  }

  write('createEvent', {
    calendarId: pickerValue($('new-calendar')),
    fromSearch: planner.isSearchDraft(),
    ...planner.searchOptions(),
    subject,
    startLocal: localStamp(newEventDate, asTime(fromMin)),
    endLocal: localStamp(isoLocal(end), asTime(toMin)),
    reminders: reminder === null ? [] : [reminder],
  });
}

function newEndMinutes() {
  const end = readTime('new-end');
  return end === null ? null : end + ($('new-next-day').checked ? 1440 : 0);
}

$('new-cancel').addEventListener('click', closeNewEvent);
$('new-save').addEventListener('click', submitNewEvent);
overlay.addEventListener('mousedown', e => { if (e.target === overlay) closeNewEvent(); });

addEventListener('keydown', e => {
  if (!overlay.classList.contains('open')) return;
  if (e.key === 'Escape') closeNewEvent();
  // У кнопок свой click по Enter (в том числе у «Отмена» и выбора календаря).
  if (e.key === 'Enter' && !e.isComposing && e.target instanceof HTMLInputElement && overlay.contains(e.target)) {
    e.preventDefault();
    if (!e.repeat) submitNewEvent();
  }
});

$('open-settings').addEventListener('click', () => send('openAccounts'));

$('new-event').addEventListener('click', () => {
  const now = minutesOf(new Date());
  const start = snap(now) === 1440 ? now : snap(now);
  openNewEvent(start, start + 60);
});

// ── Перенос события мышью ──────────────────────────────────────────────
// Блок тащат по сетке дня: длительность сохраняется, меняется время начала.
// Отпускание — та же правка времени, что и в панели события, с теми же
// вопросами: «только эта или весь ряд» и «оповестить участников?».
const EDGE_PX = 36;                  // у края сетки она прокручивается сама
let moveDrag = null;                 // {id, event, originMin, startMin, lengthMin, grabMin, startY, lastY, phase}
let suppressClick = false;

layer.addEventListener('mousedown', e => {
  if (privacyUi.active || e.button !== 0 || editing || moveDrag || activeWrite) return;
  const el = e.target.closest('.ev');
  const event = el && events.find(x => x.id === el.dataset.id);
  if (!event?.canEdit || awaitingRead(event)) return;
  // У продолжения нет начала в этом дне. Его даты меняются в панели.
  if (!sameDay(event.start, shownDate())) return;

  const startMin = minutesOf(event.start);
  moveDrag = {
    id: event.id, event,
    originMin: startMin, startMin,
    lengthMin: (event.end - event.start) / 60000,
    grabMin: minuteAtY(e.clientY) - startMin,   // за какое место блока взялись
    startY: e.clientY, lastY: e.clientY,
    phase: 'press',                  // press → drag → dropped → saving
  };
  e.preventDefault();                // иначе тянется выделение текста
});

addEventListener('mousemove', e => {
  if (!moveDrag || (moveDrag.phase !== 'press' && moveDrag.phase !== 'drag')) return;
  if (moveDrag.phase === 'press') {
    if (Math.abs(e.clientY - moveDrag.startY) < MIN_DRAG_PX) return;
    moveDrag.phase = 'drag';
    requestAnimationFrame(edgeScroll);
  }
  moveDrag.lastY = e.clientY;
  dragTo();
});

function dragTo() {
  moveDrag.startMin = clamp(snap(minuteAtY(moveDrag.lastY) - moveDrag.grabMin), 0, 24 * 60 - SNAP_MIN);
  placeMoved();
}

/** Курсор у края сетки — она едет сама, иначе утро в вечер не перетащить. */
function edgeScroll() {
  if (moveDrag?.phase !== 'drag') return;
  const box = scroller.getBoundingClientRect();
  if (moveDrag.lastY < box.top + EDGE_PX) scroller.scrollTop -= 10;
  else if (moveDrag.lastY > box.bottom - EDGE_PX) scroller.scrollTop += 10;
  requestAnimationFrame(edgeScroll);
}

/**
 * Поставить перетаскиваемый блок на его текущее место. Зовётся и из
 * раскладки: сетка перерисовывается на каждом обновлении данных, и без этого
 * блок посреди перетаскивания прыгал бы обратно.
 */
function placeMoved() {
  layer.querySelectorAll('.ev.dragging, .ev.moving').forEach(el => {
    el.classList.remove('dragging', 'moving');
    el.querySelector('.ev-move-time')?.remove();
  });
  if (!moveDrag || moveDrag.phase === 'press') return;

  const el = [...layer.querySelectorAll('.ev')].find(x => x.dataset.id === moveDrag.id);
  if (!el) return;
  el.classList.add(moveDrag.phase === 'drag' ? 'dragging' : 'moving');
  el.style.top = y(moveDrag.startMin) + 'px';
  el.querySelector('.ev-content').insertAdjacentHTML('afterbegin', `<span class="ev-move-time">${
    asTime(moveDrag.startMin)} — ${asTime(moveDrag.startMin + moveDrag.lengthMin)}</span>`);
}

addEventListener('mouseup', () => {
  if (!moveDrag || (moveDrag.phase !== 'press' && moveDrag.phase !== 'drag')) return;
  if (moveDrag.phase === 'press') { moveDrag = null; return; }      // обычный клик

  // Следом придёт click по тому же блоку — выбирать событие он не должен
  suppressClick = true;
  setTimeout(() => { suppressClick = false; }, 0);

  const { event, startMin, lengthMin } = moveDrag;
  if (startMin === moveDrag.originMin) { cancelMove(); return; }
  moveDrag.phase = 'dropped';
  placeMoved();

  const day = shownDate();
  const at = minutes => {
    const d = new Date(day);
    d.setHours(0, minutes, 0, 0);
    return localStamp(isoLocal(d), hhmm(d));
  };
  const exchange = isExchangeCalendar(event.calendarId);
  pendingEdit = {
    payload: {
      id: event.id, revision: event.revision, calendarId: event.calendarId,
      startLocal: at(startMin), endLocal: at(startMin + lengthMin),
    },
    event,
    // Письмо может уйти только из Exchange и только когда во встрече есть люди
    askNotify: exchange && (event.attendees ?? []).some(a => !a.organizer),
  };

  if (event.recurring) askScope(event);
  else askEditNotify();
});

/** Вернуть блок на место: перетаскивание отменили или сервер отказал. */
function cancelMove() {
  if (!moveDrag) return;
  moveDrag = null;
  // Во время перетаскивания масштаб заморожен. К ответу сервера уже
  // могло измениться время последней встречи.
  if (monitor.active) relayout();
  else positionEvents();
}

/** Ответ приложения на перенос мышью. К этому моменту календарь уже перечитан. */
function finishMove(result) {
  const moveId = moveDrag.id;
  const wasSelected = selectedId === moveId;
  cancelMove();

  if (!result?.ok) {
    if (wasSelected) reselect(moveId);
    toast(result?.message ?? 'Не удалось перенести событие');
    return;
  }
  // У события после переноса новый ключ — его присылает приложение
  if (wasSelected) reselect(result.id);
}

// ── Удаление события ───────────────────────────────────────────────────
// Меню учитывает права на событие. Область удаления ряда выбирается отдельно.
const eventMenu = $('event-menu');
const deleteOverlay = $('delete-overlay');
let deleteTarget = null;

layer.addEventListener('contextmenu', e => {
  const el = e.target.closest('.ev');
  if (!el) return;
  e.preventDefault();
  if (busyWriting() || editing || moveDrag || document.querySelector('.overlay.open')) return;

  deleteTarget = events.find(x => x.id === el.dataset.id) ?? null;
  if (!deleteTarget) return;
  if (awaitingRead(deleteTarget)) { toast(readPendingMessage(deleteTarget)); return; }
  select(el.dataset.id);

  // Пункты меню зависят от события: ссылка, приглашение, повторяемость
  const show = (selector, on) => eventMenu.querySelectorAll(selector)
    .forEach(node => node.style.display = on ? '' : 'none');

  show('#event-join', !!deleteTarget.joinUrl);
  show('[data-part="respond"]', deleteTarget.canRespond);
  show('[data-part="series"]', deleteTarget.canRespond && deleteTarget.recurring);

  const targets = moveTargets(deleteTarget);
  const canDelete = deleteTarget.canDelete === true;
  if (!canDelete && !targets.length && !deleteTarget.joinUrl && !deleteTarget.canRespond) return;
  show('#event-delete', canDelete);
  show('#delete-separator', canDelete && (targets.length || deleteTarget.joinUrl || deleteTarget.canRespond));
  show('[data-part="move"]', targets.length > 0);
  // Над первым пунктом меню разделитель не нужен
  if (!deleteTarget.joinUrl && !deleteTarget.canRespond) show('.menu-sep[data-part="move"]', false);
  $('event-move-list').innerHTML = targets
    .map(c => `<button data-move="${esc(c.id)}">${calendarLabel(c)}</button>`).join('');

  // Меню держим в пределах окна
  eventMenu.classList.add('open');
  const box = eventMenu.getBoundingClientRect();
  const left = Math.min(e.clientX, innerWidth - box.width - 8);
  eventMenu.style.left = left + 'px';
  eventMenu.style.top = Math.min(e.clientY, innerHeight - box.height - 8) + 'px';
  eventMenu.classList.toggle('flip', left + box.width + SUBMENU_ROOM > innerWidth);
});

// ── Перенос и копирование в другой календарь ────────────────────────────
const SUBMENU_ROOM = 240;            // сколько места справа нужно подменю

/** Куда событие можно перенести. Пусто — пункта в меню нет. */
function moveTargets(e) {
  if (!transferUi.allowed(e) || editing || activeWrite) return [];
  return calendars.filter(c => c.canCreate && c.id !== e.calendarId);
}

$('event-move-list').addEventListener('click', e => {
  const button = e.target.closest('button[data-move]');
  if (!button || !deleteTarget) return;
  eventMenu.classList.remove('open');

  const to = moveTargets(deleteTarget).find(c => c.id === button.dataset.move);
  if (!to) { toast('Календарь недоступен для записи'); return; }
  transferUi.open(deleteTarget, { id: deleteTarget.id, revision: deleteTarget.revision, calendarId: to.id });
});

/** Выбрать событие под новым ключом; не нашлось — панель пустеет. */
function reselect(id) {
  if (id && events.some(e => e.id === id)) select(id); else clearSelection();
  applyInspectorVisibility();
}

let toastTimer = null;
function toast(message) {
  $('toast').textContent = message;
  $('toast').classList.add('open');
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => $('toast').classList.remove('open'), 7000);
}

$('event-join').addEventListener('click', () => {
  eventMenu.classList.remove('open');
  if (deleteTarget?.joinUrl) joinUi.open(deleteTarget);
});

// Для меню события и «Моего статуса» действует одно подтверждение ответа.
eventMenu.querySelectorAll('[data-respond], [data-respond-series]').forEach(button => {
  button.addEventListener('click', () => {
    eventMenu.classList.remove('open');
    const series = 'respondSeries' in button.dataset;
    invitationsUi.open(deleteTarget, button.dataset.respondSeries ?? button.dataset.respond, series);
  });
});

addEventListener('mousedown', e => {
  if (!e.target.closest('#event-menu')) eventMenu.classList.remove('open');
}, true);

$('event-delete').addEventListener('click', () => {
  eventMenu.classList.remove('open');
  if (!deleteTarget?.canDelete || busyWriting()) return;

  const cal = calendars.find(c => c.id === deleteTarget.calendarId);
  $('delete-what').textContent =
    `«${deleteTarget.subject}», ${longDate(deleteTarget.start)}, ${hhmm(deleteTarget.start)} — ${hhmm(deleteTarget.end)}`
    + (cal ? `, ${cal.name}` : '');

  $('delete-scope').hidden = !(deleteTarget.recurring && cal?.group === 'iCloud');
  $('delete-scope').disabled = $('delete-cancel').disabled = false;
  $('delete-scope').querySelectorAll('input').forEach(input => { input.checked = false; });
  $('delete-error').style.display = 'none';
  showDeleteScope();
  deleteOverlay.classList.add('open');
  $('delete-cancel').focus();
});

function deleteScope() {
  if ($('delete-scope').hidden) return 'one';
  return $('delete-scope').querySelector('input:checked')?.value;
}

function showDeleteScope() {
  const scope = deleteScope();
  $('delete-confirm').disabled = !scope;
  $('delete-confirm').textContent = scope === 'series' ? 'Удалить весь ряд' : 'Удалить';
  $('delete-note').textContent = scope === 'series'
    ? 'Исчезнут все встречи ряда, включая прошедшие и изменённые.'
    : !scope ? 'Выбери, какие встречи удалить.' : deleteTarget.recurring
    ? 'Остальные даты останутся в календаре.'
    : deleteTarget.attendees?.length ? 'Участникам отмена не рассылается — событие исчезнет только у тебя.'
    : 'Событие исчезнет из календаря.';
}

function closeDelete() {
  if (writing('deleteEvent')) return;
  deleteOverlay.classList.remove('open');
  deleteTarget = null;
}

$('delete-scope').addEventListener('change', showDeleteScope);
$('delete-cancel').addEventListener('click', closeDelete);
deleteOverlay.addEventListener('mousedown', e => {
  if (e.target === deleteOverlay) closeDelete();
});

$('delete-confirm').addEventListener('click', () => {
  const scope = deleteScope();
  if (!deleteTarget?.canDelete || !scope || !deleteOverlay.classList.contains('open')) return;
  if (!write('deleteEvent', { id: deleteTarget.id, revision: deleteTarget.revision, wholeSeries: scope === 'series' })) return;
  $('delete-confirm').disabled = $('delete-cancel').disabled = $('delete-scope').disabled = true;
  $('delete-error').style.display = 'none';
  $('delete-confirm').textContent = 'Удаляю…';
  applyDeletingMarks();
});

/**
 * Пометить блок как удаляемый. Список держим отдельно от разметки: сетка
 * перерисовывается на каждом обновлении данных, и без него пометка слетала бы,
 * пока сервер ещё думает.
 */
function applyDeletingMarks() {
  layer.querySelectorAll('.ev').forEach(el => {
    const on = writing('deleteEvent', el.dataset.id);
    const relocating = writing('moveEvent', el.dataset.id);
    el.classList.toggle('deleting', on);
    el.classList.toggle('relocating', relocating);
    el.querySelector('.ev-status')?.remove();
    if (on || relocating) el.insertAdjacentHTML('beforeend',
      `<span class="ev-status">${on ? ICON_TRASH : ICON_HOURGLASS}</span>`);
  });
}

// ── Доступы к календарям ───────────────────────────────────────────────
// Пароли из приложения не приходят: в полях стоит подсказка «без изменений»,
// и пустое поле означает «оставить прежний».
const accountsOverlay = $('accounts-overlay');
let openUpdates = false;
let accountsEdited = false;
let savedIdentity = null;
accountsOverlay.querySelector('[data-section="accounts"].settings-content').addEventListener('input', updateAccountEdits);

function updateAccountEdits() {
  const { exchange, icloud } = savedIdentity ?? {};
  const current = collectAccounts();
  accountsEdited = !!(current.exchange.password || current.icloud.appPassword) ||
    ['server', 'userName', 'email'].some(k => current.exchange[k] !== (exchange?.[k] ?? '')) ||
    current.icloud.userName !== (icloud?.userName ?? '');
}

function showUpdate(info) {
  if (!info) return;
  const { running, state, version, checked, percent } = info;
  const downloading = state === 'downloading';
  const available = ['offer', 'ready', 'failed'].includes(state);
  const disabled = state === 'disabled';
  $('update-running').textContent = 'WinCal ' + running;
  $('update-status').textContent = ({
    disabled: 'Автообновление доступно только после установки WinCal.',
    idle: 'Проверка обновлений ещё не выполнялась.',
    checking: 'Проверяем новые версии…',
    current: 'Установлена последняя версия. Проверено ' + checked + '.',
    offline: 'Не удалось проверить обновления. Повторите попытку позже.',
    offer: 'Доступна версия ' + version + '.',
    downloading: 'Скачиваем версию ' + version + ' · ' + percent + '%',
    ready: 'Версия ' + version + ' скачана и проверена.',
    installing: 'Устанавливаем версию ' + version + '. Календарь откроется снова.',
    failed: 'Не удалось обновить WinCal. Проверьте подключение и свободное место.',
  })[state];
  $('update-open').hidden = !(available || downloading);
  $('update-open').title = $('update-status').textContent;
  $('update-progress').hidden = !downloading;
  $('update-progress').value = percent || 0;
  $('update-check').disabled = disabled || downloading || state === 'checking' || state === 'installing';
  $('update-install').hidden = !available;
  $('update-install').textContent = state === 'ready' ? 'Обновить' : 'Скачать и обновить';
  $('update-auto').disabled = $('update-every').disabled = disabled;
}

$('update-open').addEventListener('click', () => { openUpdates = true; send('openAccounts'); });
$('update-check').addEventListener('click', () => send('checkUpdate'));
$('update-install').addEventListener('click', () => {
  if (accountsEdited || editing || moveDrag || activeWrite ||
      document.querySelector('.overlay.open:not(#accounts-overlay)')) {
    $('update-status').textContent = 'Сначала завершите редактирование или закройте несохранённые изменения.';
    return;
  }
  send('installUpdate');
});
$('update-auto').addEventListener('change', () => {
  settings.updateAuto = $('update-auto').checked;
  saveSettings();
});
$('update-every').addEventListener('change', () => {
  settings.updateEvery = $('update-every').value;
  saveSettings();
});

/** Список календарей для выбора по умолчанию — только те, куда можно писать. */
function fillDefaultCalendar() {
  renderPicker($('default-calendar'),
    calendars.filter(c => c.canCreate !== false),
    settings.defaultCalendarId ?? null,
    { allowEmpty: true });
}

$('default-calendar').addEventListener('change', () => {
  // Сохраняем сразу, как и остальные настройки интерфейса
  settings.defaultCalendarId = pickerValue($('default-calendar')) || null;
  saveSettings();
});

$('minimize-to').addEventListener('change', () => {
  settings.minimizeTo = $('minimize-to').value;
  saveSettings();
});

function showCalendarOrder() {
  const list = $('calendar-order');
  $('calendar-order-mode').value = settings.orderByCalendar ? 'calendar' : 'time';
  $('calendar-order-note').textContent = !settings.orderByCalendar
    ? 'Слева будет встреча, которая началась раньше.'
    : !calendars.length ? 'Пока нет загруженных календарей.'
    : 'Чем выше календарь, тем левее его встречи в сетке. Внизу второго монитора встреча из первого календаря в группе показана крупнее.';
  list.hidden = !settings.orderByCalendar || !calendars.length;
  if (list.hidden) return;

  const focused = list.contains(document.activeElement) ? document.activeElement : null;
  const focusedId = focused?.closest('li')?.dataset.id;
  const byId = new Map(calendars.map(c => [c.id, c]));
  const items = calendarOrderIds().map(id => byId.get(id)).filter(Boolean);
  list.innerHTML = items.map((c, i) => `
    <li data-id="${esc(c.id)}">
      ${cube(c.color)}<span>${esc(c.name)}</span>
      <small>${esc(c.group)}${settings.hidden.includes(c.id) ? ' · скрыт' : ''}</small>
      <div>
        <button type="button" data-step="-1" title="Выше" aria-label="Поднять «${esc(c.name)}» (${esc(c.group)})" ${i === 0 ? 'disabled' : ''}>↑</button>
        <button type="button" data-step="1" title="Ниже" aria-label="Опустить «${esc(c.name)}» (${esc(c.group)})" ${i === items.length - 1 ? 'disabled' : ''}>↓</button>
      </div>
    </li>`).join('');
  if (focusedId) {
    const row = Array.from(list.children).find(li => li.dataset.id === focusedId);
    const button = row?.querySelector(`[data-step="${focused.dataset.step}"]:enabled`) || row?.querySelector('button:enabled');
    (button || $('calendar-order-mode')).focus();
  }
}

$('calendar-order-mode').addEventListener('change', ({ target }) => {
  settings.orderByCalendar = target.value === 'calendar';
  if (settings.orderByCalendar) settings.calendarOrder = calendarOrderIds();
  showCalendarOrder();
  saveSettings();
  positionEvents();
});

$('calendar-order').addEventListener('click', ({ target }) => {
  const button = target.closest('button');
  if (!button || button.disabled) return;
  const row = button.closest('li');
  const neighbor = button.dataset.step === '-1' ? row.previousElementSibling : row.nextElementSibling;
  const ids = calendarOrderIds();
  const i = ids.indexOf(row.dataset.id), j = ids.indexOf(neighbor.dataset.id);
  [ids[i], ids[j]] = [ids[j], ids[i]];
  settings.calendarOrder = ids;
  showCalendarOrder();
  saveSettings();
  positionEvents();
  if (monitor.active) planner.render();
});

function showMonitorSettings() {
  monitor.showHoursSettings();
  const list = $('monitor-calendars');
  $('monitor-calendar-mode').value = settings.filterMonitorCalendars ? 'selected' : 'visible';
  list.hidden = !settings.filterMonitorCalendars;
  if (!list.hidden) renderCalendarChecks(list, id => settings.monitorCalendarIds.includes(id));
}

// Календари могут загрузиться или обновиться, пока настройки открыты.
function renderCalendarChecks(list, checked) {
  const focused = list.contains(document.activeElement) && document.activeElement.value;
  const top = list.scrollTop;
  list.innerHTML = calendars.map(c => `
    <label>
      <input type="checkbox" value="${esc(c.id)}" ${checked(c.id) ? 'checked' : ''}>
      ${cube(c.color)}<span>${esc(c.name)}</span>
      <small>${esc(c.group)}${settings.hidden.includes(c.id) ? ' · скрыт' : ''}</small>
    </label>`).join('') || '<div class="dialog-note">Пока нет загруженных календарей.</div>';
  if (focused) Array.from(list.querySelectorAll('input')).find(input => input.value === focused)?.focus({ preventScroll: true });
  list.scrollTop = top;
}

$('monitor-calendar-mode').addEventListener('change', ({ target }) => {
  settings.filterMonitorCalendars = target.value === 'selected';
  showMonitorSettings();
  saveSettings();
  planner.render();
});

$('monitor-calendars').addEventListener('change', ({ target }) => {
  // Не теряем выбор из временно недоступного источника.
  const ids = new Set(settings.monitorCalendarIds);
  if (target.checked) ids.add(target.value);
  else ids.delete(target.value);
  settings.monitorCalendarIds = [...ids];
  saveSettings();
  planner.render();
});

const notificationFields = [
  ['notification-mode', 'notificationMode', 'wincal'],
  ['notification-monitor', 'notificationMonitor', 'active'],
  ['notification-corner', 'notificationCorner', 'bottom-left'],
  ['notification-seconds', 'notificationSeconds', 30],
  ['notification-sound', 'notificationSound', true],
];

let notificationScreens = [];

function showNotificationScreens() {
  const field = $('notification-monitor');
  // Первые два пункта следуют за окном или мышью. Фиксированный экран
  // сохраняем по идентификатору, даже если его временно отключили.
  field.options.length = 2;
  for (const screen of notificationScreens) field.add(new Option(screen.name, screen.id));
  const id = settings.notificationMonitor;
  const missing = id?.startsWith('screen:') && !notificationScreens.some(s => s.id === id);
  if (missing) field.add(new Option('Выбранный экран отключён', id));
  field.value = id;
  if (field.selectedIndex < 0) field.value = 'active';
  $('notification-monitor-note').hidden = !missing;
  $('notification-preview').disabled = !!missing;
}

function showNotificationSettings() {
  for (const [id, key, fallback] of notificationFields) {
    const field = $(id);
    if (field.type === 'checkbox') field.checked = settings[key] ?? fallback;
    else {
      field.value = settings[key] ?? fallback;
      if (field.selectedIndex < 0) field.value = fallback;
    }
  }
  const mode = $('notification-mode').value;
  showNotificationScreens();
  $('notification-options').hidden = mode !== 'wincal';
  $('notification-system').hidden = mode !== 'windows';
  $('notification-calendar-settings').hidden = mode === 'off';
  const list = $('notification-calendars');
  if (privacyUi.active || mode === 'off') list.replaceChildren();
  else if (!$('notification-mode').parentElement.hidden) {
    const muted = new Set(settings.mutedCalendarIds);
    renderCalendarChecks(list, id => !muted.has(id));
  }
}

$('notification-calendars').addEventListener('change', ({ target }) => {
  if (privacyUi.active || settings.notificationMode === 'off') return;
  // Временно недоступные календари остаются в списке отключённых.
  const muted = new Set(settings.mutedCalendarIds);
  if (target.checked) muted.delete(target.value);
  else muted.add(target.value);
  settings.mutedCalendarIds = [...muted];
  saveSettings();
  planner.render();
});

for (const [id, key, fallback] of notificationFields) {
  settings[key] ??= fallback;
  $(id).addEventListener('change', ({ target }) => {
    if (privacyUi.active) return;
    settings[key] = target.type === 'checkbox' ? target.checked :
      typeof fallback === 'number' ? Number(target.value) : target.value;
    saveSettings();
    if (id === 'notification-monitor') showNotificationScreens();
    if (id === 'notification-mode') {
      showNotificationSettings();
      planner.render();
    }
  });
}

$('notification-preview').addEventListener('click', () => {
  if (!$('notification-options').hidden && !$('notification-preview').disabled) send('previewNotification');
});

/** Показать раздел настроек. Кнопки проверки и сохранения относятся только к доступам. */
function showSettingsSection(name) {
  accountsOverlay.querySelectorAll('.settings-nav button')
    .forEach(b => b.classList.toggle('on', b.dataset.section === name));
  accountsOverlay.querySelectorAll('.settings-content')
    .forEach(c => { c.hidden = c.dataset.section !== name; });
  if (name === 'order') showCalendarOrder();
  if (name === 'monitor') showMonitorSettings();
  if (name === 'notifications') showNotificationSettings();

  const accounts = name === 'accounts';
  $('acc-test').hidden = $('acc-save').hidden = !accounts;
  $('acc-cancel').textContent = accounts ? 'Отмена' : 'Закрыть';
}

accountsOverlay.querySelectorAll('.settings-nav button').forEach(b =>
  b.addEventListener('click', () => showSettingsSection(b.dataset.section)));

function openAccounts(accounts) {
  if (privacyUi.active || accountsOverlay.classList.contains('open')) return;
  showSettingsSection(openUpdates ? 'updates' : 'accounts');
  accountsEdited = openUpdates = false;
  $('update-auto').checked = settings.updateAuto;
  $('update-every').value = settings.updateEvery;
  $('minimize-to').value = settings.minimizeTo === 'taskbar' ? 'taskbar' : 'tray';
  fillDefaultCalendar();
  $('acc-ews-server').value = accounts?.exchange?.server ?? '';
  $('acc-ews-email').value = accounts?.exchange?.email ?? '';
  $('acc-ews-user').value = accounts?.exchange?.userName ?? '';
  $('acc-icloud-user').value = accounts?.icloud?.userName ?? '';
  $('acc-ews-pass').value = '';
  $('acc-icloud-pass').value = '';

  savedIdentity = accounts;
  updatePasswordHints();

  $('acc-error').style.display = 'none';
  $('acc-ok').style.display = 'none';
  accountsOverlay.classList.add('open');
}

function closeAccounts() {
  $('notification-monitor').options.length = 2;
  accountsOverlay.classList.remove('open');
  accountsOverlay.querySelectorAll('input[type="password"]').forEach(input => { input.value = ''; });
  savedIdentity = null;
  accountsEdited = false;
  accountsBusy(false);
}

function updatePasswordHints() {
  const same = (id, value) => $(id).value.trim().toLowerCase() === value?.trim().toLowerCase();
  const { exchange, icloud } = savedIdentity ?? {};
  const exchangeSaved = exchange?.hasPassword && same('acc-ews-server', exchange.server) && same('acc-ews-user', exchange.userName);
  const appleSaved = icloud?.hasPassword && same('acc-icloud-user', icloud.userName);
  $('acc-ews-pass').placeholder = exchangeSaved ? 'без изменений' : 'введи пароль';
  $('acc-icloud-pass').placeholder = appleSaved ? 'без изменений' : 'введи пароль приложения';
  $('acc-ews-pass').required = !exchangeSaved && !!($('acc-ews-server').value.trim() || $('acc-ews-user').value.trim());
  $('acc-icloud-pass').required = !appleSaved && !!$('acc-icloud-user').value.trim();
}

// Даже пароль, введённый прямо сейчас, нельзя переносить на другой сервер.
for (const id of ['acc-ews-server', 'acc-ews-user', 'acc-icloud-user'])
  $(id).addEventListener('input', () => {
    $(id === 'acc-icloud-user' ? 'acc-icloud-pass' : 'acc-ews-pass').value = '';
    updatePasswordHints();
  });

const collectAccounts = () => ({
  exchange: {
    server: $('acc-ews-server').value.trim(),
    email: $('acc-ews-email').value.trim(),
    userName: $('acc-ews-user').value.trim(),
    password: $('acc-ews-pass').value,          // пустое — не менять
  },
  icloud: {
    userName: $('acc-icloud-user').value.trim(),
    appPassword: $('acc-icloud-pass').value,
  },
});

function accountsBusy(on, label) {
  for (const id of ['acc-test', 'acc-save', 'acc-cancel']) $(id).disabled = on;
  accountsOverlay.querySelectorAll('[data-section="accounts"] input').forEach(input => { input.disabled = on; });
  $('default-calendar').inert = on;
  $('acc-test').textContent = on && label === 'test' ? 'Проверяю…' : 'Проверить';
  $('acc-save').textContent = on && label === 'save' ? 'Сохраняю…' : 'Сохранить';
}

function submitAccounts(test) {
  if (privacyUi.active || !accountsOverlay.classList.contains('open')) return;
  updatePasswordHints();
  $('acc-error').style.display = 'none';
  $('acc-ok').style.display = 'none';
  const missing = accountsOverlay.querySelector('input[type="password"]:invalid');
  if (missing || activeWrite || editing || moveDrag || document.querySelector('.overlay.open:not(#accounts-overlay)')) {
    $('acc-error').textContent = missing ? missing.id === 'acc-ews-pass'
      ? 'Введи пароль для выбранного сервера и логина Exchange.' : 'Введи пароль приложения для выбранного Apple ID.'
      : 'Сначала заверши изменение события.';
    $('acc-error').style.display = '';
    missing?.focus();
    return;
  }
  accountsBusy(true, test ? 'test' : 'save');
  send(test ? 'testAccounts' : 'saveAccounts', collectAccounts());
}
$('acc-cancel').addEventListener('click', closeAccounts);
$('acc-test').addEventListener('click', () => submitAccounts(true));
$('acc-save').addEventListener('click', () => submitAccounts(false));

// ── Мелочи ─────────────────────────────────────────────────────────────
function esc(s) {
  return String(s ?? '').replace(/[&<>"']/g, c =>
    ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
}

/** Фон события: цвет календаря при alpha 0.15 на белом (выведено из референса). */
function tint(hex) {
  const m = /^#?([0-9a-f]{6})/i.exec(hex);
  if (!m) return '#eee';
  const n = parseInt(m[1], 16);
  const mix = c => Math.round(255 - 0.15 * (255 - c));
  return `rgb(${mix(n >> 16 & 255)}, ${mix(n >> 8 & 255)}, ${mix(n & 255)})`;
}

// Границы кнопки разворачивания нужны системе, чтобы показывать раскладки
// окон при наведении на неё. Сообщаем их при старте и при каждом изменении
// размеров окна.
function reportMaxButton() {
  const r = $('win-max').getBoundingClientRect();
  send('maxButtonBounds', { x: r.left, y: r.top, w: r.width, h: r.height });
}
addEventListener('resize', reportMaxButton);

// ── Старт ──────────────────────────────────────────────────────────────
privacyUi.mount();
planner.mount();
monitor.mount();
weekUi.mount({
  shift: shiftDay, today: goToday,
  openDay(date) {
    if (!weekShown()) return;
    clearSelection();
    dayOffset = daysBetween(parseLocal(date), anchorDay);
    setView('day');
    renderDay();
  },
  chooseSlot(slot) {
    if (!weekShown() || privacyUi.active) return;
    clearSelection();
    planner.chooseSlot(slot);
  },
  refresh() { send('refresh'); },
});
searchUi.mount();
renderDay();
reportMaxButton();
send('ready');
