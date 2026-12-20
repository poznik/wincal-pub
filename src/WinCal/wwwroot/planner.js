'use strict';

// Правая панель: обзор, выбранное событие, приглашения или состояние календарей.
// Подробная карточка и форма правки используют прежние обработчики в app.js.
const planner = (() => {
  const END = 18 * 60;
  const lengths = [30, 60, 90];
  let length = 30;
  let inbox = [];
  let section = null;
  let fromInbox = false;
  let jump = null;
  let revealId = null;
  let loaded = false;
  let snapshotDay = null;
  let localStarts = new Set();
  let refreshing = false;
  let searchDraft = false;
  const pending = new Set();
  const previous = new WeakMap();
  const dateText = d => `${d.getDate()} ${MONTHS[d.getMonth()]}`;
  const when = e => e.allDay ? 'Весь день' : sameDay(e.start, e.end) ? `${hhmm(e.start)} — ${hhmm(e.end)}` :
    `${hhmm(e.start)} — ${dateText(e.end)}, ${hhmm(e.end)}`;
  const small = text => `<span class="plan-muted">${esc(text)}</span>`;
  const back = (label, action = 'back') =>
    `<button class="plan-back" data-plan="${action}">‹ ${label}</button>`;
  const notice = text => `<div class="plan-warning">${esc(text)}</div>`;
  const chip = e => {
    const c = calendars.find(x => x.id === e.calendarId);
    return `<span class="plan-chip"><i style="background:${esc(c?.color ?? '#888')}"></i>${esc(c?.name)}</span>`;
  };

  function fill(el, html) {
    if (!el || previous.get(el) === html) return;
    previous.set(el, html);
    el.innerHTML = html;
  }

  function receive(s) {
    loaded = true;
    monitor.receive(s);
    snapshotDay = s.shownDate;
    localStarts = new Set(s.localStarts ?? []);
    inbox = (s.inbox ?? []).map(e => ({ ...e, start: new Date(e.startLocal), end: new Date(e.endLocal) }))
      .sort((a, b) => a.start - b.start);
  }

  // Нельзя объявлять день свободным, пока отсутствует хотя бы один источник.
  function unavailable() {
    const day = shownDate();
    if (!loaded || (snapshotDay && snapshotDay !== isoLocal(day))) return 'Загружаю день…';
    if (loadedFrom && loadedTo && (day < loadedFrom || day > loadedTo)) return 'Этот день ещё не загружен';
    return '';
  }

  function syncWarning() {
    const stale = syncSources.filter(s => !s.lastSuccessUtc || s.authFailed ||
      Date.now() - Date.parse(s.lastSuccessUtc) >= STALE_MINUTES * 60000);
    if (!stale.length) return '';
    const names = stale.map(s => s.group).join(', ');
    return stale.some(s => !s.lastSuccessUtc) ? `Нет полных данных — ${names}` : `Данные могли устареть — ${names}`;
  }

  function reloadButton() {
    return syncSources.some(s => s.authFailed) ? small('Проверь вход в настройках') :
      `<button class="plan-text" data-plan="refresh" ${refreshing ? 'disabled' : ''}>${refreshing ? 'Обновляю…' : 'Обновить календари'}</button>`;
  }

  function syncDetails() {
    const warning = syncWarning();
    const rows = syncSources.map(s => {
      const last = s.lastSuccessUtc && new Date(s.lastSuccessUtc);
      const status = s.authFailed ? 'Ошибка входа' : s.failed ? 'Не удалось обновить' : '';
      return `<div class="card free-card"><h3>${esc(s.group)}</h3>
        ${small(last ? `Последнее обновление — ${dateText(last)}, ${hhmm(last)}` : 'Ожидаю первое обновление')}
        ${status ? notice(status) : ''}</div>`;
    }).join('');
    return rows + `<div class="card free-card">${warning ? notice(warning) : ''}${reloadButton()}</div>`;
  }

  function busyIntervals() {
    return visibleEvents(true).filter(e => e.busy !== false && e.response !== 'declined')
      .map(e => ({
        start: e.allDay || e.start < shownDate() ? 0 : minutesOf(e.start),
        end: e.allDay || !sameDay(e.end, shownDate()) ? 1440 :
          minutesOf(e.end) + (e.end.getSeconds() ? 1 : 0),
      })).filter(e => e.end > e.start).sort((a, b) => a.start - b.start);
  }

  // По одному предложению из каждого промежутка, с округлением вверх.
  // Пересекающиеся встречи и вложенные блоки не разбивают занятое время.
  function slots() {
    const now = new Date();
    const roundUp = m => Math.ceil(m / 15) * 15;
    let start = isToday() ? roundUp(minutesOf(now) + (now.getSeconds() ? 1 : 0)) : 600;
    const result = [];
    for (const gap of [...busyIntervals(), { start: END, end: END }]) {
      if (start + length <= Math.min(gap.start, END)) result.push(start);
      if (result.length === 3 || gap.end >= END) break;
      start = Math.max(start, roundUp(gap.end));
    }
    return result;
  }

  function freeTime() {
    if (dayOffset < 0 || unavailable()) return '';
    const warning = syncWarning();
    const buttons = lengths.map(n =>
      `<button data-plan="length" data-min="${n}" aria-pressed="${n === length}">${n} мин</button>`).join('');
    const gaps = warning ? '' : slots().map(t =>
      `<button class="plan-slot" data-plan="slot" data-min="${t}">${asTime(t)} — ${asTime(t + length)}<span aria-hidden="true">+</span></button>`).join('');
    const end = shownDate();
    end.setMinutes(END);
    if (loadedTo && end > loadedTo) return `<div class="card">${small('День загружен не полностью')}</div>`;
    return `<section class="card free-card">
      <h3>Найти время</h3>
      <div class="plan-duration" role="group" aria-label="Длительность">${buttons}</div>
      ${warning ? notice(warning) + reloadButton() : gaps || small('До 18:00 нет свободного окна')}
      <div class="plan-muted">По всем календарям до 18:00</div>
    </section>`;
  }

  function conflict(e) {
    const conflicts = e.conflicts ?? [];
    if (!conflicts.length) return '';
    const shown = conflicts.find(c => !settings.hidden.includes(c.calendarId));
    if (!shown) return notice('Пересечение в скрытом календаре');
    const more = conflicts.length > 1 ? ` и ещё ${conflicts.length - 1}` : '';
    return notice(`В это время уже есть «${shown.subject}»${more}`);
  }

  function invitations() {
    const now = new Date();
    const list = items => items.map(e => `
      <button class="card invitation" data-plan="invite" data-id="${esc(e.id)}">
        ${small(dateText(e.start) + ' · ' + when(e))}
        <strong>${esc(e.subject)}</strong>
        ${e.organizer ? small(e.organizer) : ''}
        ${conflict(e)}
        <span class="plan-accent">Показать в календаре ›</span>
      </button>`).join('');
    const upcoming = inbox.filter(e => e.end > now);
    const past = inbox.filter(e => e.end <= now).reverse();
    const warning = syncWarning();
    return (warning ? notice(warning) : '') +
      (inbox.length ? list(upcoming) + (past.length ?
        `<details class="plan-past"><summary>Прошедшие · ${past.length}</summary>${list(past)}</details>` : '') :
        `<div class="card">${loaded ? 'Нет приглашений без ответа' : 'Загружаю приглашения…'}</div>`);
  }

  function countdown(e, now) {
    if (!isToday() || e.allDay || e.end <= now) return '';
    if (e.start <= now) return 'Идёт сейчас';
    const m = Math.ceil((e.start - now) / 60000);
    return 'Через ' + (m < 60 ? `${m} мин` : `${Math.floor(m / 60)} ч${m % 60 ? ' ' + m % 60 + ' мин' : ''}`);
  }

  const camera = '<svg width="17" height="17" viewBox="0 0 24 24" aria-hidden="true"><rect x="2" y="5" width="13" height="14" rx="3"/><path d="M15 10l6-4v12l-6-4z"/></svg>';
  const bell = '<svg width="16" height="16" viewBox="0 0 24 24" aria-hidden="true"><path d="M6 10a6 6 0 0 1 12 0c0 5 2 5 2 7H4c0-2 2-2 2-7zm4 10q2 2 4 0"/></svg>';

  function hero(e, auto) {
    const now = new Date();
    const invite = inbox.find(i => i.id === e.id);
    const id = esc(e.id);
    const link = e.joinUrl ? `<a class="plan-join" href="${esc(e.joinUrl)}" data-plan="join"
      title="${esc(e.joinUrl)}" data-id="${id}">${camera}Подключиться</a>` : '';
    const already = e.reminders?.includes(0);
    const active = already || localStarts.has(e.id);
    const reminder = !e.allDay && e.start > now && e.response !== 'declined'
      ? `<button class="plan-text" data-plan="remind" data-id="${id}" aria-pressed="${!!active}"
          ${already || pending.has(e.id) ? 'disabled' : ''}
          title="${already ? 'Уже задано в календаре' : 'Только на этом компьютере'}">
          ${bell}${active ? 'Напомню в начале ✓' : 'Напомнить в начале'}</button>` : '';
    const name = auto
      ? `<button class="plan-subject" data-plan="details" data-id="${id}">${esc(e.subject)}<span>›</span></button>`
      : `<div class="insp-title">${esc(e.subject)}</div>`;
    return `<div class="card plan-hero">
      <div class="plan-line">${chip(e)}<span class="plan-accent">${countdown(e, now)}</span></div>
      ${name}
      ${auto ? `<div>${sameDay(e.start, shownDate()) ? '' : dateText(e.start) + ', '}${when(e)}</div>` : ''}
      ${invite ? conflict(invite) + small('Приглашение без ответа') : ''}
      ${link}${reminder}
    </div>`;
  }

  function render() {
    if (monitor.active) monitor.render(loaded, syncWarning());
    else if (section === 'search') section = null;
    const selected = selectedId && events.find(e => e.id === selectedId);
    const auto = !editing && !selectedId && !section;
    const date = dateText(shownDate());
    const heading = editing ? 'Правка события' : section === 'inbox' ? 'Без ответа' : section === 'sync' ? 'Синхронизация' :
      section === 'search' ? date :
      selectedId ? 'Событие' : isToday() ? 'Ближайшее событие' : 'План на день';
    const action = auto || editing ? small(date) :
      fromInbox && selectedId ? back('К приглашениям', 'inbox') : back(monitor.active ? 'Закрыть' : 'К обзору');
    $('monitor-find').setAttribute('aria-pressed', String(section === 'search'));
    $('monitor-find').disabled = !!editing || dayOffset < 0;
    $('panel-head').hidden = monitor.active && auto;
    fill($('panel-head'), `<h2>${heading}</h2>${action}`);
    $('open-inbox').setAttribute('aria-pressed', String(section === 'inbox'));
    $('open-inbox').disabled = !!editing;
    let content = '';
    if (section === 'inbox') content = invitations();
    else if (section === 'sync') content = syncDetails();
    else if (section === 'search') {
      if (dayOffset < 0) content = notice('Этот день уже прошёл');
      else if (unavailable()) content = notice(unavailable());
    } else if (auto && monitor.active) content = monitor.agenda();
    else if (auto) {
      const now = new Date();
      const next = visibleEvents().filter(e => !e.allDay && e.response !== 'declined' &&
        (!isToday() || e.end > now)).sort((a, b) => a.start - b.start)[0];
      const empty = unavailable() || (syncWarning() ? 'Жду обновления календарей' :
        isToday() ? 'На сегодня всё' : 'Нет встреч по времени');
      content = next && !unavailable() ? hero(next, true) : `<div class="card">${small(empty)}</div>`;
    }
    fill($('day-overview'), content);
    if (!editing && selected) fill($('event-hero'), hero(selected, false));
    fill($('free-time'), !editing && (monitor.active ? section === 'search' : !section) ? freeTime() : '');
    if (searchDraft && $('new-overlay').classList.contains('open'))
      validateDraft(readTime('new-start'), readTime('new-end'));
  }

  function showSection(name) {
    if (editing) return;
    const next = section === name ? null : name;
    clearSelection();
    section = next;
    applyInspectorVisibility();
    render();
  }

  function onSelect(id) {
    section = null;
    fromInbox = false;
    jump = null;
    if (revealId && revealId !== id) {
      revealId = null;
      queueMicrotask(renderEvents);
    }
  }

  // Клиент получает подробности только за ±7 дней от выбранной даты.
  // Для далёкого приглашения ждём снимка с нужного дня.
  function focus(e, viaInbox = false, day = null) {
    if (!e || editing || document.querySelector('.overlay.open')) {
      toast('Сначала закрой открытую форму');
      return;
    }
    clearSelection();
    day ??= startOfDay(new Date(e.startLocal));
    dayOffset = daysBetween(day, anchorDay);
    jump = { id: e.id, date: isoLocal(day), viaInbox };
    showDayView();
    renderDay();
    afterState();
  }

  function afterState() {
    if (jump && jump.date !== isoLocal(shownDate())) jump = null;
    if (jump && (!snapshotDay || snapshotDay === jump.date)) {
      const { id, viaInbox } = jump;
      jump = null;
      const e = events.find(x => x.id === id);
      if (e) {
        if (settings.hidden.includes(e.calendarId)) {
          revealId = id;
          renderEvents();
        }
        select(id);
        fromInbox = viaInbox;
        if (!e.allDay) {
          autoCenter = false;
          scrollTo(y(e.start < shownDate() ? 0 : minutesOf(e.start)) - scroller.clientHeight / 3);
        }
      } else toast('Встреча изменилась или была удалена');
    }
    render();
  }

  function validateDraft(start, end) {
    if (!searchDraft) return true;
    const warning = $('slot-warning');
    let message = unavailable() || syncWarning();
    if (!message && start !== null && end !== null) {
      const now = new Date();
      if (busyIntervals().some(b => start < b.end && end > b.start))
        message = 'Это время уже занято. Выбери другой промежуток.';
      else if (shownDate() < startOfDay(now) || (sameDay(shownDate(), now) && start < minutesOf(now)))
        message = 'Время начала уже прошло. Выбери другое время.';
    }
    warning.textContent = message;
    warning.hidden = !message;
    return !message;
  }

  function reminderResult(result) {
    pending.delete(result.id);
    localStarts = new Set(result.localStarts ?? []);
    render();
    toast(!result.ok ? 'Не удалось установить напоминание. Проверь время встречи.' :
      !result.enabled ? 'Локальное напоминание отменено' :
      result.atStart ? 'Напомню в начале встречи' : 'Напомню через 5 минут');
  }

  function mount() {
    $('monitor-find').addEventListener('click', () => showSection('search'));
    $('open-inbox').addEventListener('click', () => showSection('inbox'));
    $('cal-groups').addEventListener('click', ev => {
      if (ev.target.closest('.sync-label')) showSection('sync');
    });
    for (const id of ['new-start', 'new-end']) $(id).addEventListener('input', () =>
      validateDraft(readTime('new-start'), readTime('new-end')));
    document.querySelector('.inspector').addEventListener('click', ev => {
      const btn = ev.target.closest('[data-plan]');
      if (!btn) return;
      ev.preventDefault();
      const { plan, id, min } = btn.dataset;
      const e = events.find(x => x.id === id);
      switch (plan) {
        case 'back': clearSelection(); break;
        case 'inbox': showSection('inbox'); break;
        case 'invite': focus(inbox.find(x => x.id === id), true); break;
        case 'details': select(id); break;
        case 'upcoming': monitor.openEvent(id); break;
        case 'join': if (e?.joinUrl) send('openLink', e.joinUrl); break;
        case 'remind':
          if (!e || pending.has(id)) return;
          pending.add(id);
          send('localReminder', { id, enabled: !localStarts.has(id) });
          render();
          break;
        case 'length':
          length = Number(min);
          render();
          $('free-time').querySelector('[aria-pressed="true"]')?.focus({ preventScroll: true });
          break;
        case 'slot': {
          const t = Number(min);
          if (unavailable() || syncWarning() || !slots().includes(t)) { render(); return; }
          showDayView();
          autoCenter = false;
          scrollTo(y(t) - scroller.clientHeight / 3);
          showGhost(t, t + length);
          openNewEvent(t, t + length, true);
          break;
        }
        case 'refresh':
          if (!refreshing) { refreshing = true; render(); send('refresh'); }
          break;
      }
    });
  }

  return {
    mount, render, receive, focus, afterState, onSelect, reminderResult, validateDraft,
    isOpen: () => !!section,
    revealed: id => id === revealId,
    prepareDraft(on) { searchDraft = on; $('slot-warning').hidden = true; },
    refreshDone(ok) { refreshing = false; render(); if (!ok) toast('Не все календари обновились'); },
  };
})();
