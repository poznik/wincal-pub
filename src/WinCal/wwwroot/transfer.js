'use strict';

// Один предпросмотр для формы и контекстного меню. Запрос чтения и
// подтверждённая запись имеют разные номера и живут независимо друг от друга.
const transferUi = (() => {
  const dialog = document.createElement('dialog');
  dialog.id = 'transfer-dialog';
  dialog.setAttribute('aria-labelledby', 'transfer-title');
  document.body.append(dialog);
  let view = null, pending = null, timer = null;

  const canMove = e => e.canMove === true && e.canEdit === true && e.canDelete === true;
  const allowed = e => !privacyUi.active && e && !e.masked && !e.allDay && !e.attendees?.length &&
    !!e.revision && !awaitingRead(e) && (e.canCopy === true || canMove(e));
  const local = s => typeof s === 'string' && /^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d$/.test(s) &&
    Number.isFinite(Date.parse(s));
  const text = s => typeof s === 'string' && !!s.trim();
  const message = s => `<p role="alert" class="transfer-notice">${esc(s)}</p>`;

  function current() {
    const { command, from, to, source } = view;
    const e = events.find(x => x.id === command.id);
    const old = calendars.find(c => c.id === from.id);
    const target = calendars.find(c => c.id === to.id);
    return allowed(e) && e.calendarId === from.id && e.revision === command.revision &&
      !!e.recurring === command.wholeSeries && e.canCopy === source.canCopy && canMove(e) === canMove(source) &&
      old?.name === from.name && old?.group === from.group && target?.canCreate === true &&
      target.name === to.name && target.group === to.group &&
      (!view.form || (editing?.id === command.id && pickerValue($('edit-calendar')) === to.id));
  }

  function forgetRequest() {
    clearTimeout(timer);
    if (!view?.requestId) return;
    send('cancelTransfer', { requestId: view.requestId });
    view.requestId = null;
  }

  function close() {
    forgetRequest();
    view = null;
    dialog.close();
    dialog.replaceChildren();
  }

  function reset() {
    pending = null;
    close();
  }

  function heading(from, to) {
    const calendar = c => `<span title="${esc(c.name)}">${cube(c.color)} <small>${esc(c.group)}</small> ${esc(c.name)}</span>`;
    return `<div class="transfer-route">${calendar(from)}<b aria-label="в">→</b>${calendar(to)}</div>`;
  }

  function show(title, body, buttons = '', cancel = 'Отмена', consent = '') {
    dialog.innerHTML = `<header><h2 id="transfer-title">${esc(title)}</h2>${heading(view.from, view.to)}</header>
      <div class="transfer-body">${body}</div>
      ${consent && `<div class="transfer-consent">${consent}</div>`}
      <footer><button autofocus id="transfer-cancel">${cancel}</button>${buttons}</footer>`;
    if (!dialog.open) dialog.showModal();
    $('transfer-cancel').focus({ preventScroll: true });
  }

  function reject(reason) {
    forgetRequest();
    const { from, to, form } = view;
    view = { from, to, form };
    show('Предпросмотр недоступен', message(reason), '', form ? 'К правке' : 'Закрыть');
  }

  function reconcile() {
    if (view?.requestId && !current())
      reject('Встреча или права календарей изменились. Открой актуальную запись заново.');
  }

  function open(e, fields, form = false) {
    if (view || pending || activeWrite || !allowed(e)) return;
    const from = calendars.find(c => c.id === e.calendarId);
    const to = calendars.find(c => c.id === fields.calendarId);
    if (!from || !to?.canCreate || from.id === to.id) {
      (form ? editError : toast)('Выбери доступный календарь для записи.');
      return;
    }
    const command = { ...fields, wholeSeries: !!e.recurring };
    view = { source: e, from, to, command, form, requestId: crypto.randomUUID() };
    if (!current()) { reconcile(); return; }
    show('В другой календарь', '<p role="status">Читаю исходную встречу и проверяю условия…</p>');
    send('previewTransfer', { ...command, requestId: view.requestId });
  }

  function dateTime(stamp) {
    const d = new Date(stamp);
    return `${d.getDate()} ${MONTHS[d.getMonth()]} ${d.getFullYear()}, ${hhmm(d)}`;
  }

  function dates(label, values) {
    if (!values.length) return 'Нет';
    const all = values.map(dateTime);
    if (all.length <= 3) return all.join(' · ');
    return `<details><summary>${all[0]} и ещё ${all.length - 1}</summary>
      <ul aria-label="${label}">${all.slice(1).map(d => `<li>${d}</li>`).join('')}</ul></details>`;
  }

  function reminders(items) {
    return items.map(m => m < 0 ? `Через ${reminderSpan(-m)} после начала` : reminderChoice(m))
      .join(' · ') || 'Нет';
  }

  function summary(p) {
    const row = (label, value) => `<dt>${label}</dt><dd>${value}</dd>`;
    const end = new Date(p.endLocal);
    const time = dateTime(p.startLocal) + ' — ' +
      (sameDay(new Date(p.startLocal), end) ? hhmm(end) : dateTime(p.endLocal));
    const compare = (a, b) => a === b ? a : `${a} → ${b}`;
    const series = p.recurring
      ? row('Повтор', esc(p.recurrenceText || 'Весь ряд')) +
        row('Ближайшие даты', dates('Ближайшие даты', p.dates)) +
        row('Отменено', dates('Отменённые встречи', p.excluded)) +
        row('Изменено', dates('Изменённые встречи', p.changed))
      : row('Повтор', 'Один раз');
    return `<h3>${esc(p.subject || 'Без темы')}</h3><p class="transfer-when">${time}</p>
      <dl>${series}
        ${row('Часовой пояс', compare(esc(p.sourceZone || 'Не указан'), esc(p.targetZone || 'Не указан')))}
        ${row('Напоминания', compare(reminders(p.sourceReminders), reminders(p.targetReminders)))}
        ${row('Данные', `Описание ${p.hasBody ? 'есть' : 'отсутствует'} · Место ${p.hasLocation ? 'указано' : 'не указано'}`)}
        ${row('В календаре', `${p.private ? 'Приватная встреча' : 'Обычная встреча'} · ${p.free ? 'Свободно' : 'Занято'}`)}
      </dl>`;
  }

  function valid(p) {
    const cmd = view.command;
    return ['canCopy', 'canMove', 'requiresDisclosure', 'private', 'free', 'hasBody', 'hasLocation']
      .every(key => typeof p[key] === 'boolean') && p.recurring === cmd.wholeSeries &&
      typeof p.subject === 'string' && local(p.startLocal) && local(p.endLocal) &&
      (!cmd.subject || p.subject === cmd.subject) &&
      (!cmd.startLocal || p.startLocal === cmd.startLocal && p.endLocal === cmd.endLocal) &&
      [p.dates, p.excluded, p.changed].every(a => Array.isArray(a) && a.every(local)) &&
      [p.sourceReminders, p.targetReminders].every(a => Array.isArray(a) && a.every(Number.isInteger)) &&
      Array.isArray(p.warnings) && p.warnings.every(text) &&
      (!(p.canCopy || p.canMove) || text(p.token) && Number.isFinite(Date.parse(p.expiresUtc)));
  }

  const expired = () => reject('Срок подтверждения истёк. Выбери календарь заново.');

  function receive(p) {
    if (!view?.requestId || view.preview || view.requestId !== p?.requestId || privacyUi.active) return;
    if (!current()) { reconcile(); return; }
    if (p.ok !== true) { reject(p.message || 'Не удалось прочитать встречу. Проверь синхронизацию.'); return; }
    if (!valid(p)) { reject('Не удалось проверить данные встречи. Обнови календари.'); return; }
    view.preview = p;
    const copy = p.canCopy && view.source.canCopy === true;
    const move = p.canMove && canMove(view.source);
    if (copy || move) {
      const ttl = Date.parse(p.expiresUtc) - Date.now();
      if (ttl <= 0) { expired(); return; }
      timer = setTimeout(expired, ttl);
    }
    view.disclosure = p.requiresDisclosure || (view.from.group === 'iCloud' && view.to.group === 'Exchange');
    const warnings = [...p.warnings];
    if (!copy) warnings.push(p.copyReason || 'Копирование недоступно.');
    if (!move) warnings.push(p.moveReason || 'Перенос недоступен.');
    const effects = (copy ? 'Копирование оставит исходник на месте. ' : '') +
      (move ? 'Перенос удалит исходник.' : '');
    const check = (id, label) => `<label><input type="checkbox" id="${id}">${label}</label>`;
    const confirm = !copy && !move ? '' :
      (p.recurring ? check('transfer-series', 'Подтверждаю действие для всего ряда') : '') +
      (view.disclosure ? check('transfer-disclosure', 'Разрешаю передачу личных данных в рабочий календарь') : '');
    const buttons = `<button disabled id="transfer-copy">Скопировать</button>
      <button disabled id="transfer-move">Перенести</button>`;
    show('В другой календарь', [...new Set(warnings)].map(message).join('') + summary(p) +
      `<p class="transfer-effects">${effects}</p>`, buttons, 'Отмена', confirm);
    enable();
  }

  function enable() {
    if (!view?.preview) return;
    const waiting = !!dialog.querySelector('input:not(:checked)');
    $('transfer-copy').disabled = waiting || !view.preview.canCopy || view.source.canCopy !== true;
    $('transfer-move').disabled = waiting || !view.preview.canMove || !canMove(view.source);
  }

  function confirm(copy) {
    if (!view?.preview || privacyUi.active || activeWrite || !current()) { reconcile(); return; }
    const { command, preview, source, from, to, form, disclosure } = view;
    if (!(copy ? preview.canCopy && source.canCopy : preview.canMove && canMove(source))) return;
    if ((command.wholeSeries && !$('transfer-series')?.checked) ||
        (disclosure && !$('transfer-disclosure')?.checked)) return;
    if (Date.parse(preview.expiresUtc) <= Date.now()) { expired(); return; }
    const type = copy ? 'copyEvent' : form ? 'updateEvent' : 'moveEvent';
    if (!write(type, { ...command, previewToken: preview.token, disclosureConfirmed: disclosure })) return;
    pending = { operationId: activeWrite.operationId, copy, form, from, to,
      sourceId: source.id, sourceTime: source.startLocal, targetTime: preview.targetStartLocal ?? preview.startLocal };
    // Подтверждение уже отправлено. Отмена запроса теперь не нужна.
    view.requestId = null;
    close();
    if (form) lockEditForm();
    else if (!copy) applyDeletingMarks();
  }

  // Перейти можно только по найденному ключу. Тема, UID ряда или совпавшее
  // время не доказывают, что на сервере найдена именно эта копия.
  function outcome(info, result) {
    const source = result.sourceId;
    const target = result.targetId ?? result.id;
    view = { from: info.from, to: info.to, links: {} };
    const place = (kind, id, label, name, stamp) => {
      const found = events.find(e => e.id === id);
      const startLocal = found?.startLocal ?? stamp;
      const link = text(id) && local(startLocal) && !awaitingRead(found);
      if (link) view.links[kind] = { id, startLocal };
      return `<div class="transfer-place"><div><strong>${esc(name)}</strong><p>${local(startLocal) ? dateTime(startLocal) : ''}</p></div>
        ${link ? `<button data-open="${kind}">${label}</button>` : '<small>Проверь календарь</small>'}</div>`;
    };
    const header = result.partial ? 'Проверь оба календаря' : info.copy ? 'Копия создана' : 'Встреча перенесена';
    const warning = result.partial
      ? message(result.message || 'Сервер не подтвердил результат.') + '<p>Не повторяй действие до проверки.</p>'
      : result.awaitingSync ? message(READ_PENDING) : '';
    const original = result.partial || info.copy
      ? place('source', source, 'Открыть исходник', info.from.name, result.sourceStartLocal ?? info.sourceTime) : '';
    const copy = place('target', target, info.copy ? 'Открыть копию' : 'Открыть встречу',
      info.to.name, result.targetStartLocal ?? info.targetTime);
    show(header, warning + original + copy, '', 'Закрыть');
  }

  function finish(result) {
    if (!pending || result.operationId !== pending.operationId) return false;
    const info = pending;
    pending = null;
    applyDeletingMarks();
    const id = info.copy ? result.sourceId ?? info.sourceId : result.targetId ?? result.id;
    if (info.form) finishEdit({ ...result, id });
    else if (result.ok && !info.copy && selectedId === info.sourceId) reselect(id);
    if (result.partial || result.ok && (info.copy || !id || selectedId !== id)) outcome(info, result);
    else if (!result.ok && !info.form) toast(result.message || 'Не удалось записать встречу.');
    return true;
  }

  dialog.addEventListener('change', enable);
  dialog.addEventListener('click', e => {
    const button = e.target.closest('button');
    if (!button) return;
    if (button.id === 'transfer-cancel') close();
    else if (button.id === 'transfer-copy' || button.id === 'transfer-move')
      confirm(button.id === 'transfer-copy');
    else if (view?.links?.[button.dataset.open]) {
      const item = view.links[button.dataset.open];
      close();
      if (editing) closeEdit();
      planner.focus(item);
    }
  });
  dialog.addEventListener('cancel', e => { e.preventDefault(); close(); });
  // Escape относится только к верхнему окну, а не к редактору под ним.
  dialog.addEventListener('keydown', e => {
    if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); close(); }
  });

  return { allowed, open, receive, reset, reconcile, finish, get opened() { return dialog.open; } };
})();
