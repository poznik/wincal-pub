'use strict';

// Окно получает готовую историю. Короткий срез событий для сетки здесь
// не используется ни для обнаружения отмен, ни для поиска совпадений.
const changesUi = (() => {
  const hour = 3600000;
  const periods = [['morning', 'С утра'], ['hour', 'За час'], ['today', 'Сегодня'],
    ['away', 'За время отсутствия'], ['week', 'За 7 дней']];
  const types = {
    conflict: ['Пересечение', 'M4 5h7v7H4z M9 9h7v7H9z'],
    cancelled: ['Отменено', 'M5 5l10 10M5 15 15 5'],
    missing: ['Больше нет в календаре', 'M4 10h12'],
    added: ['Новая встреча', 'M10 4v12M4 10h12'],
    moved: ['Перенесено', 'M4 15 15 4M5 4h10v10'],
    duration: ['Длительность изменена', 'M10 6v4l3 2M18 10a8 8 0 1 1-16 0 8 8 0 0 1 16 0'],
    subject: ['Название изменено', 'M4 16h3L17 6l-3-3L4 13zM12 5l3 3'],
    location: ['Место изменено', 'M10 18s6-6 6-10a6 6 0 1 0-12 0c0 4 6 10 6 10zM12 8a2 2 0 1 1-4 0 2 2 0 0 1 4 0'],
  };
  let view = null, period = 'morning', unseenOnly = false, focus, rows = [], pending = false;
  const count = () => view?.entries.filter(e => !e.seen).length ?? 0;
  const stamp = d => `${pad(d.getHours())}:${pad(d.getMinutes())}`;
  function date(d) {
    return d.getDate() + ' ' + MONTHS[d.getMonth()] +
      (d.getFullYear() === new Date().getFullYear() ? '' : ' ' + d.getFullYear());
  }
  function when(item) {
    const a = new Date(item.startLocal), b = new Date(item.endLocal);
    if (item.allDay) return date(a) + ' · Весь день';
    return date(a) + ', ' + stamp(a) + ' — ' + (sameDay(a, b) ? '' : date(b) + ', ') + stamp(b);
  }
  function boundary(now) {
    const day = startOfDay(now);
    const morning = new Date(day);
    morning.setHours(9);
    const away = Date.parse(view?.awayUtc);
    return { morning: now < morning ? +day : +morning, today: +day, hour: +now - hour,
      week: +now - 168 * hour, away: Number.isFinite(away) ? away : Infinity }[period];
  }

  function button(open, disabled) {
    const el = $('open-changes');
    const hidden = privacyUi.active;
    const unread = hidden ? 0 : count();
    el.hidden = hidden;
    el.disabled = disabled || hidden;
    el.setAttribute('aria-pressed', String(open && !hidden));
    el.title = hidden ? '' : unread ? 'Расписание изменилось · ' + unread : 'Изменения расписания';
    el.setAttribute('aria-label', el.title);
    $('changes-count').textContent = unread ? String(unread) : '';
  }

  function receive(payload) {
    if (privacyUi.active || !payload || !Array.isArray(payload.entries)) return;
    if (view && payload.session !== view.session) reset();
    pending = false;
    view = payload;
  }

  // У скрытой встречи не показываем даже прежнее название, место и переход.
  function masked(item) {
    return item && (item.private || settings.hidden.includes(item.calendarId));
  }
  function title(item) {
    return masked(item) ? 'Занято' : esc(item.subject || 'Без темы');
  }
  function calendar(item) {
    if (masked(item)) return 'Занято';
    const cal = calendars.find(c => c.id === item.calendarId);
    return cal ? esc(cal.name) : 'Календарь';
  }
  function itemRow(item, index, related, previous) {
    const link = item.id && !masked(item) && (related || rows[index].after);
    const tag = link ? 'button' : 'div';
    const action = link ? ` data-change-open="${index}" data-related="${related}"` : '';
    return `<${tag} class="change-item"${action}><strong>${title(item)}</strong>
      <span>${previous ? `<s>${when(previous)}</s><br>` : ''}${when(item)}</span>
      ${link ? '<i aria-hidden="true">›</i>' : ''}</${tag}>`;
  }
  function card(row, index) {
    const { before, after, related, kinds } = row;
    const kind = Object.keys(types).find(k => kinds.includes(k)) ?? 'subject';
    const [label, path] = types[kind];
    const current = after ?? before;
    const compare = before && after && !masked(before) && !masked(after);
    const was = compare && (kinds.includes('moved') || kinds.includes('duration')) ? before : null;
    const oldName = compare && kinds.includes('subject') ?
      `<div class="change-extra">Раньше · ${title(before)}</div>` : '';
    const place = compare && kinds.includes('location') ?
      `<div class="change-extra">Место · ${esc(before.location || 'Не указано')} → ${esc(after.location || 'Не указано')}</div>` : '';
    const group = calendar(current);
    const other = related && calendar(related);
    return `<article class="card change-card ${kind}" data-seen="${row.seen}">
      <div class="change-head">
        <svg width="17" height="17" viewBox="0 0 20 20" fill="none" stroke="currentColor"
          stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="${path}"/></svg>
        <span>${label}${related ? ' · ' + row.overlapMinutes + ' мин' : ''}</span>
        <time>${stamp(new Date(row.detectedUtc))}</time>
        ${row.seen ? '' : '<i aria-label="Не просмотрено"></i>'}
      </div>
      ${itemRow(current, index, false, was)}${related ? itemRow(related, index, true) : ''}
      ${oldName}${place}
      <footer>${group}${other && other !== group ? ' · ' + other : ''}${row.mine ? ' · Ваше действие' : ''}</footer>
    </article>`;
  }

  function markup() {
    const now = new Date();
    const since = boundary(now);
    const base = Date.parse(view?.baselineUtc);
    const start = new Date(Math.max(since, Number.isFinite(base) ? base : 0));
    const filters = periods.map(([key, text]) =>
      `<button data-period="${key}" aria-pressed="${period === key}">${text}</button>`).join('');
    const available = view?.entries.filter(e => Date.parse(e.detectedUtc) >= since) ?? [];
    rows = available.filter(e => !unseenOnly || !e.seen);
    const unseen = available.filter(e => !e.seen).length;
    const hidden = count() - unseen;
    const range = !Number.isFinite(since) ? 'Ещё не было длительного перерыва'
      : 'С ' + (sameDay(start, now) ? '' : date(start) + ', ') + stamp(start);
    let list = '', group = '';
    for (const [index, row] of rows.entries()) {
      const d = new Date(row.detectedUtc);
      const heading = sameDay(d, now) ? 'Сегодня' : date(d);
      if (group !== heading) list += `<h3>${group = heading}</h3>`;
      list += card(row, index);
    }
    const empty = !view ? 'Загружаю историю…' : view.unavailable ? 'История изменений недоступна.' :
      !view.baselineUtc ? 'Жду успешной синхронизации календарей.' : unseenOnly ?
      'Нет непросмотренных изменений.' : 'За этот период изменений нет.';
    return `<section class="card change-controls">
      <div class="change-periods" role="group" aria-label="Период изменений">${filters}</div>
      <div class="change-summary"><span>${range}</span><button id="changes-unseen"
        aria-pressed="${unseenOnly}">Новые · ${unseen}</button></div>
      ${unseen ? `<button id="changes-seen" ${pending ? 'disabled' : ''}>Отметить просмотренными · ${unseen}</button>` : ''}
      ${hidden > 0 ? `<button class="change-more" data-period="week">За пределами периода ещё ${hidden} ›</button>` : ''}
      </section>
      ${view?.partial ? '<p class="plan-warning">Часть календарей не обновилась. В ленте только подтверждённые изменения.</p>' : ''}
      ${view?.storageWarning ? '<p class="plan-warning">Не удалось сохранить историю на компьютере.</p>' : ''}
      ${list || `<div class="card change-empty">${empty}</div>`}
      <div class="plan-muted change-note">Время обнаружения · История за 7 дней на этом компьютере</div>`;
  }

  function display(root) {
    if (privacyUi.active) { root.replaceChildren(); return; }
    const html = markup();
    if (root._changesHtml === html) return;
    const active = root.contains(document.activeElement) ? document.activeElement : null;
    const restore = active?.id ? '#' + active.id :
      active?.dataset.period ? `[data-period="${active.dataset.period}"]` : null;
    root._changesHtml = html;
    root.innerHTML = html;
    if (restore) root.querySelector(restore)?.focus({ preventScroll: true });
    root.onclick = e => {
      const b = e.target.closest('button');
      if (!b || b.disabled || privacyUi.active) return;
      if (b.dataset.period) period = b.dataset.period;
      else if (b.id === 'changes-unseen') unseenOnly = !unseenOnly;
      else if (b.id === 'changes-seen') {
        if (!view || pending) return;
        pending = true;
        send('markChangesSeen', { session: view.session, ids: rows.filter(r => !r.seen).map(r => r.id) });
      } else if (b.hasAttribute('data-change-open')) {
        const row = rows[Number(b.dataset.changeOpen)];
        const item = b.dataset.related === 'true' ? row?.related : row?.after;
        if (item?.id && !masked(item)) focus({ ...item, startLocal: item.currentStartLocal || item.startLocal });
        return;
      }
      display(root);
    };
  }
  function reset() {
    view = null;
    period = 'morning';
    unseenOnly = pending = false;
    rows = [];
    const root = $('changes-list');
    if (root) { root.replaceChildren(); root._changesHtml = null; }
    $('changes-count').textContent = '';
    $('open-changes').title = '';
    $('open-changes').removeAttribute('aria-label');
  }
  function mount(open, jump) {
    focus = jump;
    $('open-changes').addEventListener('click', open);
  }
  return { mount, receive, display, button, reset };
})();
