'use strict';

// Отдельный масштаб, временный список календарей и постоянно видимый месяц.
// Параметры вкладки «День» при этом не меняем.
const monitor = (() => {
  let active = false;
  let fullDay = false;
  let lastDay = null;
  let timeline = [];
  let upcoming = [];
  let featured = null;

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

  const startHour = () => settings.hideMonitorNight ? settings.monitorDayStart : 0;
  const endHour = () => settings.hideMonitorNight ? settings.monitorDayEnd : 24;
  const withinDay = now => now.getHours() >= startHour() && now.getHours() < endHour();

  // Сохраняем все 24 часа в DOM для прокрутки, создания и переноса мышью.
  // Ночью показываем выбранный день целиком. К вечеру оставляем хотя бы
  // четыре часа, если позволяет интервал, чтобы сетка не раздувалась.
  function firstHour() {
    const now = new Date();
    if (fullDay || !isToday() || !withinDay(now)) return startHour();
    return clamp(Math.floor((minutesOf(now) - 15) / 60), startHour(), Math.max(startHour(), endHour() - 4));
  }

  function hourHeight() {
    const start = firstHour();
    const height = (scroller.clientHeight - 32) / (endHour() - start);
    return Math.max(start > startHour() ? 42 : 10, height);
  }

  function renderRange(now) {
    $('monitor-range').hidden = !isToday() || !withinDay(now);
    $('monitor-range').textContent = fullDay ? 'К текущему часу' : 'Весь день';
    const hide = settings.hideMonitorNight;
    const count = hide ? timedSegments(visibleEvents()).filter(e =>
      e.fromMin < startHour() * 60 || e.toMin > endHour() * 60).length : 0;
    $('monitor-night').classList.toggle('active', hide);
    $('monitor-night-label').textContent = hide ? 'Показать ночь' + (count ? ` · ${count}` : '') : 'Скрыть ночь';
    const interval = `${pad(settings.monitorDayStart)}:00–${pad(settings.monitorDayEnd)}:00`;
    $('monitor-night').title = hide
      ? `Показать все 24 часа. Встреч за пределами ${interval} — ${count}`
      : `Оставить часы ${interval}. Границы можно изменить в настройках второго монитора`;
  }

  function showHoursSettings() {
    const start = $('monitor-day-start'), end = $('monitor-day-end');
    $('monitor-hide-night').checked = settings.hideMonitorNight;
    start.disabled = end.disabled = !settings.hideMonitorNight;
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
    if (!settings.hideMonitorNight) fullDay = true;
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
    // Выбираем из всех встреч на сегодня и завтра, до ограничения списка «Дальше».
    const filtered = settings.filterMonitorCalendars;
    featured = filtered ? upcoming.find(item => settings.monitorCalendarIds.includes(item.calendarId)) : upcoming[0];
    const e = featured;
    const ongoing = e && e.start <= now;
    const nextDay = e && e.start >= tomorrow;
    const soon = e && !ongoing && e.start - now <= 10 * 60000;
    const endDate = ongoing && !sameDay(e.end, today) ? `${e.end.getDate()} ${MONTHS[e.end.getMonth()]}, ` : '';
    $('monitor-strip').dataset.phase = ongoing ? 'live' : soon ? 'soon' : 'normal';
    $('monitor-clock').textContent = hhmm(now);
    let status = 'Сейчас свободно';
    if (!e || nextDay) status = 'На сегодня всё';
    if (ongoing) status = 'Идёт событие';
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
    $('monitor-time').textContent = !e ? '' : ongoing ? 'до ' + endDate + hhmm(e.end) : hhmm(e.start);
    renderRange(now);
  }

  // Над месяцем показываем следующие встречи без повтора нижней полосы.
  function agenda() {
    const others = upcoming.filter(item => item !== featured).slice(0, 4);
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
      if (settings.hideMonitorNight) {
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
      settings.monitorDayStart = Number($('monitor-day-start').value);
      settings.monitorDayEnd = Number($('monitor-day-end').value);
      updateHours();
    });
    $('monitor-night').addEventListener('click', () => {
      settings.hideMonitorNight = !settings.hideMonitorNight;
      updateHours();
    });
    $('monitor-range').addEventListener('click', () => {
      fullDay = !fullDay;
      autoCenter = true;
      clearTimeout(idleTimer);
      relayout();
      planner.render();
    });
    $('monitor-event').addEventListener('click', () => openEvent(featured?.id));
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
    resetRange, selectDay, firstHour, hourHeight, withinDay, showHoursSettings, agenda, openEvent };
})();
