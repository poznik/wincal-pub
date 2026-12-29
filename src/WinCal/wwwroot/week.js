'use strict';

// Сводка и интервалы приходят из полного снимка. События сетки дня
// охватывают лишь часть недели и зависят от видимости календарей.
const weekUi = (() => {
  const reasonNames = { stale: 'Устарело', auth: 'Нужен вход', partial: 'Не всё загружено',
    loading: 'Загрузка…', outside: 'Вне периода' };
  const layers = { exchange: 'Exchange', iCloud: 'iCloud', conflicts: 'Пересечения',
    dense: 'Плотно', outside: 'Вне графика', free: 'Свободно' };
  const plurals = new Intl.PluralRules('ru');
  const amount = (n, one, few, many) => n + ' ' + ({ one, few, many })[plurals.select(n)];
  let root, actions, selected, dates, pending, report, timer, mode, minimum = 60;

  function mount(callbacks) {
    actions = callbacks;
    root = $('week-view');
    root.addEventListener('click', click);
    root.addEventListener('keydown', e => {
      if (!e.target.matches('.week-date') || e.altKey || e.ctrlKey || e.metaKey) return;
      const step = { ArrowLeft: -1, ArrowRight: 1 }[e.key];
      if (!step) return;
      e.preventDefault();
      const headers = [...root.querySelectorAll('.week-date')];
      headers[headers.indexOf(e.target) + step]?.focus();
    });
  }

  function reset() {
    if (pending) send('cancelWeek', { requestId: pending });
    clearTimeout(timer);
    pending = report = selected = dates = mode = null;
    root.replaceChildren();
    root.removeAttribute('aria-busy');
  }

  function render(day) {
    const date = isoLocal(day);
    const nav = root.contains(document.activeElement) &&
      document.activeElement.closest('.insp-nav') ? document.activeElement.id : null;
    if (mode !== privacyUi.mode || !dates?.includes(date)) {
      reset();
      mode = privacyUi.mode;
      const monday = startOfDay(day);
      monday.setDate(day.getDate() - (day.getDay() + 6) % 7);
      dates = Array.from({ length: 7 }, (_, index) => {
        const d = new Date(monday);
        d.setDate(monday.getDate() + index);
        return isoLocal(d);
      });
    }
    pending = crypto.randomUUID();
    root.setAttribute('aria-busy', 'true');
    const changed = selected !== date;
    selected = date;
    if (!report || changed) display();
    if (nav) $(nav).focus({ preventScroll: true });
    send('requestWeek', { requestId: pending, date });
  }

  function receive(data) {
    if (!pending || data?.requestId !== pending || mode !== privacyUi.mode) return;
    pending = null;
    root.removeAttribute('aria-busy');
    const valid = data.ok && data.masked === privacyUi.active && data.summary &&
      data.from === dates[0] && data.to === dates[6] &&
      Array.isArray(data.days) && data.days.length === 7 && data.days.every((d, i) =>
        d?.date === dates[i] && ['busy', 'work', ...Object.keys(layers)].every(key =>
          Array.isArray(d[key]) && d[key].every(p => Number.isInteger(p?.start) && Number.isInteger(p.end) &&
            p.start >= 0 && p.start < p.end && p.end <= 1440 && Number.isInteger(p.minutes))));
    report = valid ? data : null;
    display();
  }

  const span = minutes => minutes < 60 ? minutes + ' мин'
    : Math.floor(minutes / 60) + ' ч' + (minutes % 60 ? ' ' + minutes % 60 + ' мин' : '');
  const clock = n => n === 1440 ? '24:00' : asTime(n);
  const range = interval => clock(interval.start) + '–' + clock(interval.end);
  const startTime = (date, minutes) => parseLocal(date).setMinutes(minutes);
  const reason = (day, now) => day.reason || (Date.parse(day.freshUntilUtc) > now ? '' : 'stale');
  const missing = r => r && r !== 'stale';
  // Сервер отсекает пропущенные и повторяющиеся часы. До нового снимка
  // начало допустимо сдвигать только внутри того же однозначного интервала.
  function remaining(day, slot, now) {
    if (report.masked || missing(reason(day, now))) return null;
    const elapsed = now - startTime(day.date, slot.start);
    const shift = Math.max(0, Math.ceil(elapsed / 900000)) * 15;
    const start = slot.start + shift;
    const minutes = Math.min(slot.minutes - shift, slot.end - start);
    if (minutes < minimum || !timeSearch.validTimes(parseLocal(day.date), start, slot.end)) return null;
    return { start, end: slot.end, minutes, origin: slot.start };
  }

  function heading() {
    const a = parseLocal(dates[0]), b = parseLocal(dates[6]);
    const year = d => `<span>${d.getFullYear()} г.</span>`;
    const start = a.getMonth() === b.getMonth() ? a.getDate() + '–' :
      a.getDate() + ' ' + MONTHS[a.getMonth()] + (a.getFullYear() === b.getFullYear() ? '' : ' ' + year(a)) + ' — ';
    return `<header class="week-head drag">
      <h2>${start}${b.getDate()} ${MONTHS[b.getMonth()]} ${year(b)}</h2>
      <span class="week-number">Неделя ${isoWeek(a)}</span>
      <div class="insp-nav">
        <button class="circ" id="week-prev" aria-label="Предыдущая неделя">‹</button>
        <button class="pill" id="week-today">Сегодня</button>
        <button class="circ" id="week-next" aria-label="Следующая неделя">›</button>
      </div>
    </header>`;
  }

  function warning(text) {
    return `<div class="week-warning" role="status">${text}
      <button id="week-refresh">Обновить</button></div>`;
  }

  function summary(days) {
    const s = report.summary;
    const uncertain = days.filter(d => missing(d.reason)).length;
    const stale = days.filter(d => d.reason === 'stale').length;
    const messages = [];
    if (uncertain) messages.push('Сводка неполная. Проверено дней — ' + (7 - uncertain) + ' из 7.');
    if (stale) messages.push('Данные устарели. Обнови календари.');
    const allMissing = uncertain === 7 && !s.busyMinutes;
    const stat = (name, value, kind = '') => `<div class="week-stat ${kind}"><span>${name}</span>
      <b>${allMissing ? '—' : esc(value)}</b></div>`;
    let stats = stat('Занято', span(s.busyMinutes));
    if (!report.masked) {
      const count = days.reduce((n, d) => n + d.slots.length, 0);
      stats += stat('Встречи', s.meetingCount) +
        stat('Пересечения', span(s.conflictMinutes), s.conflictMinutes ? 'week-conflict' : '') +
        stat('Вне графика', span(s.outsideMinutes)) + stat('Свободные окна', count) +
        `<div class="week-filter"><span>Окна от</span>
          <div class="segmented" role="group" aria-label="Минимальная длина свободного окна">
            ${[60, 90].map(n => `<button id="week-min-${n}" data-minimum="${n}" aria-pressed="${minimum === n}"
              class="${minimum === n ? 'on' : ''}">${n} мин</button>`).join('')}
          </div></div>`;
    } else stats += '<span class="week-private">Только занятость</span>';
    return `<div class="week-stats" aria-label="Итого за неделю">${stats}</div>` +
      (messages.length ? warning(messages.join(' ')) : '');
  }

  function dateHeader(day, i) {
    const date = parseLocal(day.date);
    const active = day.date === selected;
    const status = reasonNames[day.reason] || '';
    const known = day.busyMinutes || !missing(day.reason);
    const hours = known ? span(day.busyMinutes) : '—';
    const details = [longDate(date), 'Занято ' + hours];
    if (!report.masked && known) details.push('Встречи — ' + day.meetingCount,
      'Свободные окна — ' + day.slots.length, 'Пересечения — ' + span(day.conflictMinutes),
      'Вне графика — ' + span(day.outsideMinutes));
    if (day.dayMinutes !== 1440) details.push('Длительность дня — ' + span(day.dayMinutes));
    if (status) details.push(status);
    const tip = esc(details.join('\n'));
    return `<button class="week-date${active ? ' picked' : ''}" id="week-day-${i}"
      data-date="${day.date}" title="${tip}" aria-label="Открыть день. ${tip}"
      ${sameDay(new Date(), date) ? 'aria-current="date"' : ''}>
      <span>${WD_SHORT[i]} <b>${date.getDate()}</b></span>
      <strong>${esc(hours)}</strong>
      ${status ? `<small class="week-issue">${status}</small>` : report.masked ? '' :
        `<small>${esc(amount(day.meetingCount, 'встреча', 'встречи', 'встреч'))} · ${amount(day.slots.length, 'окно', 'окна', 'окон')}</small>`}
    </button>`;
  }

  // Общая шкала включает ночные встречи. Высота сетки дня не меняется.
  function scale(days) {
    let low = 480, high = 1200;
    for (const day of days) {
      for (const part of report.masked ? day.busy : [...day.busy, ...day.work]) {
        low = Math.min(low, part.start);
        high = Math.max(high, part.end);
      }
    }
    const start = Math.floor(low / 60), end = Math.ceil(high / 60);
    const hours = end - start;
    const ticks = Array.from({ length: hours + 1 }, (_, i) =>
      `<span style="top:${i * 100 / hours}%">${pad(start + i)}:00</span>`).join('');
    const position = part => `top:${(part.start - start * 60) * 100 / (hours * 60)}%;` +
      `height:${(part.end - part.start) * 100 / (hours * 60)}%`;
    return { hours, ticks, position };
  }

  function column(day, position) {
    const blocks = (key, name, rows = day[key]) => rows.map(p =>
      `<i class="week-block wk-${key}" style="${position(p)}" title="${name} · ${range(p)} · ${span(p.minutes)}"></i>`
    ).join('');
    let body;
    if (report.masked) body = blocks('busy', 'Занято');
    else {
      body = blocks('work', 'Рабочее время') +
        Object.entries(layers).filter(([key]) => key !== 'free').map(([key, name]) =>
          blocks(key, name)).join('');
      if (day.reason) body += blocks('old', 'Данные устарели', day.slots);
      else body += day.slots.map(p => {
        const title = `Свободно ${range(p)} · ${span(p.minutes)}`;
        return `<button class="week-slot" id="week-slot-${day.date}-${p.origin}"
          style="${position(p)}" data-start="${p.origin}" title="${title}. Создать встречу"
          aria-label="Создать встречу. ${longDate(parseLocal(day.date))}. ${title}">
          <span aria-hidden="true">+</span>${range(p)}</button>`;
      }).join('');
    }
    return `<div class="week-column${day.reason ? ' uncertain' : ''}${missing(day.reason) ? ' missing' : ''}"
      data-date="${day.date}">${body}</div>`;
  }

  function chart(days) {
    const { hours, ticks, position } = scale(days);
    const legend = report.masked ? { busy: 'Занято' } : layers;
    const sources = ['exchange', 'iCloud'];
    const hints = { dense: 'От трёх встреч с паузами короче 10 минут',
      conflicts: 'Пересечения Exchange с iCloud', outside: 'Встречи вне рабочего времени',
      free: 'Окна от ' + minimum + ' мин в профиле «Работа» с учётом всех календарей' };
    return `<div class="week-chart" style="--week-hours:${hours}">
      <div class="week-dates"><span></span>${days.map(dateHeader).join('')}</div>
      <div class="week-timeline">
        <div class="week-ticks" aria-hidden="true">${ticks}</div>
        ${days.map(d => column(d, position)).join('')}
      </div></div>
      <footer class="week-legend">${Object.entries(legend).filter(([key]) =>
        !sources.includes(key) || days.some(d => d[key].length)).map(([key, text]) =>
        `<span title="${hints[key] || text}"><i class="wk-${key}"></i>${text}</span>`).join('')}</footer>`;
  }

  function content() {
    if (!report) return pending ? '<div class="week-loading" role="status">Загружаю неделю…</div>'
      : warning('Не удалось получить сводку за неделю.');
    const now = Date.now();
    let next = Infinity;
    const days = report.days.map(d => {
      const until = Date.parse(d.freshUntilUtc);
      if (until > now) next = Math.min(next, until);
      const slots = d.free.map(s => remaining(d, s, now)).filter(Boolean);
      for (const s of slots) next = Math.min(next, startTime(d.date, s.start) + 1);
      return { ...d, reason: reason(d, now), slots };
    });
    if (Number.isFinite(next)) timer = setTimeout(display, Math.min(next - now, 2147483647));
    return summary(days) + chart(days);
  }

  function display() {
    clearTimeout(timer);
    if (!selected || mode !== privacyUi.mode) return;
    const focused = root.contains(document.activeElement) ? document.activeElement : null;
    const date = focused?.closest('[data-date]')?.dataset.date;
    const top = root.scrollTop, left = root.scrollLeft;
    root.innerHTML = heading() + content();
    if (focused) ($(focused.id) || $('week-day-' + dates.indexOf(date)) || $('week-today'))
      .focus({ preventScroll: true });
    root.scrollTop = top;
    root.scrollLeft = left;
  }

  function click(e) {
    const target = e.target.closest('button, .week-column');
    if (!target || mode !== privacyUi.mode) return;
    if (target.id === 'week-prev') return actions.shift(-7);
    if (target.id === 'week-next') return actions.shift(7);
    if (target.id === 'week-today') return actions.today();
    if (target.id === 'week-refresh') return actions.refresh();
    if (!report) return;
    if (target.dataset.minimum) {
      minimum = Number(target.dataset.minimum);
      return display();
    }
    const date = target.closest('[data-date]')?.dataset.date;
    const day = report.days.find(d => d.date === date);
    if (!day) return;
    if (!target.matches('.week-slot')) return actions.openDay(date);
    // Проверяем повторно, даже если окно было свёрнуто и таймер не сработал.
    const now = Date.now();
    const source = day.free.find(s => s.start === Number(target.dataset.start));
    const slot = source && remaining(day, source, now);
    if (pending || privacyUi.active || reason(day, now) || !slot) return display();
    const { before, after, duration } = report;
    const end = Math.min(slot.end, slot.start + Math.min(duration, slot.minutes));
    if (!timeSearch.validTimes(parseLocal(date), slot.start, end)) return display();
    actions.chooseSlot({ date, start: slot.start, end, options: { before, after, excludedCalendarIds: [] } });
  }

  return { mount, render, receive, reset };
})();
