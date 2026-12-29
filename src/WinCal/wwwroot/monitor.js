'use strict';

// Отдельный масштаб, временный список календарей и постоянно видимый месяц.
// Параметры вкладки «День» при этом не меняем.
const monitor = (() => {
  let active = false;
  let fullDay = false;
  let lastDay = null;
  let timeline = [];
  let upcoming = [];
  let current = null;
  let next = null;

  function switchTo(on) {
    if (on === active) return;
    active = on;
    document.body.classList.toggle('monitor-view', on);
    const mini = document.querySelector('.mini');
    // Список встреч нужен чаще месяца, поэтому он ближе к полосе и основному экрану.
    if (on) document.querySelector('.inspector').prepend(mini);
    else document.querySelector('.sidebar').append(mini);
    toggleCalendars(false);
    lastDay = null;
    resetRange();
    if (on) selectDay(shownDate());
  }

  function toggleCalendars(open = !win.classList.contains('show-calendars')) {
    win.classList.toggle('show-calendars', open);
    $('toggle-sidebar').classList.toggle('on', !active || open);
    $('toggle-sidebar').setAttribute('aria-expanded', String(open));
    if (open) $('cal-groups').querySelector('button')?.focus();
  }

  function resetRange() {
    fullDay = false;
    clearTimeout(idleTimer);
    autoCenter = true;
  }

  function selectDay(day) {
    if (lastDay !== isoLocal(day)) resetRange();
    lastDay = isoLocal(day);
  }

  // Берём те же отрезки, что и сетка, уже с учётом даты и видимости календарей.
  let firstStart = null, lastEnd = null;
  function setDayEvents(segments) {
    firstStart = segments.length ? Math.min(...segments.map(e => e.fromMin)) : null;
    lastEnd = segments.length ? Math.max(...segments.map(e => e.toMin)) : null;
  }

  function endHour(now = new Date()) {
    if (settings.expandMonitorHours) return 24;
    if (settings.hideMonitorNight) return settings.monitorDayEnd;
    // Ровно час до нижнего края, даже если встреча закончилась в середине часа.
    // Когда все встречи прошли, в сетке остаётся текущий час.
    const end = lastEnd === null ? settings.monitorDayEnd * 60 : Math.min(1440, lastEnd + 60);
    return isToday() && minutesOf(now) >= end ? now.getHours() + 1 : end / 60;
  }

  function startHour(now = new Date()) {
    if (settings.expandMonitorHours) return 0;
    if (settings.hideMonitorNight) return settings.monitorDayStart;
    const first = firstStart === null ? settings.monitorDayStart : Math.floor(firstStart / 60);
    const start = Math.min(first, settings.monitorDayStart, Math.floor(endHour(now) - 4));
    return Math.max(0, isToday() ? Math.min(start, now.getHours()) : start);
  }

  const withinDay = now => now.getHours() >= startHour(now) && minutesOf(now) < endHour(now) * 60;

  // Сохраняем все 24 часа в DOM для прокрутки, создания и переноса мышью.
  // К вечеру оставляем хотя бы четыре часа, если позволяет интервал.
  function firstHour() {
    const now = new Date();
    const start = startHour(now);
    if (fullDay || settings.expandMonitorHours || !isToday() || !withinDay(now)) return start;
    return clamp(Math.floor((minutesOf(now) - 15) / 60), start, Math.max(start, Math.floor(endHour(now) - 4)));
  }

  function hourHeight() {
    const start = firstHour();
    const height = (scroller.clientHeight - 32) / (endHour() - start);
    const auto = !settings.expandMonitorHours && !settings.hideMonitorNight;
    return Math.max(!auto && start > startHour() ? 42 : 10, height);
  }

  // На другой день и вне заданных часов «остаток дня» совпадает со «всем днём».
  function renderRange(now) {
    const rest = isToday() && withinDay(now);
    const range = settings.expandMonitorHours ? 'full' : fullDay || !rest ? 'day' : 'rest';
    for (const button of $('monitor-range').children) {
      button.classList.toggle('on', button.dataset.range === range);
      button.setAttribute('aria-pressed', String(button.dataset.range === range));
    }
    const [restButton, , fullButton] = $('monitor-range').children;
    restButton.hidden = !rest;
    // При границах, заданных вручную, подсказываем, сколько встреч за ними осталось.
    const count = settings.hideMonitorNight && !settings.expandMonitorHours ? timedSegments(visibleEvents()).filter(e =>
      e.fromMin < startHour() * 60 || e.toMin > endHour() * 60).length : 0;
    fullButton.textContent = '24 часа' + (count ? ` · ${count}` : '');
    fullButton.title = count ? `Встреч за пределами ${pad(settings.monitorDayStart)}:00–${pad(settings.monitorDayEnd)}:00 — ${count}` : '';
  }

  function setRange(range) {
    const expand = range === 'full';
    fullDay = range === 'day';
    if (settings.expandMonitorHours !== expand) {
      settings.expandMonitorHours = expand;
      saveSettings();
    }
    autoCenter = true;
    clearTimeout(idleTimer);
    relayout();
    planner.render();
  }

  function showHoursSettings() {
    const start = $('monitor-day-start'), end = $('monitor-day-end');
    $('monitor-hide-night').checked = settings.hideMonitorNight;
    $('monitor-auto-note').hidden = settings.hideMonitorNight;
    start.parentElement.hidden = !settings.hideMonitorNight;
    start.value = settings.monitorDayStart;
    end.value = settings.monitorDayEnd;
    for (const option of start.options) option.disabled = Number(option.value) >= settings.monitorDayEnd;
    for (const option of end.options) option.disabled = Number(option.value) <= settings.monitorDayStart;
  }

  function updateHours() {
    saveSettings();
    showHoursSettings();
    if (!active) return;
    fullDay = false;
    autoCenter = true;
    clearTimeout(idleTimer);
    renderRange(new Date());
    relayout();
  }

  function receive(s) {
    // В отличие от сетки, события на полосе не зависят от выбранного месяца.
    timeline = (s.monitorEvents ?? s.events ?? [])
      .filter(e => !e.allDay && e.response !== 'declined')
      .map(e => ({ ...e, start: new Date(e.startLocal), end: new Date(e.endLocal) }));
  }

  function duration(ms) {
    const m = Math.ceil(ms / 60000);
    return [m >= 60 ? `${Math.floor(m / 60)} ч` : '', m % 60 ? `${m % 60} мин` : ''].filter(Boolean).join(' ');
  }

  const ANSWERS = { noreply: 'нет ответа', tentative: 'возможно' };

  function endTime(e, now) {
    return (sameDay(e.end, now) ? '' : `${e.end.getDate()} ${MONTHS[e.end.getMonth()]}, `) + hhmm(e.end);
  }

  const put = (id, text) => { $(id).textContent = text; };

  function render(loaded, warning) {
    const now = new Date();
    const today = startOfDay(now);
    const tomorrow = new Date(today);
    tomorrow.setDate(today.getDate() + 1);
    const until = new Date(tomorrow);
    until.setDate(tomorrow.getDate() + 1);
    const ready = loaded && (!loadedFrom || loadedFrom <= now) && (!loadedTo || loadedTo >= now);
    // Главную встречу выбирает время. При равном начале приглашение без ответа
    // уступает остальным, дальше решает порядок календарей.
    const rank = calendarRank(calendarOrderIds());
    upcoming = ready ? timeline.filter(item => item.end > now && item.start < until &&
      !settings.hidden.includes(item.calendarId))
      .sort((a, b) => a.start - b.start ||
        (a.response === 'noreply') - (b.response === 'noreply') || rank(a) - rank(b) || a.end - b.end) : [];
    const filtered = settings.filterMonitorCalendars;
    const eligible = upcoming.filter(item => !filtered || settings.monitorCalendarIds.includes(item.calendarId));
    const live = eligible.filter(item => item.start <= now);
    const later = eligible.slice(live.length);
    current = live[0] ?? null;
    next = later[0] ?? null;

    put('monitor-clock', hhmm(now));
    put('monitor-status', warning || `${today.getDate()} ${MONTHS[today.getMonth()]}`);
    $('monitor-status').classList.toggle('warning', !!warning);

    // Свободным время называем, только когда учтены все календари и события на весь день.
    const certain = ready && !warning && isToday() && !filtered && !settings.hidden.length &&
      (!loadedTo || loadedTo >= tomorrow) &&
      !visibleEvents().some(item => item.allDay && item.busy !== false && item.response !== 'declined');
    const more = live.length > 1 ? `ещё ${live.length - 1}` : '';
    put('monitor-current-label', current
      ? ['Сейчас, до ' + endTime(current, now), ANSWERS[current.response], more].filter(Boolean).join(' · ') : 'Сейчас');
    put('monitor-current-title', current ? current.subject : !ready || warning ? 'Нет данных' :
      (certain ? 'Свободно' : 'Нет встреч') + (next && next.start < tomorrow ? ' до ' + hhmm(next.start) : ''));
    $('monitor-current').disabled = !current || !!editing;
    $('monitor-current').title = current?.subject ?? '';
    $('monitor-progress').hidden = !current;
    if (current) $('monitor-progress').firstElementChild.style.width =
      (now - current.start) / (current.end - current.start) * 100 + '%';

    const wait = next && next.start - now;
    const nextDay = next && next.start >= tomorrow && wait > 3600_000;
    $('monitor-strip').dataset.phase = next && wait <= 10 * 60000 ? 'soon' : 'normal';
    $('monitor-event').disabled = !next || !!editing;
    $('monitor-event').title = next?.subject ?? '';
    $('monitor-event').classList.toggle('empty', !next);
    put('monitor-countdown', !next ? '' : nextDay ? 'Завтра' : 'Через ' + duration(wait));
    put('monitor-time', next ? hhmm(next.start) : '');
    put('monitor-title', next ? next.subject : !ready || warning ? 'Жду обновления календарей' :
      filtered && !settings.monitorCalendarIds.length ? 'Календари не выбраны' :
      current ? 'Дальше встреч нет' :
      filtered ? 'В выбранных календарях нет встреч' : 'Нет ближайших встреч');
    const same = next ? later.slice(1).filter(item => +item.start === +next.start) : [];
    const answer = next && ANSWERS[next.response];
    put('monitor-same', [answer && answer[0].toUpperCase() + answer.slice(1),
      same.length && 'Одновременно: ' + same.map(item => item.subject).join(', ')].filter(Boolean).join(' · '));
    showCall('current', current);
    showCall('event', next);
    fitTitle();
    renderRange(now);
    dayDone = ready && !warning && !settings.hidden.length;
  }

  // Отдельная кнопка оставляет нажатие по названию для открытия карточки.
  function showCall(slot, item) {
    const button = $('monitor-join-' + slot);
    if (!button) return;
    const links = item?.links?.filter(link => link.service) ?? [];
    const visible = links.length > 0 && !item.masked && !awaitingRead(item) && !editing;
    button.hidden = !visible;
    const action = !visible ? '' : links.length > 1 ? 'Выбрать ссылку' :
      'Подключиться · ' + links[0].service + ' · ' + links[0].domain;
    button.title = action;
    button.setAttribute('aria-label', action);
  }

  // Длинное название не обрезаем одной строкой, а набираем мельче в две.
  function fitTitle() {
    const title = $('monitor-title');
    $('monitor-event').classList.remove('long');
    $('monitor-event').classList.toggle('long', title.scrollWidth > title.clientWidth);
  }

  // Под месяцем все оставшиеся встречи сегодня и завтра. Те, что видны на полосе,
  // не пропускаем: иначе список начинался бы не с ближайшей.
  let dayDone = false;
  function agenda() {
    const now = new Date();
    const isTomorrow = e => e.start > now && !sameDay(e.start, now);
    const rows = list => list.map((e, i) => {
      const same = i && +list[i - 1].start === +e.start;
      const color = calendars.find(c => c.id === e.calendarId)?.color ?? '#8e8e93';
      const answer = ANSWERS[e.response];
      return `<button data-plan="upcoming" data-id="${esc(e.id)}" title="${esc(e.subject)}${answer ? ` — ${answer}` : ''}"
        class="${[e.start <= now && 'live', e.response === 'noreply' && 'noreply', same && 'same'].filter(Boolean).join(' ')}"
        style="--c:${esc(color)}"><time>${hhmm(e.start)}</time><i></i><strong>${esc(e.subject)}</strong></button>`;
    }).join('');
    const today = upcoming.filter(e => !isTomorrow(e)), tomorrow = upcoming.filter(isTomorrow);
    const heading = today.length ? 'Сегодня' : dayDone ? 'На сегодня всё' : '';
    if (!heading && !tomorrow.length) return '';
    return '<section class="monitor-agenda">' + (heading ? `<h2>${heading}</h2>` : '') + rows(today) +
      (tomorrow.length ? '<h2>Завтра</h2>' + rows(tomorrow) : '') + '</section>';
  }

  function openEvent(id) {
    const e = upcoming.find(item => item.id === id);
    if (!e) return;
    const now = new Date();
    const day = startOfDay(e.start < now ? now : e.start);
    if (sameDay(day, shownDate()) && visibleEvents().some(item => item.id === e.id)) {
      select(e.id);
      if (!settings.expandMonitorHours) {
        const card = layer.querySelector('.ev.selected');
        card?.scrollIntoView({ block: card.classList.contains('outside-hours') ? 'center' : 'nearest' });
      }
    } else planner.focus(e, false, day);
  }

  function mount() {
    for (let h = 0; h < 24; h++) {
      $('monitor-day-start').add(new Option(pad(h) + ':00', h));
      $('monitor-day-end').add(new Option(pad(h + 1) + ':00', h + 1));
    }
    $('monitor-hours').addEventListener('change', () => {
      settings.hideMonitorNight = $('monitor-hide-night').checked;
      settings.expandMonitorHours = false;
      settings.monitorDayStart = Number($('monitor-day-start').value);
      settings.monitorDayEnd = Number($('monitor-day-end').value);
      updateHours();
    });
    $('monitor-range').addEventListener('click', e => {
      const button = e.target.closest('button');
      if (button) setRange(button.dataset.range);
    });
    for (const slot of ['current', 'event']) {
      const target = $('monitor-' + slot);
      const pair = document.createElement('div');
      pair.className = 'monitor-pair';
      const button = document.createElement('button');
      button.id = 'monitor-join-' + slot;
      button.hidden = true;
      button.className = 'monitor-call';
      button.innerHTML = '<svg width="20" height="20" viewBox="0 0 24 24" fill="currentColor" aria-hidden="true"><rect x="2" y="5" width="13" height="14" rx="3"/><path d="M17 10l5-4v12l-5-4z"/></svg>';
      button.addEventListener('click', () => {
        const event = slot === 'current' ? current : next;
        if (event && !button.hidden && !awaitingRead(event)) joinUi.open(event);
      });
      target.replaceWith(pair);
      pair.append(target, button);
    }
    $('monitor-current').addEventListener('click', () => openEvent(current?.id));
    $('monitor-event').addEventListener('click', () => openEvent(next?.id));
    new ResizeObserver(() => { if (active) fitTitle(); }).observe($('monitor-strip'));
    document.fonts.addEventListener('loadingdone', fitTitle);
    document.addEventListener('pointerdown', e => {
      if (win.classList.contains('show-calendars') && !e.target.closest('.sidebar, #toggle-sidebar'))
        toggleCalendars(false);
    });
    document.addEventListener('keydown', e => {
      if ((!active && !win.classList.contains('show-calendars')) || e.key !== 'Escape' || editing || moveDrag ||
          document.querySelector('.overlay.open, .context-menu.open, .rem-pick.open')) return;
      if (win.classList.contains('show-calendars')) {
        toggleCalendars(false);
        $('toggle-sidebar').focus();
      } else if (planner.isOpen() || selectedId) clearSelection();
    });
  }

  return { get active() { return active; }, mount, switchTo, receive, render, toggleCalendars,
    resetRange, selectDay, setDayEvents, firstHour, endHour, hourHeight, withinDay, showHoursSettings, agenda, openEvent };
})();
