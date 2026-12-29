'use strict';

// Правая панель: обзор, выбранное событие, приглашения или состояние календарей.
// Подробная карточка и форма правки используют прежние обработчики в app.js.
const planner = (() => {
  const END = 18 * 60;
  const lengths = [30, 60, 90];
  let length = 30;
  let section = null;
  let returnSection = null;
  let returnScroll = 0;
  let jump = null;
  let revealId = null;
  let loaded = false;
  let snapshotDay = null;
  let localStarts = new Set();
  let refreshing = false;
  let pauseTimer = null;
  let searchDraft = false;
  let draftOptions = {};
  let selectedSlot = null;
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
    if (privacyUi.mode === 'maximum' || e.masked) return '';
    const c = calendars.find(x => x.id === e.calendarId);
    return `<span class="plan-chip"><i style="background:${esc(c?.color ?? '#888')}"></i>${esc(c?.name)}</span>`;
  };

  function fill(el, html) {
    if (!el || previous.get(el) === html) return;
    previous.set(el, html);
    el.innerHTML = html;
  }

  function receive(s) {
    if (section === 'advanced') timeSearch.invalidate();
    loaded = true;
    monitor.receive(s);
    snapshotDay = s.shownDate;
    localStarts = new Set(s.localStarts ?? []);
    invitationsUi.snapshot(s.inbox ?? []);
  }

  function reset() {
    timeSearch.reset();
    changesUi.reset();
    invitationsUi.reset();
    clearInterval(pauseTimer);
    pauseTimer = null;
    monitor.receive({});
    section = returnSection = jump = revealId = snapshotDay = null;
    returnScroll = 0;
    loaded = searchDraft = refreshing = false;
    draftOptions = {};
    selectedSlot = null;
    pending.clear();
    localStarts.clear();
  }

  // Нельзя объявлять день свободным, пока отсутствует хотя бы один источник.
  function unavailable() {
    const day = shownDate();
    if (!loaded || (snapshotDay && snapshotDay !== isoLocal(day))) return 'Загружаю день…';
    if (outsideWindow(day)) return 'Этот день ещё не загружен';
    return '';
  }

  // Для дальних дат недавний опрос ближайших трёх суток ничего не подтверждает.
  function syncWarning(until = null, from = shownDate()) {
    const now = Date.now();
    const fresh = time => time && now - Date.parse(time) < STALE_MINUTES * 60000;
    const stale = syncSources.filter(s => {
      if (!fresh(s.lastSuccessUtc) || s.authFailed) return true;
      if (!until) return false;
      if (s.failed) return true;
      if (s.full) return ![s.near, s.full].some(w => w && fresh(w.successUtc) &&
        from >= Date.parse(w.fromUtc) && until <= Date.parse(w.toUtc));
      return until > Date.parse(s.lastSuccessUtc) + 2 * 86400000 && !fresh(s.fullSuccessUtc);
    });
    if (!stale.length) return '';
    const names = privacyUi.mode === 'maximum' ? 'Календари' : stale.map(s => s.group).join(', ');
    return stale.some(s => !s.lastSuccessUtc) ? `Нет полных данных — ${names}` : `Данные могли устареть — ${names}`;
  }

  function reloadButton(detailed = false) {
    const blocked = syncSources.some(s => s.authFailed);
    const account = blocked || !syncSources.length ? (privacyUi.active
      ? small('Для проверки входа выключи защиту экрана и открой настройки.')
      : '<button class="plan-text" data-plan="accounts">Открыть настройки</button>') : '';
    const canRefresh = !blocked || (detailed && syncSources.some(s => !s.authFailed));
    const running = refreshing || (detailed && syncSources.some(s => s.loading && !s.authFailed));
    return account + (!canRefresh || !syncSources.length ? '' :
      `<button class="plan-text" data-plan="refresh" ${running ? 'disabled' : ''}>${running ? 'Обновляю…' :
        blocked ? 'Обновить доступные календари' : 'Обновить календари'}</button>`);
  }

  const timestamp = time => {
    const date = new Date(time);
    return (sameDay(date, new Date()) ? '' : dateText(date) + ', ') + hhmm(date);
  };
  const ageText = time => {
    const minutes = Math.max(0, Math.floor((Date.now() - Date.parse(time)) / 60000));
    return !minutes ? 'только что' : (minutes < 60 ? minutes + ' мин' :
      minutes < 1440 ? Math.floor(minutes / 60) + ' ч' : Math.floor(minutes / 1440) + ' дн.') + ' назад';
  };

  function calendarDetails(s, sameDate) {
    if (privacyUi.mode === 'maximum' || !s.calendars) return '';
    if (!s.calendars.length) return s.lastSuccessUtc ? small('Нет доступных календарей') : '';
    const mask = privacyUi.mode === 'busy' || (privacyUi.mode === 'personal' && s.group !== 'Exchange');
    return `<ul class="sync-calendars">${s.calendars.map((c, i) => {
      const rights = [c.canCreate && 'создание', c.canEdit && 'изменение', c.canDelete && 'удаление'].filter(Boolean);
      const dayCount = !sameDate || c.dayCount == null ? '—' : c.dayCount;
      const name = mask ? 'Календарь ' + (c.number || i + 1) : c.name;
      return `<li><div><strong>${esc(name)}</strong>${c.failed ? '<span class="sync-error">Ошибка чтения</span>' : ''}</div>
        ${small(c.rightsKnown === false ? 'Сервер не сообщил права' :
          rights.length ? 'Права — ' + rights.join(', ') : 'Только чтение')}
        ${small(c.count == null ? 'События ещё не загружены' : !c.count ? 'Нет событий в загруженном периоде' :
          `Событий за день — ${dayCount} · всего — ${c.count}`)}</li>`;
    }).join('')}</ul>`;
  }

  function rangeLine(name, range, last) {
    if (!range) return `<dt>${name}</dt><dd>${last ? timestamp(last) : 'Ещё не было'}</dd>`;
    const label = time => {
      const d = new Date(time);
      return `${pad(d.getDate())}.${pad(d.getMonth() + 1)} ${hhmm(d)}`;
    };
    return `<dt>${name}</dt><dd>${timestamp(range.successUtc)}</dd>
      <dd class="sync-range">${label(range.fromUtc)} — ${label(range.toUtc)}</dd>`;
  }

  function syncSource(s) {
    const sameDate = !s.shownDate || s.shownDate === isoLocal(shownDate());
    const day = sameDate && (s.daySuccessUtc || (!s.shownDate && s.lastSuccessUtc));
    const stale = day && Date.now() - Date.parse(day) >= STALE_MINUTES * 60000;
    const issue = s.authFailed ? 'Ошибка входа.' : s.failed ? ({
      Incomplete: 'Неполный ответ. Число пропущенных событий неизвестно.',
      Timeout: 'Истекло время ожидания ответа.', Network: 'Нет связи с сервером.',
      AccessDenied: 'Сервер отказал в доступе.',
    }[s.problem] || 'Не удалось прочитать календарь.') : '';
    const freshness = !sameDate ? 'Загружаю день…' : day ? 'День обновлён ' + ageText(day) +
      (stale ? '. Данные могли устареть.' : '') :
      s.partialDay ? 'День загружен частично' : s.lastSuccessUtc ? 'День вне загруженного периода' :
      s.failed ? 'Нет подтверждённых данных' : 'Первая загрузка…';
    const current = s.current;
    const progress = !current ? 'Обновляю календари…' :
      (current.full ? 'Полное чтение' : 'Ближнее чтение') + (current.calendarCount ?
        ` · календарь ${current.calendarIndex} из ${current.calendarCount}` : ' · список календарей');
    const resume = Date.parse(s.pausedUntilUtc);
    return `<section class="card free-card sync-source">
      <div class="plan-line"><h3>${esc(s.group)}</h3>${s.loading ?
        '<span class="sync-spinner" aria-hidden="true"></span>' : ''}</div>
      <div class="sync-freshness${stale || issue || s.partialDay ? ' delayed' : ''}">${esc(freshness)}</div>
      ${s.loading ? small(progress) : ''}
      ${issue ? notice(issue + (s.lastSuccessUtc ? ' Показаны сохранённые данные.' : '')) : ''}
      ${s.authFailed && Number.isFinite(resume) ? `<div class="sync-pause" data-resume="${resume}"></div>` : ''}
      <dl class="sync-times">
        <dt>Попытка</dt><dd>${s.lastAttemptUtc ? timestamp(s.lastAttemptUtc) : 'Ещё не было'}</dd>
        <dt>Успешное чтение</dt><dd>${s.lastSuccessUtc ? timestamp(s.lastSuccessUtc) : 'Ещё не было'}</dd>
        ${s.nextAttemptUtc ? `<dt>Следующая попытка</dt><dd>${timestamp(s.nextAttemptUtc)}</dd>` : ''}
        ${rangeLine('Полное окно', s.full, s.fullSuccessUtc)}
        ${rangeLine('Ближнее окно', s.near)}
      </dl>${calendarDetails(s, sameDate)}
    </section>`;
  }

  function syncDetails() {
    const sources = privacyUi.mode === 'maximum' ? syncSources.filter(s => s.group === 'Календари') : syncSources;
    return `<div class="card free-card sync-controls">
      <h3>${dateText(shownDate())}</h3>
      ${awaitingSync || waitingForRead.size ? notice(readPendingMessage()) : ''}
      ${!sources.length ? small('Жду подключения календарей') : ''}
      ${reloadButton(true)}
    </div>` + sources.map(syncSource).join('');
  }

  // Отсчёт паузы локальный. Не перестраиваем панель и не обращаемся к серверу.
  function updatePauses() {
    let active = false;
    for (const label of $('day-overview').querySelectorAll('[data-resume]')) {
      const left = Math.ceil((Number(label.dataset.resume) - Date.now()) / 1000);
      active ||= left > 0;
      label.textContent = left > 0 ? `До повтора входа ${Math.floor(left / 60)}:${pad(left % 60)}` : 'Жду повторного входа';
    }
    if (active && !pauseTimer) pauseTimer = setInterval(updatePauses, 1000);
    if (!active && pauseTimer) { clearInterval(pauseTimer); pauseTimer = null; }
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

  function searchEnd() {
    const end = shownDate();
    end.setMinutes(END);
    return end;
  }

  function freeTime() {
    if (privacyUi.active || !loaded) return '';
    const heading = `<div class="ts-head"><h3>Найти время</h3>
      <button data-plan="advanced">Все параметры ›</button></div>`;
    if (dayOffset < 0 || unavailable())
      return `<section class="card free-card">${heading}</section>`;
    const end = searchEnd();
    const warning = syncWarning(end);
    const buttons = lengths.map(n =>
      `<button data-plan="length" data-min="${n}" aria-pressed="${n === length}">${n} мин</button>`).join('');
    const gaps = warning ? '' : slots().map(t =>
      `<button class="plan-slot" data-plan="slot" data-min="${t}">${asTime(t)} — ${asTime(t + length)}<span aria-hidden="true">+</span></button>`).join('');
    if (loadedTo && end > loadedTo) return `<section class="card free-card">${heading}${small('День загружен не полностью')}</section>`;
    return `<section class="card free-card">
      ${heading}
      <div class="plan-duration" role="group" aria-label="Длительность">${buttons}</div>
      ${warning ? notice(warning) + reloadButton() : gaps || small('До 18:00 нет свободного окна')}
      <div class="plan-muted">По всем календарям до 18:00</div>
    </section>`;
  }


  function countdown(e, now) {
    if (!isToday() || e.allDay || e.end <= now) return '';
    if (e.start <= now) return 'Идёт сейчас';
    const m = Math.ceil((e.start - now) / 60000);
    return 'Через ' + (m < 60 ? `${m} мин` : `${Math.floor(m / 60)} ч${m % 60 ? ' ' + m % 60 + ' мин' : ''}`);
  }

  const camera = '<svg width="17" height="17" viewBox="0 0 24 24" aria-hidden="true"><rect x="2" y="5" width="13" height="14" rx="3"/><path d="M15 10l6-4v12l-6-4z"/></svg>';
  const bell = '<svg width="16" height="16" viewBox="0 0 24 24" aria-hidden="true"><path d="M6 10a6 6 0 0 1 12 0c0 5 2 5 2 7H4c0-2 2-2 2-7zm4 10q2 2 4 0"/></svg>';

  const alertsOn = e => settings.notificationMode !== 'off' && !settings.mutedCalendarIds?.includes(e.calendarId);

  function hero(e, auto) {
    if (e.masked) return `<div class="card plan-hero"><div class="insp-title">${e.busy === false ? 'Свободно' : 'Занято'}</div>
      ${auto ? `<div>${when(e)}</div>` : ''}</div>`;
    if (awaitingRead(e)) return `<div class="card">${small(readPendingMessage(e))}${reloadButton()}</div>`;
    const now = new Date();
    const invite = invitationsUi.find(e.id);
    const id = esc(e.id);
    const link = joinUi.hero(e, camera);
    const already = e.reminders?.includes(0);
    const active = already || localStarts.has(e.id);
    const reminder = !privacyUi.active && alertsOn(e) && !e.allDay && e.start > now && e.response !== 'declined'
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
      ${invite ? invitationsUi.conflict(invite) + small('Приглашение без ответа') : ''}
      ${!auto && !privacyUi.active && e.canRespond && !e.allDay
        ? `<button class="plan-text" data-plan="alternatives" data-id="${id}">Свободные варианты</button>` : ''}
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
      section === 'changes' ? 'Изменения' : section === 'advanced' ? 'Найти время' : section === 'search' ? date :
      selectedId ? 'Событие' : isToday() ? 'Ближайшее событие' : 'План на день';
    const action = section === 'advanced' ? back('К быстрому поиску', 'quick') : auto || editing ? small(date) :
      returnSection && selectedId ? back(returnSection === 'changes' ? 'К изменениям' : 'К приглашениям', returnSection)
        : back(monitor.active ? 'Закрыть' : 'К обзору');
    $('monitor-find').setAttribute('aria-pressed', String(section === 'search' || section === 'advanced'));
    $('monitor-find').disabled = privacyUi.active || !!editing;
    $('panel-head').hidden = monitor.active && auto;
    fill($('panel-head'), `<h2>${heading}</h2>${action}`);
    $('open-inbox').setAttribute('aria-pressed', String(section === 'inbox'));
    $('open-inbox').disabled = privacyUi.active || !!editing;
    changesUi.button(section === 'changes', privacyUi.active || !!editing);
    const sync = $('open-sync');
    sync.setAttribute('aria-pressed', String(section === 'sync'));
    sync.disabled = !!editing;
    sync.classList.toggle('sync-issue', syncSources.some(s => s.failed || s.authFailed));
    sync.classList.toggle('sync-wait', awaitingSync || waitingForRead.size > 0);
    let content = '';
    if (section === 'inbox') content = invitationsUi.list(loaded, syncWarning());
    else if (section === 'changes') content = '<div id="changes-list"></div>';
    else if (section === 'sync') content = syncDetails();
    else if (section === 'advanced') content = '<div id="time-search"></div>';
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
    if (section === 'changes') changesUi.display($('changes-list'));
    if (section === 'advanced') timeSearch.display($('time-search'), chooseSlot, refreshing);
    if (section === 'sync' || pauseTimer) updatePauses();
    if (!editing && selected) fill($('event-hero'), hero(selected, false));
    fill($('free-time'), !editing && (monitor.active ? section === 'search' : !section) ? freeTime() : '');
    if (searchDraft && $('new-overlay').classList.contains('open'))
      validateDraft(readTime('new-start'), newEndMinutes());
  }

  function showSection(name) {
    if (editing || (privacyUi.active && name !== 'sync')) return;
    const next = section === name ? null : name;
    const scroll = name === returnSection ? returnScroll : 0;
    clearSelection();
    section = next;
    applyInspectorVisibility();
    render();
    $('panel-scroll').scrollTop = scroll;
  }

  function onSelect(id) {
    if (section === 'advanced') timeSearch.reset();
    section = null;
    returnSection = null;
    jump = null;
    if (revealId && revealId !== id) {
      revealId = null;
      queueMicrotask(renderEvents);
    }
  }

  // Клиент получает подробности только за ±7 дней от выбранной даты.
  // Для далёкого приглашения ждём снимка с нужного дня.
  function focus(e, origin = null, day = null) {
    if (!e || editing || document.querySelector('.overlay.open, dialog[open]')) {
      toast('Сначала закрой открытую форму');
      return;
    }
    const scroll = $('panel-scroll').scrollTop;
    clearSelection();
    day ??= startOfDay(new Date(e.startLocal));
    dayOffset = daysBetween(day, anchorDay);
    jump = { id: e.id, date: isoLocal(day), origin, scroll };
    showDayView();
    renderDay();
    afterState();
  }

  function afterState() {
    if (jump && jump.date !== isoLocal(shownDate())) jump = null;
    if (jump && (!snapshotDay || snapshotDay === jump.date)) {
      const { id, origin, scroll } = jump;
      jump = null;
      const e = events.find(x => x.id === id);
      if (e) {
        if (settings.hidden.includes(e.calendarId)) {
          revealId = id;
          renderEvents();
        }
        select(id);
        returnSection = origin;
        returnScroll = scroll;
        if (!e.allDay) {
          autoCenter = false;
          scrollTo(y(e.start < shownDate() ? 0 : minutesOf(e.start)) - scroller.clientHeight / 3);
        }
      } else {
        if (origin && !privacyUi.active) {
          section = origin;
          applyInspectorVisibility();
          render();
          $('panel-scroll').scrollTop = scroll;
        }
        toast('Встреча изменилась или была удалена');
      }
    }
    render();
  }

  function chooseSlot(slot) {
    if (privacyUi.active || editing || moveDrag || busyWriting() || document.querySelector('.overlay.open')) return;
    const day = parseLocal(slot.date);
    showDayView();
    if (!sameDay(day, shownDate())) {
      dayOffset = daysBetween(day, anchorDay);
      renderDay();
    }
    autoCenter = false;
    scrollTo(y(slot.start) - scroller.clientHeight / 3);
    showGhost(slot.start, slot.end);
    selectedSlot = slot;
    try { openNewEvent(slot.start, slot.end, true); }
    finally { selectedSlot = null; }
    if ($('new-overlay').classList.contains('open')) validateDraft(slot.start, slot.end);
  }

  function validateDraft(start, end) {
    if (!searchDraft) return true;
    const warning = $('slot-warning');
    const day = parseLocal(newEventDate);
    const until = new Date(day);
    until.setMinutes(end ?? END);
    const { before = 0, after = 0, excludedCalendarIds = [] } = draftOptions;
    const stop = new Date(+until + after * 60000);
    const from = new Date(day);
    from.setMinutes(start ?? 0);
    const begin = new Date(+from - before * 60000);
    let message = unavailable() || syncWarning(stop, begin);
    if (!message && start !== null && end !== null) {
      const now = new Date();
      if (!sameDay(day, shownDate())) message = 'Заново выбери день для поиска свободного времени.';
      else if (!timeSearch.validTimes(day, start, end)) message = 'Проверь время встречи в день перевода часов.';
      else if (outsideInterval(begin, stop)) message = 'Встреча с запасами выходит за загруженный период.';
      else if (calendars.length && calendars.every(c => excludedCalendarIds.includes(c.id)))
        message = 'Для проверки нужен хотя бы один календарь.';
      else if (events.some(e => e.busy !== false && e.response !== 'declined' &&
          !excludedCalendarIds.includes(e.calendarId) && e.start < stop && e.end > begin))
        message = before || after ? 'Время с учётом запасов уже занято.' : 'Это время уже занято. Выбери другой промежуток.';
      else if (from < now) message = 'Время начала уже прошло. Выбери другое время.';
    }
    const caution = excludedCalendarIds.includes(pickerValue($('new-calendar')))
      ? 'Занятость выбранного календаря не проверялась.'
      : excludedCalendarIds.length ? 'Проверены только отмеченные в поиске календари.' : '';
    warning.textContent = message || caution;
    warning.hidden = !warning.textContent;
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
    changesUi.mount(() => {
      if (privacyUi.active || editing) return;
      if (win.classList.contains('show-calendars')) monitor.toggleCalendars(false);
      showDayView();
      showSection('changes');
    }, e => { if (!privacyUi.active) focus(e, 'changes'); });
    $('monitor-find').addEventListener('click', () => section === 'advanced' ? clearSelection() : showSection('search'));
    $('open-inbox').addEventListener('click', () => { showDayView(); showSection('inbox'); });
    const openSync = () => {
      if (editing) return;
      if (win.classList.contains('show-calendars')) monitor.toggleCalendars(false);
      showDayView();
      showSection('sync');
    };
    $('open-sync').addEventListener('click', openSync);
    $('cal-groups').addEventListener('click', ev => {
      if (ev.target.closest('.sync-label')) openSync();
    });
    for (const id of ['new-start', 'new-end', 'new-next-day']) $(id).addEventListener('input', () =>
      validateDraft(readTime('new-start'), newEndMinutes()));
    $('new-calendar').addEventListener('change', () => validateDraft(readTime('new-start'), newEndMinutes()));
    document.addEventListener('keydown', ev => {
      if (ev.key !== 'Escape' || section !== 'advanced' || win.classList.contains('show-calendars') ||
          document.querySelector('.overlay.open, .context-menu.open, dialog[open]')) return;
      ev.stopImmediatePropagation();
      if ($('time-search').contains(document.activeElement)) document.activeElement.blur();
      $('panel-head').querySelector('[data-plan="quick"]')?.click();
    });
    document.querySelector('.inspector').addEventListener('click', ev => {
      const btn = ev.target.closest('[data-plan]');
      if (!btn) return;
      ev.preventDefault();
      const { plan, id, min } = btn.dataset;
      const e = events.find(x => x.id === id);
      switch (plan) {
        case 'back': clearSelection(); break;
        case 'advanced':
          if (privacyUi.active) return;
          showSection('advanced');
          $('time-search').querySelector('[data-profile][aria-pressed="true"]')?.focus({ preventScroll: true });
          break;
        case 'quick':
          if (monitor.active) showSection('search'); else clearSelection();
          $('free-time').querySelector('[data-plan="advanced"]')?.focus();
          break;
        case 'changes':
        case 'inbox': showSection(plan); break;
        case 'invite': if (!privacyUi.active) focus(invitationsUi.find(id), 'inbox'); break;
        case 'alternatives': invitationsUi.open(e); break;
        case 'details': select(id); break;
        case 'upcoming': monitor.openEvent(id); break;
        case 'join': if (e) joinUi.open(e); break;
        case 'accounts': if (!privacyUi.active) send('openAccounts'); break;
        case 'remind':
          if (privacyUi.active || !e || !alertsOn(e) || e.masked || pending.has(id)) return;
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
          if (privacyUi.active || unavailable() || syncWarning(searchEnd()) || !slots().includes(t)) { render(); return; }
          chooseSlot({ date: isoLocal(shownDate()), start: t, end: t + length });
          break;
        }
        case 'refresh':
          if (!refreshing) {
            if (section === 'advanced') timeSearch.invalidate();
            refreshing = true;
            render();
            send('refresh');
          }
          break;
      }
    });
  }

  return {
    mount, render, receive, reset, focus, chooseSlot, afterState, onSelect, reminderResult, validateDraft,
    isSearchDraft: () => searchDraft,
    isOpen: () => !!section,
    revealed: id => id === revealId,
    prepareDraft(on, options) {
      searchDraft = on;
      draftOptions = on ? options ?? selectedSlot?.options ?? {} : {};
      $('slot-warning').hidden = true;
    },
    searchOptions: () => draftOptions,
    busyIntervals(payload) { if (section === 'advanced' && !privacyUi.active) timeSearch.receive(payload); },
    refreshDone(ok) { refreshing = false; render(); if (!ok) toast('Не все календари обновились'); },
  };
})();
