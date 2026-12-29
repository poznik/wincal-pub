'use strict';

// Расширенный поиск работает со снимком занятости. В WebView для него
// не передаются ни участники, ни содержимое календарных записей.
const timeSearch = (() => {
  const MINUTE = 60000, GRID = 15, PAGE = 3;
  const profiles = { work: 'Работа', personal: 'Личное', evening: 'Вечер' };
  const periods = { today: 'Сегодня', tomorrow: 'Завтра', week: '7 дней', custom: 'Свой' };
  const preferences = { earliest: 'Без предпочтений', morning: 'Утро · до 12', afternoon: 'День · 12–18', evening: 'Вечер · после 18' };
  const lengths = [15, 30, 45, 60, 90];

  const addDays = (date, count) => new Date(date.getFullYear(), date.getMonth(), date.getDate() + count);
  const local = (day, minute) => new Date(day.getFullYear(), day.getMonth(), day.getDate(), 0, minute);
  const integer = (n, min, max) => Number.isInteger(n) && n >= min && n <= max;
  const eligible = (n, min, max, fallback) => integer(n, min, max) ? n : fallback;

  function profile(key, value = {}) {
    const work = key === 'work', evening = key === 'evening';
    const days = Array.isArray(value.days) ? value.days.filter(d => integer(d, 1, 7)) : [];
    const start = eligible(value.start, 0, 1439, (work ? 9 : evening ? 18 : 10) * 60);
    const lunchStart = eligible(value.lunchStart, 0, 1439, 780);
    return {
      start, end: eligible(value.end, start + 1, 1440, Math.max(start + 1, (work ? 18 : evening ? 22 : 20) * 60)),
      days: days.length ? [...new Set(days)] : work ? [1, 2, 3, 4, 5] : [1, 2, 3, 4, 5, 6, 7],
      duration: eligible(value.duration, 5, 720, 30),
      before: eligible(value.before, 0, 180, 0), after: eligible(value.after, 0, 180, 0),
      preference: Object.hasOwn(preferences, value.preference) ? value.preference : 'earliest',
      lunch: value.lunch === true, lunchStart,
      lunchEnd: eligible(value.lunchEnd, lunchStart + 1, 1440, Math.max(lunchStart + 1, 840)),
      excludedCalendarIds: Array.isArray(value.excludedCalendarIds)
        ? [...new Set(value.excludedCalendarIds.filter(id => typeof id === 'string'))] : [],
    };
  }

  function options() {
    const saved = settings.timeSearch;
    return {
      profile: Object.hasOwn(profiles, saved?.profile) ? saved.profile : 'work',
      profiles: Object.fromEntries(Object.keys(profiles).map(key => [key, profile(key, saved?.profiles?.[key] ?? {})])),
    };
  }

  // Дни в местном времени бывают короче и длиннее 24 часов. Проверяем
  // обратное преобразование, в том числе второе вхождение осеннего часа.
  function unambiguous(day, minutes, date, repeat) {
    if (minutesOf(date) !== minutes % 1440 || !sameDay(date, addDays(day, Math.floor(minutes / 1440)))) return false;
    if (repeat <= 0) return true;
    const second = new Date(+date + repeat);
    return !sameDay(date, second) || minutesOf(second) !== minutesOf(date);
  }

  function validTimes(day, start, end) {
    const a = local(day, start), b = local(day, end);
    const repeat = addDays(day, 1) - day - 1440 * MINUTE;
    return b - a === (end - start) * MINUTE && unambiguous(day, start, a, repeat) &&
      unambiguous(day, end, b, repeat);
  }

  // Условие отсутствия конфликта для встречи с запасами
  // [начало − до, конец + после) равносильно проверке самой встречи
  // против [начало занятости − после, конец занятости + до).
  function blocked(intervals, p) {
    const excluded = new Set(p.excludedCalendarIds);
    const merged = [];
    for (const interval of intervals) {
      if (excluded.has(interval.calendarId)) continue;
      const start = interval.start - p.after * MINUTE;
      const end = interval.end + p.before * MINUTE;
      const last = merged.at(-1);
      if (last && last.end >= start) last.end = Math.max(last.end, end);
      else merged.push({ start, end });
    }
    return merged;
  }

  function rank(range, data, p, now) {
    const busy = blocked(data.intervals, p);
    const firstGrid = Math.ceil(now / (GRID * MINUTE)) * GRID * MINUTE;
    const lower = Math.max(firstGrid, data.coveredFrom + p.before * MINUTE);
    const upper = data.coveredTo - p.after * MINUTE;
    const choices = [];
    const lastDay = parseLocal(range.to);
    let cursor = 0;
    let activeDays = 0;
    for (let day = parseLocal(range.from); day <= lastDay; day = addDays(day, 1)) {
      if (!p.days.includes(day.getDay() || 7)) continue;
      activeDays++;
      const repeat = addDays(day, 1) - day - 1440 * MINUTE;
      const start = Math.max(lower, +local(day, p.start));
      const end = Math.min(upper, +local(day, p.end));
      const lunch = p.lunch && { start: +local(day, p.lunchStart), end: +local(day, p.lunchEnd) };
      for (let t = Math.ceil(p.start / GRID) * GRID; t + p.duration <= p.end; t += GRID) {
        const a = local(day, t), b = local(day, t + p.duration);
        if (a < start || b > end || b - a !== p.duration * MINUTE ||
            !unambiguous(day, t, a, repeat) || !unambiguous(day, t + p.duration, b, repeat)) continue;
        while (cursor < busy.length && busy[cursor].end <= a) cursor++;
        const prev = busy[cursor - 1], next = busy[cursor];
        if (next && next.start < b) continue;
        if (lunch && a < lunch.end && b > lunch.start) continue;

        // Сначала желаемая часть дня. Затем сохраняем непрерывный блок
        // хотя бы на полтора часа и ставим встречу ближе к краю свободного окна.
        const left = a - Math.max(start, prev?.end ?? start, lunch && a >= lunch.end ? lunch.end : start);
        const right = Math.min(end, next?.start ?? end, lunch && b <= lunch.start ? lunch.start : end) - b;
        const part = t < 720 ? 'morning' : t < 1080 ? 'afternoon' : 'evening';
        const long = 90 * MINUTE;
        choices.push({
          date: isoLocal(day), start: t, end: t + p.duration, at: +a,
          preferred: p.preference === 'earliest' || p.preference === part,
          split: left + right + p.duration * MINUTE >= long && Math.max(left, right) < long,
          fragment: Math.min(left, right),
        });
      }
    }

    choices.sort((a, b) => b.preferred - a.preferred || a.split - b.split ||
      a.fragment - b.fragment || a.at - b.at);
    // Варианты с разницей в один шаг не должны вытеснять непересекающиеся часы.
    const taken = new Set();
    const items = choices.filter(c => {
      for (let t = c.start; t < c.end; t += GRID)
        if (taken.has(c.date + '/' + t)) return false;
      for (let t = c.start; t < c.end; t += GRID) taken.add(c.date + '/' + t);
      return true;
    });
    return { items, activeDays };
  }

  const caption = (c, alwaysYear = false) => {
    const date = parseLocal(c.date);
    const year = !alwaysYear && date.getFullYear() === new Date().getFullYear() ? '' : ' ' + date.getFullYear();
    return `${WD_SHORT[(date.getDay() + 6) % 7]}, ${date.getDate()} ${MONTHS[date.getMonth()]}${year}`;
  };
  const times = c => `${asTime(c.start)} — ${c.end === 1440 ? '24:00' : asTime(c.end)}`;
  function utcOffset(c) {
    const n = -new Date(c.at).getTimezoneOffset();
    return `UTC${n < 0 ? '−' : '+'}${pad(Math.floor(Math.abs(n) / 60))}:${pad(Math.abs(n) % 60)}`;
  }

  let host = null, model, period, custom, pickup, more, refreshing;
  let request, data, expiry, settingsKey, calendarKey, lastResults, rendered;
  const selected = () => model.profiles[model.profile];

  function range() {
    const today = startOfDay(new Date());
    const from = period === 'tomorrow' ? addDays(today, 1) : today;
    return period === 'custom' ? custom :
      { from: isoLocal(from), to: isoLocal(period === 'week' ? addDays(from, 6) : from) };
  }

  function errorForRange({ from, to }) {
    if (!from || !to || !/^\d{4}-\d\d-\d\d$/.test(from) || !/^\d{4}-\d\d-\d\d$/.test(to))
      return 'Укажи обе даты.';
    if (from < isoLocal(new Date())) return 'Начни поиск не раньше сегодняшнего дня.';
    if (from > to) return 'Дата окончания раньше начала.';
    if (daysBetween(parseLocal(to), parseLocal(from)) >= 90) return 'Выбери не более 90 дней, включая последний.';
    return '';
  }

  function errorForProfile(p) {
    if (!integer(p.duration, 5, 720)) return 'Укажи длительность от 5 до 720 минут.';
    if (!p.days.length) return 'Выбери хотя бы один день недели.';
    if (!integer(p.start, 0, 1439) || !integer(p.end, p.start + 1, 1440)) return 'Проверь часы поиска.';
    if (!integer(p.before, 0, 180) || !integer(p.after, 0, 180)) return 'Выбери запасы от 0 до 180 минут.';
    if (p.lunch && (!integer(p.lunchStart, 0, 1439) || !integer(p.lunchEnd, p.lunchStart + 1, 1440)))
      return 'Проверь время обеда.';
    if (calendars.length && calendars.every(c => p.excludedCalendarIds.includes(c.id)))
      return 'Оставь хотя бы один календарь для проверки.';
    return '';
  }

  function buttons(map, attr, label) {
    return `<div class="ts-switch" role="group" aria-label="${label}">${Object.entries(map).map(([v, text]) =>
      `<button type="button" data-${attr}="${v}">${text}</button>`).join('')}</div>`;
  }

  function markup() {
    return `<div class="card ts-params">
      ${buttons(profiles, 'profile', 'Профиль поиска')}
      <div class="ts-head"><h3>Период</h3><span class="plan-muted" id="ts-period-label"></span></div>
      ${buttons(periods, 'period', 'Период поиска')}
      <div id="ts-dates" class="ts-pair" hidden>
        <label>С<input type="date" id="ts-from"></label>
        <label>По включительно<input type="date" id="ts-to"></label>
      </div>
      <h3>Длительность, мин</h3>
      ${buttons({ ...Object.fromEntries(lengths.map(n => [n, n])), custom: 'Своя' }, 'duration', 'Длительность в минутах')}
      <label id="ts-own" class="ts-check" hidden>От 5 до 720 минут
        <input type="number" id="ts-duration" min="5" max="720" step="1" required></label>
      <label class="ts-check">Когда удобнее<select id="ts-preference">
        ${Object.entries(preferences).map(([v, text]) => `<option value="${v}">${text}</option>`).join('')}
      </select></label>
      <details id="ts-hours">
        <summary>Часы и запасы <span id="ts-hours-label"></span><small id="ts-limits" class="plan-muted"></small></summary>
        ${buttons(Object.fromEntries(WD_SHORT.map((d, i) => [i + 1, d])), 'weekday', 'Дни недели')}
        <div class="ts-pair">
          <label>Начало дня<input id="ts-start" type="time" required></label>
          <label>Конец дня<input id="ts-end" type="time" required></label>
        </div>
        <div class="ts-pair">
          <label>Запас до, мин<input id="ts-before" type="number" min="0" max="180" required></label>
          <label>После, мин<input id="ts-after" type="number" min="0" max="180" required></label>
        </div>
        <label class="ts-check"><input id="ts-lunch" type="checkbox">Оставить время на обед</label>
        <div class="ts-pair" id="ts-lunch-hours" hidden>
          <label>Начало обеда<input id="ts-lunchStart" type="time"></label>
          <label>Конец обеда<input id="ts-lunchEnd" type="time"></label>
        </div>
      </details>
      <details id="ts-scope">
        <summary>Календари <span id="ts-scope-label"></span></summary>
        <div id="ts-calendars"></div>
        <p>Скрытые календари тоже учитываются, пока ты не снимешь отметку.</p>
      </details>
      <div class="plan-warning" role="status" id="ts-excluded" hidden></div>
    </div>
    <div id="ts-results" class="card free-card" aria-live="polite"></div>`;
  }

  function showCalendars() {
    const key = JSON.stringify(calendars.map(c => [c.id, c.name, c.group, settings.hidden.includes(c.id)]));
    if (key !== calendarKey) {
      calendarKey = key;
      const groups = [...new Set(calendars.map(c => c.group))];
      $('ts-calendars').innerHTML = groups.map(group =>
        `<label class="ts-check ts-group"><input type="checkbox" data-group="${esc(group)}">${esc(group)}</label>` +
        calendars.filter(c => c.group === group).map(c =>
          `<label class="ts-check ts-cal"><input type="checkbox" data-calendar="${esc(c.id)}">
            <span>${esc(c.name)}${settings.hidden.includes(c.id) ? ' · скрыт' : ''}</span></label>`).join('')).join('');
    }
    const excluded = new Set(selected().excludedCalendarIds);
    for (const box of host.querySelectorAll('[data-calendar]')) box.checked = !excluded.has(box.dataset.calendar);
    for (const box of host.querySelectorAll('[data-group]')) {
      const group = calendars.filter(c => c.group === box.dataset.group);
      const count = group.filter(c => excluded.has(c.id)).length;
      box.checked = count === 0;
      box.indeterminate = count > 0 && count < group.length;
    }
    const off = calendars.filter(c => excluded.has(c.id)).length;
    $('ts-scope-label').textContent = off ? `${calendars.length - off} из ${calendars.length}` : 'Все, включая скрытые';
    $('ts-excluded').hidden = !off;
    $('ts-excluded').textContent = off ? `Исключено календарей — ${off}. Возможно пересечение с их событиями.` : '';
  }

  function switches() {
    const p = selected();
    for (const [attr, value] of [['period', period], ['profile', model.profile],
      ['duration', $('ts-own').hidden ? p.duration : 'custom']])
      for (const button of host.querySelectorAll(`[data-${attr}]`))
        button.setAttribute('aria-pressed', String(button.dataset[attr] === String(value)));
    for (const button of host.querySelectorAll('[data-weekday]'))
      button.setAttribute('aria-pressed', String(p.days.includes(Number(button.dataset.weekday))));
    $('ts-dates').hidden = period !== 'custom';
    $('ts-lunch-hours').hidden = !p.lunch;
    $('ts-hours-label').textContent = p.start == null || p.end == null ? '' :
      `${asTime(p.start)} — ${p.end === 1440 ? '24:00' : asTime(p.end)}`;
    const details = [p.days.length === 7 ? 'Каждый день' : p.days.join() === '1,2,3,4,5' ? 'Пн–Пт' :
      p.days.map(d => WD_SHORT[d - 1]).join(', ')];
    if (p.before > 0) details.push(`до ${p.before} мин`);
    if (p.after > 0) details.push(`после ${p.after} мин`);
    if (p.lunch && p.lunchStart != null && p.lunchEnd != null)
      details.push(`обед ${asTime(p.lunchStart)}–${asTime(p.lunchEnd)}`);
    $('ts-limits').textContent = details.filter(Boolean).join(' · ');
  }

  function loadFields() {
    const p = selected();
    $('ts-own').hidden = lengths.includes(p.duration);
    for (const key of ['start', 'end', 'lunchStart', 'lunchEnd']) $('ts-' + key).value = asTime(p[key]);
    for (const key of ['duration', 'before', 'after', 'preference']) $('ts-' + key).value = p[key];
    $('ts-lunch').checked = p.lunch;
    switches();
    showCalendars();
  }

  function save() {
    if (errorForProfile(selected())) return;
    settings.timeSearch = structuredClone(model);
    settingsKey = JSON.stringify(settings.timeSearch);
    saveSettings();
  }

  function onChange(event) {
    const el = event.target;
    const p = selected();
    if (el.dataset.group || el.dataset.calendar) {
      const off = new Set(p.excludedCalendarIds);
      const matches = el.dataset.group ? calendars.filter(c => c.group === el.dataset.group).map(c => c.id)
        : [el.dataset.calendar];
      for (const id of matches) el.checked ? off.delete(id) : off.add(id);
      p.excludedCalendarIds = [...off];
      showCalendars();
    } else {
      const key = el.id.slice(3);
      if (key === 'from' || key === 'to') {
        custom[key] = el.value;
        more = PAGE;
        renderResults();
        return;
      }
      if (el.type === 'time') {
        const value = readTime(el.id);
        p[key] = value === 0 && (key === 'end' || key === 'lunchEnd') ? 1440 : value;
      } else if (el.type === 'number') p[key] = el.valueAsNumber;
      else if (key === 'preference') p.preference = el.value;
      else if (key === 'lunch') {
        p.lunch = el.checked;
        if (!p.lunch && !integer(p.lunchEnd, (p.lunchStart ?? 1440) + 1, 1440)) {
          p.lunchStart = 780;
          p.lunchEnd = 840;
          $('ts-lunchStart').value = '13:00';
          $('ts-lunchEnd').value = '14:00';
        }
      } else return;
      switches();
    }
    more = PAGE;
    if (event.type === 'change') save();
    renderResults();
  }

  function onClick(event) {
    const button = event.target.closest('button');
    if (!button || button.disabled || privacyUi.active) return;
    const { period: next, profile: key, duration, weekday, at } = button.dataset;
    const p = selected();
    if (next) {
      period = next;
      switches();
    } else if (key) {
      // Не переносим некорректный незавершённый ввод в другой профиль.
      if (errorForProfile(p)) model = options();
      model.profile = key;
      loadFields();
      save();
    } else if (duration) {
      $('ts-own').hidden = duration !== 'custom';
      if (duration === 'custom') {
        $('ts-duration').focus();
        $('ts-duration').select();
      } else {
        p.duration = Number(duration);
        $('ts-duration').value = p.duration;
        save();
      }
      switches();
    } else if (weekday) {
      const d = Number(weekday);
      p.days = p.days.includes(d) ? p.days.filter(n => n !== d) : [...p.days, d].sort();
      switches();
      save();
    } else if (at || button.id === 'ts-copy') {
      // Обработчик может попасть между минутным тиком и перерисовкой.
      // Устаревший вариант не открываем и не заменяем другим при копировании.
      if (!ready() || lastResults.some(c => c.at < Date.now())) { renderResults(); return; }
      if (button.id === 'ts-copy') { copy(lastResults); return; }
      const c = lastResults.find(c => c.at === Number(at));
      if (c) pickup({ ...c, options: { before: p.before, after: p.after,
        excludedCalendarIds: calendars.filter(x => p.excludedCalendarIds.includes(x.id)).map(x => x.id) } });
      return;
    } else if (button.id === 'ts-more') {
      const firstAdded = more;
      more += PAGE;
      renderResults();
      host.querySelectorAll('[data-at]')[firstAdded]?.focus();
      return;
    } else return;
    more = PAGE;
    renderResults();
  }

  async function copy(items) {
    const currentHost = host;
    const zone = Intl.DateTimeFormat().resolvedOptions().timeZone || 'Местное время';
    const text = [`Варианты времени · ${zone}`, ...items.map(c =>
      `${caption(c, true)}, ${times(c)} (${utcOffset(c)})`)].join('\n');
    try {
      await navigator.clipboard.writeText(text);
      if (host === currentHost) toast('Варианты скопированы');
    } catch {
      if (host === currentHost) toast('Не удалось скопировать. Проверь доступ к буферу обмена.');
    }
  }

  function invalidate() {
    clearTimeout(expiry);
    request = data = null;
    lastResults = [];
  }

  function receive(payload) {
    if (!host || !request || data || payload?.requestId !== request.requestId || privacyUi.active) return;
    if (payload.from && payload.from !== request.from || payload.to && payload.to !== request.to) return;
    data = { reason: payload.reason || 'partial' };
    if (payload.ok && Array.isArray(payload.intervals)) {
      const coveredFrom = Date.parse(payload.coveredFromUtc), coveredTo = Date.parse(payload.coveredToUtc);
      const until = Date.parse(payload.freshUntilUtc);
      const intervals = payload.intervals.map(i => ({
        start: Date.parse(i.startUtc), end: Date.parse(i.endUtc), calendarId: i.calendarId,
      }));
      if (coveredFrom < coveredTo && Number.isFinite(until) &&
          intervals.every(i => i.start < i.end && typeof i.calendarId === 'string')) {
        data = { coveredFrom, coveredTo, until, intervals: intervals.sort((a, b) => a.start - b.start) };
        if (until > Date.now()) expiry = setTimeout(renderResults, until - Date.now() + 1);
      }
    }
    renderResults();
  }

  function ready() {
    return host && !privacyUi.active && !refreshing && data?.until > Date.now() &&
      !syncSources.some(s => s.failed || s.authFailed) && !errorForRange(range()) && !errorForProfile(selected());
  }

  function results() {
    lastResults = [];
    const scope = range();
    const label = date => `${date.slice(8)}.${date.slice(5, 7)}`;
    $('ts-period-label').textContent = period === 'custom' ? '' : scope.from === scope.to ? label(scope.from) :
      `${label(scope.from)} — ${label(scope.to)}`;
    const p = selected();
    const invalid = errorForRange(scope) || errorForProfile(p);
    if (invalid) return `<div class="plan-warning">${invalid}</div>`;
    if (refreshing) return '<span class="plan-muted">Обновляю календари…</span>';
    if (!request || request.from !== scope.from || request.to !== scope.to) {
      invalidate();
      request = { ...scope, requestId: crypto.randomUUID() };
      send('requestBusy', request);
    }
    if (!data) return '<span class="plan-muted">Проверяю занятость…</span>';
    if (!ready()) {
      const auth = data.reason === 'auth' || syncSources.some(s => s.authFailed);
      const message = auth ? 'Проверь данные для входа в календарь.' : ({
        stale: 'Данные могли устареть. Обнови календари.',
        outside: 'Период загружен не полностью. Выбери другие даты или обнови календари.',
        partial: 'Нет полных данных по всем календарям.',
        loading: 'Календари ещё загружаются.',
      }[data.reason ?? 'stale'] || 'Не удалось проверить занятость.');
      return `<div class="plan-warning">${esc(message)}</div>
        <button class="plan-text" data-plan="${auth ? 'accounts' : 'refresh'}">${auth ? 'Открыть настройки' : 'Обновить календари'}</button>`;
    }
    if (!calendars.length) return '<div class="plan-muted">Нет доступных календарей для проверки.</div>';
    if (data.coveredFrom > +parseLocal(scope.from) || data.coveredTo < +addDays(parseLocal(scope.to), 1))
      return '<div class="plan-warning">Период загружен не полностью.</div><button class="plan-text" data-plan="refresh">Обновить календари</button>';
    // Прогресс REPORT и раскрытие следующих вариантов не меняют занятость.
    const now = Date.now();
    const key = JSON.stringify([p, Math.ceil(now / MINUTE)]);
    if (data.rankKey !== key) {
      data.ranked = rank(scope, data, p, now);
      data.rankKey = key;
    }
    const { items, activeDays } = data.ranked;
    if (!activeDays) return '<div class="plan-muted">В этот период нет выбранных дней недели. Измени дни в разделе «Часы и запасы».</div>';
    if (!items.length) return '<div class="plan-muted">Свободного времени по этим условиям нет. Измени часы или период.</div>';
    lastResults = items.slice(0, more);
    return `<div class="ts-head"><h3>Варианты</h3><button id="ts-copy">
      <svg width="15" height="15" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.3" aria-hidden="true">
        <rect x="5.5" y="5.5" width="8.5" height="9" rx="1.4"/><path d="M3.5 10.5H3A1.5 1.5 0 0 1 1.5 9V3A1.5 1.5 0 0 1 3 1.5h6A1.5 1.5 0 0 1 10.5 3v.5"/>
      </svg>Скопировать · ${lastResults.length}</button></div>
      ${lastResults.map(c => `<button class="ts-slot" data-at="${c.at}">
        <span>${caption(c)}</span><strong>${times(c)}</strong><span aria-hidden="true">+</span></button>`).join('')}
      ${items.length > more ? '<button class="plan-text" id="ts-more">Показать ещё</button>' : ''}
      <p class="plan-muted">Местное время · Календари участников не проверяются</p>`;
  }

  function renderResults() {
    if (!host || privacyUi.active) return;
    const html = results();
    if (rendered === html) return;
    rendered = html;
    $('ts-results').innerHTML = html;
  }

  function display(root, choose, updating) {
    if (host !== root) {
      reset();
      host = root;
      pickup = choose;
      model = options();
      settingsKey = JSON.stringify(settings.timeSearch);
      period = 'week';
      const first = shownDate() < startOfDay(new Date()) ? startOfDay(new Date()) : shownDate();
      custom = { from: isoLocal(first), to: isoLocal(addDays(first, 6)) };
      more = PAGE;
      host.innerHTML = markup();
      for (const id of ['from', 'to']) {
        const input = $('ts-' + id);
        input.value = custom[id];
        input.min = isoLocal(new Date());
      }
      loadFields();
      host.addEventListener('input', onChange);
      host.addEventListener('change', onChange);
      host.addEventListener('click', onClick);
    } else if (settingsKey !== JSON.stringify(settings.timeSearch)) {
      model = options();
      settingsKey = JSON.stringify(settings.timeSearch);
      loadFields();
    }
    refreshing = updating;
    showCalendars();
    renderResults();
  }

  function reset() {
    invalidate();
    host?.removeEventListener('input', onChange);
    host?.removeEventListener('change', onChange);
    host?.removeEventListener('click', onClick);
    host = model = custom = pickup = calendarKey = rendered = null;
  }

  return { display, receive, reset, invalidate, validTimes };
})();
