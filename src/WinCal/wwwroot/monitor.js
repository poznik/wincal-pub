'use strict';

// Отдельный масштаб, временный список календарей и постоянно видимый месяц.
// Параметры вкладки «День» при этом не меняем.
const monitor = (() => {
  let active = false;
  let fullDay = false;
  let lastDay = null;
  let timeline = [];
  let upcoming = [];
  let featured = [];

  function switchTo(on) {
    if (on === active) return;
    active = on;
    document.body.classList.toggle('monitor-view', on);
    const mini = document.querySelector('.mini');
    document.querySelector(on ? '.inspector' : '.sidebar').append(mini);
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
    if (fullDay || !isToday() || !withinDay(now)) return start;
    return clamp(Math.floor((minutesOf(now) - 15) / 60), start, Math.max(start, Math.floor(endHour(now) - 4)));
  }

  function hourHeight() {
    const start = firstHour();
    const height = (scroller.clientHeight - 32) / (endHour() - start);
    const auto = !settings.expandMonitorHours && !settings.hideMonitorNight;
    return Math.max(!auto && start > startHour() ? 42 : 10, height);
  }

  function renderRange(now) {
    $('monitor-range').hidden = !isToday() || !withinDay(now);
    $('monitor-range').textContent = fullDay ? 'К текущему часу' : 'Весь день';
    const hide = !settings.expandMonitorHours;
    const count = hide && settings.hideMonitorNight ? timedSegments(visibleEvents()).filter(e =>
      e.fromMin < startHour() * 60 || e.toMin > endHour() * 60).length : 0;
    $('monitor-night').classList.toggle('active', hide);
    $('monitor-night-label').textContent = hide ? 'Показать ночь' + (count ? ` · ${count}` : '') : 'Скрыть ночь';
    const interval = `${pad(settings.monitorDayStart)}:00–${pad(settings.monitorDayEnd)}:00`;
    $('monitor-night').title = hide
      ? 'Показать все 24 часа' + (count ? `. Встреч за пределами ${interval} — ${count}` : '')
      : settings.hideMonitorNight ? `Оставить часы ${interval}` : 'Подобрать часы по встречам';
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
    // «Показать ночь» открывает в том числе уже прошедшие утренние часы.
    fullDay = settings.expandMonitorHours;
    autoCenter = true;
    clearTimeout(idleTimer);
    renderRange(new Date());
    relayout();
  }

  function receive(s) {
    // В отличие от сетки, события на полосе не зависят от выбранного месяца.
    timeline = (s.monitorEvents ?? s.events ?? [])
      .filter(e => !e.allDay && e.response !== 'declined')
      .map(e => ({ ...e, start: new Date(e.startLocal), end: new Date(e.endLocal) }))
      .sort((a, b) => a.start - b.start || a.end - b.end);
  }

  function duration(ms) {
    const m = Math.ceil(ms / 60000);
    return [m >= 60 ? `${Math.floor(m / 60)} ч` : '', m % 60 ? `${m % 60} мин` : ''].filter(Boolean).join(' ');
  }

  function eventTime(e, now, showDate = false) {
    if (e.start > now) return (showDate && !sameDay(e.start, now) ? 'Завтра ' : '') + hhmm(e.start);
    const date = sameDay(e.end, now) ? '' : featured.length > 1
      ? `${pad(e.end.getDate())}.${pad(e.end.getMonth() + 1)}, `
      : `${e.end.getDate()} ${MONTHS[e.end.getMonth()]}, `;
    return 'до ' + date + hhmm(e.end);
  }

  function renderOthers(others, now) {
    const list = $('monitor-others');
    // Сохраняем кнопки при обновлении часов, чтобы не сбрасывать фокус и прокрутку.
    while (list.childElementCount > others.length) list.lastElementChild.remove();
    list.style.setProperty('--rows', Math.max(1, others.length));
    for (const [i, item] of others.entries()) {
      let button = list.children[i];
      if (!button) {
        button = document.createElement('button');
        button.append(document.createElement('time'), document.createElement('span'));
        list.append(button);
      }
      button.dataset.id = item.id;
      button.disabled = !!editing;
      button.title = item.subject;
      button.firstElementChild.textContent = eventTime(item, now, true);
      button.lastElementChild.textContent = item.subject;
    }
  }

  function render(loaded, warning) {
    const now = new Date();
    const today = startOfDay(now);
    const tomorrow = new Date(today);
    tomorrow.setDate(today.getDate() + 1);
    const until = new Date(tomorrow);
    until.setDate(tomorrow.getDate() + 1);
    const ready = loaded && (!loadedFrom || loadedFrom <= now) && (!loadedTo || loadedTo >= now);
    upcoming = ready ? timeline.filter(item => item.end > now && item.start < until &&
      !settings.hidden.includes(item.calendarId)) : [];
    // Фильтруем до группировки, чтобы исключённая встреча не связала две соседние.
    const filtered = settings.filterMonitorCalendars;
    const eligible = filtered ? upcoming.filter(item => settings.monitorCalendarIds.includes(item.calendarId)) : upcoming;
    featured = overlapGroups(eligible).next().value ?? [];
    const first = eligible[0];
    // Приоритет панели всегда задаёт список календарей, даже если сетка упорядочена по времени.
    if (featured.length > 1) {
      const rank = calendarRank(calendarOrderIds());
      featured.sort((a, b) => rank(a) - rank(b));
    }
    const e = featured[0];
    const ongoing = e && e.start <= now;
    const nextDay = e && e.start >= tomorrow;
    const soon = e && !ongoing && e.start - now <= 10 * 60000;
    $('monitor-strip').dataset.phase = ongoing ? 'live' : soon ? 'soon' : 'normal';
    $('monitor-clock').textContent = hhmm(now);
    let status = 'Сейчас свободно';
    if (!first || first.start >= tomorrow) status = 'На сегодня всё';
    if (first && first.start <= now) status = 'Идёт событие';
    if (!isToday() || !ready || filtered || settings.hidden.length || (loadedTo && loadedTo < tomorrow) ||
        visibleEvents().some(item => item.allDay && item.busy !== false && item.response !== 'declined'))
      status = `Сегодня, ${today.getDate()} ${MONTHS[today.getMonth()]}`;
    $('monitor-status').textContent = warning || status;
    $('monitor-status').classList.toggle('warning', !!warning);
    $('monitor-event').disabled = !e || !!editing;
    $('monitor-event').title = e ? e.subject : '';
    $('monitor-countdown').textContent = !e ? '' : ongoing ? 'Осталось ' + duration(e.end - now) :
      nextDay ? 'Завтра, ' + tomorrow.getDate() + ' ' + MONTHS[tomorrow.getMonth()] :
      'Через ' + duration(e.start - now);
    $('monitor-title').textContent = e ? e.subject : !ready || warning ? 'Жду обновления календарей' :
      filtered && !settings.monitorCalendarIds.length ? 'Календари не выбраны' :
      filtered ? 'В выбранных календарях нет встреч' : 'Нет ближайших встреч';
    $('monitor-time').textContent = e ? eventTime(e, now) : '';
    $('monitor-time').classList.toggle('with-date', !!ongoing && !sameDay(e.end, today));
    renderOthers(featured.slice(1), now);
    renderRange(now);
  }

  // Над месяцем показываем следующие встречи без повтора нижней полосы.
  function agenda() {
    const others = upcoming.filter(item => !featured.includes(item)).slice(0, 4);
    if (!others.length) return '';
    const today = new Date();
    return '<section class="monitor-agenda"><h2>Дальше</h2>' + others.map(e =>
      `<button data-plan="upcoming" data-id="${esc(e.id)}">
        <span>${e.start <= today ? 'Идёт сейчас' : sameDay(e.start, today) ? 'Сегодня' : 'Завтра'}, ${hhmm(e.start)}</span>
        <strong>${esc(e.subject)}</strong></button>`).join('') + '</section>';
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
    $('monitor-night').addEventListener('click', () => {
      settings.expandMonitorHours = !settings.expandMonitorHours;
      updateHours();
    });
    $('monitor-range').addEventListener('click', () => {
      fullDay = !fullDay;
      autoCenter = true;
      clearTimeout(idleTimer);
      relayout();
      planner.render();
    });
    $('monitor-event').addEventListener('click', () => openEvent(featured[0]?.id));
    $('monitor-others').addEventListener('click', e => openEvent(e.target.closest('button')?.dataset.id));
    document.addEventListener('pointerdown', e => {
      if (active && win.classList.contains('show-calendars') && !e.target.closest('.sidebar, #toggle-sidebar'))
        toggleCalendars(false);
    });
    document.addEventListener('keydown', e => {
      if (!active || e.key !== 'Escape' || editing || moveDrag ||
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
