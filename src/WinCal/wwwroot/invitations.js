'use strict';

// Идентификатор серии выдаёт источник. Совпадение тем, дат и отправителей
// не связывает два разных приглашения.
const invitationsUi = (() => {
  const dialog = document.getElementById('notify-overlay');
  const byId = new Map(), groups = new Map(), expanded = new Set();
  const labels = { accepted: 'Принять приглашение?', tentative: 'Подтвердить статус «Возможно»?',
    declined: 'Отклонить приглашение?' };
  let view = null, expiryTimer = null, slotsTimer = null;
  const count = e => e.conflictCount ?? e.conflicts?.length ?? 0;
  const busy = e => !!(count(e) || e.conflictMinutes);
  const hidden = e => settings.hidden.includes(e.calendarId);
  const note = value => `<span class="plan-warning">${esc(value)}</span>`;
  const muted = value => `<span class="plan-muted">${esc(value)}</span>`;
  const title = e => hidden(e) ? 'Приглашение из скрытого календаря' : e.subject;
  const date = d => `${d.getDate()} ${MONTHS[d.getMonth()]}${d.getFullYear() === new Date().getFullYear() ? '' : ' ' + d.getFullYear()}`;
  const key = e => e.recurring && e.seriesId
    ? JSON.stringify([e.calendarId, e.seriesId]) : JSON.stringify([e.id]);

  function interval(e) {
    const start = new Date(e.startLocal), end = new Date(e.endLocal);
    const day = `${WD_SHORT[(start.getDay() + 6) % 7]}, ${date(start)}`;
    if (e.allDay) return day + ' · весь день';
    const finish = sameDay(start, end) ? hhmm(end) : date(end) + ' ' + hhmm(end);
    return `${day} · ${hhmm(start)}–${finish}`;
  }

  function snapshot(items) {
    byId.clear();
    groups.clear();
    if (privacyUi.active) return;
    const rows = items.map(e => ({ ...e, start: new Date(e.startLocal), end: new Date(e.endLocal) }));
    for (const e of rows.sort((a, b) => a.start - b.start)) {
      byId.set(e.id, e);
      const id = key(e);
      if (!groups.has(id)) groups.set(id, []);
      groups.get(id).push(e);
    }
    for (const id of expanded) if (id !== 'past' && !byId.has(id)) expanded.delete(id);
  }

  function sources(e) {
    return [e.workConflicts && 'Рабочие · ' + e.workConflicts, e.personalConflicts && 'Личные · ' + e.personalConflicts]
      .filter(Boolean).join(' · ');
  }

  function overlap(e) {
    if (!busy(e)) return '';
    const kind = e.fullConflict ? 'Всё время занято' : 'Часть времени занята';
    return [e.conflictMinutes && kind + ' · ' + e.conflictMinutes + ' мин', sources(e)].filter(Boolean).join('\n');
  }

  function conflict(e) {
    const lines = [overlap(e)];
    const conflicts = e.conflicts ?? [];
    if (conflicts.length) {
      const first = conflicts.find(c => !hidden(c) && c.subject);
      const more = count(e) > 1 ? ' и ещё ' + (count(e) - 1) : '';
      lines.push(first ? `В это время уже есть «${first.subject}»${more}` : 'Пересечение в скрытом календаре');
    }
    if (e.incomplete) lines.push('Не все календари проверены');
    return lines.some(Boolean) ? note(lines.filter(Boolean).join('\n')) : '';
  }

  function card(e, group = false) {
    return `<button class="card invitation" data-plan="invite" data-id="${esc(e.id)}">
      ${muted((e.end <= new Date() ? 'Прошла · ' : '') + interval(e))}
      ${group ? '' : `<strong>${esc(title(e))}</strong>`}
      ${e.organizer && !hidden(e) && !group ? muted(e.organizer) : ''}
      ${conflict(e)}${e.canRespond === false ? muted('Только просмотр') : ''}
      <span class="plan-accent">Показать в календаре ›</span>
    </button>`;
  }

  const expand = id => `data-expand="${esc(id)}" ${expanded.has(id) ? 'open' : ''}`;
  document.addEventListener('toggle', e => {
    const id = e.target.dataset?.expand;
    if (!id || !e.target.isConnected || privacyUi.active) return;
    if (e.target.open) expanded.add(id); else expanded.delete(id);
  }, true);

  function groupCard({ rows, first }) {
    if (rows.length === 1) return card(first);
    const total = rows.reduce((acc, e) => ({
      workConflicts: acc.workConflicts + (e.workConflicts || 0),
      personalConflicts: acc.personalConflicts + (e.personalConflicts || 0),
    }), { workConflicts: 0, personalConflicts: 0 });
    const attention = [rows.some(e => e.incomplete) && 'Не все календари проверены',
      rows.some(busy) && 'Дат с пересечением · ' + rows.filter(busy).length, sources(total)].filter(Boolean);
    return `<details class="card invite-group" ${expand(rows[0].id)}>
      <summary>${muted('Без ответа · ' + rows.length + ' · ' + interval(first))}
        <strong>${esc(title(first))}</strong>
        ${first.organizer && !hidden(first) ? muted(first.organizer) : ''}
        ${attention.length ? note(attention.join('\n')) : ''}
        <span class="plan-accent">Даты ряда</span>
      </summary>${rows.map(e => card(e, title(first) === title(e))).join('')}</details>`;
  }

  function list(loaded, warning) {
    if (privacyUi.active) return '';
    const now = new Date(), attention = [], free = [], past = [];
    for (const rows of groups.values()) {
      const upcoming = rows.filter(e => e.end > now);
      const section = !upcoming.length ? past :
        warning || rows.some(e => e.incomplete || busy(e)) ? attention : free;
      section.push({ rows, first: upcoming[0] ?? rows.at(-1) });
    }
    const section = (name, items) => items.length
      ? `<h3>${name} · ${items.length}</h3>` + items.sort((a, b) => a.first.start - b.first.start).map(groupCard).join('') : '';
    const expired = past.length ? `<details class="plan-past" ${expand('past')}>
      <summary>Прошедшие · ${past.length}</summary>${past.sort((a, b) => b.first.start - a.first.start).map(groupCard).join('')}</details>` : '';
    const content = groups.size ? section('Требуют внимания', attention) + section('Без пересечений', free) + expired :
      `<div class="card">${loaded ? 'Нет приглашений без ответа' : 'Загружаю приглашения…'}</div>`;
    return `<div class="invitations">${warning ? note(warning) : ''}${content}</div>`;
  }

  // В одной и той же карточке можно посмотреть альтернативы или подтвердить
  // конкретное решение. Информационное чтение никогда не даёт права на запись.
  function cancelRequest() {
    clearTimeout(expiryTimer);
    clearTimeout(slotsTimer);
    if (view?.requestId) {
      send('cancelInvitation', { requestId: view.requestId });
      view.requestId = null;
    }
  }

  function close() {
    cancelRequest();
    view = null;
    dialog.close();
    dialog.replaceChildren();
  }

  function reset() {
    close();
    byId.clear();
    groups.clear();
    expanded.clear();
  }

  function signature(item, wholeSeries) {
    const invitation = byId.get(item.id);
    const rows = wholeSeries && invitation ? groups.get(key(invitation)) : [invitation];
    return JSON.stringify([item.id, item.revision, item.recurring, item.startLocal, item.endLocal,
      item.subject, item.organizerEmail, item.calendarId, item.response, rows]);
  }

  function current() {
    const item = events.find(e => e.id === view.id);
    return item?.canRespond && !item.masked && !privacyUi.active && !awaitingRead(item) &&
      view.signature === signature(item, view.wholeSeries);
  }

  function show(heading, body, buttons = '', cancel = 'Отмена') {
    dialog.innerHTML = `<h2 id="notify-title">${esc(heading)}</h2>
      <div class="invitation-body">${body}</div>
      <footer><button autofocus id="notify-cancel">${cancel}</button>${buttons}</footer>`;
    if (!dialog.open) dialog.showModal();
    $('notify-cancel').focus({ preventScroll: true });
  }

  function unavailable(message) {
    cancelRequest();
    view = null;
    show('Проверь приглашение', note(message), '', 'Закрыть');
  }

  function reconcile() {
    // У обновления уже нет токена. Новое покрытие и пересечения можно
    // принять для следующего просмотра, но не новую версию самой встречи.
    if (view?.refreshing) {
      const item = events.find(e => e.id === view.id);
      if (item?.revision === view.revision) view.signature = signature(item, view.wholeSeries);
    }
    if (view && !current()) unavailable('Встреча или пересечения изменились. Открой приглашение заново.');
    else if (view?.options?.some(e => !available(e))) alternatives();
  }

  function request() {
    const { id, revision, response, wholeSeries } = view;
    view.requestId = crypto.randomUUID();
    show('Приглашение', '<p role="status">Проверяю даты и пересечения…</p>');
    send('requestInvitation', { requestId: view.requestId, id, revision, response, wholeSeries });
  }

  function open(item, response, wholeSeries = false) {
    if (dialog.open || privacyUi.active || !item?.canRespond || item.masked || !item.revision ||
        editing || busyWriting() || awaitingRead(item) || (wholeSeries && !item.recurring)) return;
    view = { id: item.id, revision: item.revision, response, wholeSeries, signature: signature(item, wholeSeries) };
    if (current()) request(); else reconcile();
  }

  function details(p) {
    const summary = view.wholeSeries
      ? `Ответ на весь ряд, включая даты вне загруженного периода. Загружено дат · ${p.count}`
      : (p.recurring ? 'Только эта дата · ' : '') + interval(p);
    const rows = p.dates.map(e => `<li><span>${esc(interval({ ...e, allDay: p.allDay }))}</span>
      ${muted(overlap(e) || ((e.incomplete ?? p.incomplete) ? 'Данные неполные' : 'Нет пересечений'))}</li>`);
    const info = view.wholeSeries
      ? `<details class="invitation-dates"><summary>Дат с пересечением · ${p.conflictedDates} из ${p.count}</summary>
          <ul>${rows.join('')}</ul></details>${muted(sources(p))}`
      : (overlap(p) ? note(overlap(p)) : p.incomplete ? '' : muted('Нет пересечений'));
    const organizer = [p.organizer, p.organizerEmail].filter(Boolean).join(' · ');
    return `<h3>${esc(p.subject)}</h3><p>${esc(summary)}</p>${info}
      ${p.incomplete ? note('Не все календари проверены. Могут быть другие пересечения.') : ''}
      <p class="invitation-organizer">${muted('Организатор')} ${esc(organizer || 'Не указан')}</p>`;
  }

  function slotsFresh() {
    return view?.data && !view.data.incomplete && view.options.length && Date.now() < view.freshUntil;
  }

  // Между чтением и копированием мог прийти новый снимок дня. Он включает
  // в том числе скрытые календари. Старый вариант больше не предлагаем.
  function available(option) {
    const start = Date.parse(option.startLocal), end = Date.parse(option.endLocal);
    return start >= Date.now() && end > start && !events.some(e =>
      e.id !== view.id && e.busy !== false && e.response !== 'declined' && e.start < end && e.end > start);
  }

  function alternatives() {
    const block = $('invitation-options');
    if (!block || !view?.data) return;
    const p = view.data;
    clearTimeout(slotsTimer);
    view.options = view.options.filter(available);
    if (!slotsFresh()) {
      const refresh = p.incomplete || p.alternatives.length || view.freshUntil <= Date.now() ||
        (!p.allDay && Date.parse(p.endLocal) > Date.now() &&
         Date.parse(p.endLocal) - Date.parse(p.startLocal) <= 9 * 3600000 && !p.freshUntilUtc);
      block.innerHTML = `<p>${esc(p.alternativeReason || 'Данные могли устареть.')}</p>
        ${refresh ? '<button id="invitation-refresh">Обновить календари</button>' : ''}`;
      return;
    }
    block.innerHTML = `<h3>Свободные варианты</h3>
      ${muted('В день встречи с 09:00 до 18:00 · шаг 15 мин')}
      <ul>${view.options.map(slot => `<li>${esc(interval(slot))}</li>`).join('')}</ul>
      <button id="invitation-copy">Скопировать предложение</button>
      <p id="invitation-copied" role="status"></p>`;
    const until = Math.min(view.freshUntil, ...view.options.map(e => Date.parse(e.startLocal) + 1));
    slotsTimer = setTimeout(alternatives, until - Date.now());
  }

  async function copy() {
    if (!view?.data || !current()) { reconcile(); return; }
    if (!slotsFresh() || !view.options.every(available)) { alternatives(); return; }
    const id = view.requestId;
    const times = view.options.map(e => `• ${interval(e)} (${e.zone})`);
    const text = 'Предлагаю другое время встречи.\n' + times.join('\n');
    let result = 'Предложение скопировано';
    try { await navigator.clipboard.writeText(text); }
    catch { result = 'Не удалось скопировать предложение'; }
    if (view?.requestId === id && $('invitation-copied')) $('invitation-copied').textContent = result;
  }

  function receive(p) {
    if (!view?.requestId || view.data || p?.requestId !== view.requestId || privacyUi.active) return;
    if (!current()) { reconcile(); return; }
    if (p.ok !== true) { unavailable(p.message || 'Не удалось проверить приглашение.'); return; }
    const answer = view.response;
    if (p.id !== view.id || p.revision !== view.revision || p.wholeSeries !== view.wholeSeries ||
        (view.wholeSeries && p.recurring !== true) || !Number.isFinite(Date.parse(p.startLocal)) ||
        !Number.isFinite(Date.parse(p.endLocal)) || !p.count || p.count !== p.dates?.length ||
        (p.response ?? undefined) !== answer || !Array.isArray(p.dates) || !Array.isArray(p.alternatives) ||
        typeof p.incomplete !== 'boolean' || (answer && (!p.previewToken || !(Date.parse(p.expiresUtc) > Date.now())))) {
      unavailable('Не удалось подтвердить актуальность приглашения. Открой его заново.');
      return;
    }
    view.data = p;
    view.options = p.alternatives.filter(e => e.zone && Date.parse(e.startLocal) >= Date.now() &&
      Date.parse(e.endLocal) > Date.parse(e.startLocal)).slice(0, 3);
    view.freshUntil = Date.parse(p.freshUntilUtc);
    view.canNotify = p.canNotify === true && !!p.organizerEmail;
    const slots = !p.allDay && !view.wholeSeries ? '<div id="invitation-options"></div>' : '';
    const effect = answer ? `<p>${answer === 'declined' ? 'Отказ может убрать встречу из календаря.' :
      answer === 'accepted' ? 'Встреча будет принята.' : 'В календаре появится статус «Возможно».'}
      ${view.canNotify ? 'Письмо получит организатор, только если выберешь ответ с письмом.' :
        'Адрес получателя не подтверждён. Доступен ответ без письма.'}</p>` : '';
    const buttons = answer ? `<button id="notify-no">Без письма</button>
      <button id="notify-yes" ${view.canNotify ? '' : 'disabled'}>С письмом</button>` : '';
    show(answer ? labels[answer] : 'Приглашение', details(p) + effect + slots,
      buttons, answer ? 'Отмена' : 'Закрыть');
    alternatives();
    if (answer) expiryTimer = setTimeout(() => unavailable('Срок подтверждения истёк. Проверь встречу заново.'),
      Date.parse(p.expiresUtc) - Date.now());
  }

  function submit(notify) {
    if (!view?.response || !view.data || (notify && !view.canNotify) || activeWrite) return;
    if (!current()) { reconcile(); return; }
    if (Date.parse(view.data.expiresUtc) <= Date.now()) { unavailable('Проверь встречу заново.'); return; }
    const { id, revision, response, wholeSeries, data } = view;
    if (!write('respond', { id, revision, response, wholeSeries, notify, previewToken: data.previewToken })) return;
    view.requestId = null;
    close();
    if (selectedId === id) $('my-status')?.classList.add('status-sending');
  }

  function refreshDone(ok) {
    if (!view?.refreshing) return;
    if (!ok) { unavailable('Обновились не все календари. Проверь синхронизацию.'); return; }
    view.refreshing = false;
    if (current()) request(); else reconcile();
  }

  dialog.addEventListener('click', e => {
    if (e.target === dialog) {
      const rect = dialog.getBoundingClientRect();
      if (e.clientX < rect.left || e.clientX > rect.right || e.clientY < rect.top || e.clientY > rect.bottom) close();
      return;
    }
    switch (e.target.id) {
      case 'notify-cancel': close(); break;
      case 'notify-yes': submit(true); break;
      case 'notify-no': submit(false); break;
      case 'invitation-copy': copy(); break;
      case 'invitation-refresh':
        if (!view || view.refreshing) return;
        cancelRequest();
        view.data = null;
        view.refreshing = true;
        show('Приглашение', '<p role="status">Обновляю календари…</p>');
        send('refresh');
        break;
    }
  });
  dialog.addEventListener('cancel', e => { e.preventDefault(); close(); });
  dialog.addEventListener('keydown', e => {
    if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); close(); }
  });

  return { snapshot, list, conflict, open, receive, reconcile, reset, refreshDone, find: id => byId.get(id) };
})();
