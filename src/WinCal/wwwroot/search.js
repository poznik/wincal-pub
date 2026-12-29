'use strict';
const searchUi = (() => {
  const box = document.getElementById('search-dialog');
  const input = document.getElementById('search-query');
  const list = document.getElementById('search-list');
  const hidden = document.getElementById('search-hidden');
  const more = document.getElementById('search-more');
  const batch = 40;
  let filter = 'all', limit = batch, pending = null, timer;
  let items = [], selected = -1;

  function cancel() {
    clearTimeout(timer);
    if (pending) send('cancelSearch', { requestId: pending });
    pending = null;
  }

  function clear() {
    items = [];
    selected = -1;
    list.replaceChildren();
    input.removeAttribute('aria-activedescendant');
    input.setAttribute('aria-expanded', 'false');
    $('search-count').textContent = $('search-empty').textContent = '';
    more.hidden = true;
  }

  function request(delay = 0, keep = false) {
    cancel();
    if (!box.open || privacyUi.active) return;
    if (!keep) {
      limit = batch;
      clear();
      $('search-empty').textContent = 'Ищу в загруженных встречах…';
    }
    $('search-clear').hidden = !input.value;
    more.disabled = true;
    const run = () => {
      pending = crypto.randomUUID();
      send('searchMeetings', { requestId: pending, query: input.value, filter, includeHidden: hidden.checked, limit });
    };
    if (delay) timer = setTimeout(run, delay);
    else run();
  }

  function close() {
    cancel();
    if (box.open) box.close();
    clear();
    $('search-range').removeAttribute('title');
    $('search-range').textContent = '';
  }

  function chooseFilter(value) {
    filter = value;
    for (const b of box.querySelectorAll('[data-filter]'))
      b.setAttribute('aria-pressed', String(b.dataset.filter === filter));
  }

  function reset() {
    close();
    input.value = '';
    hidden.checked = false;
    chooseFilter('all');
  }

  function open() {
    if (privacyUi.active) return;
    if (editing || moveDrag || dragging || draft || document.querySelector('.overlay.open, dialog[open]')) return;
    eventMenu.classList.remove('open');
    deleteTarget = null;
    if (win.classList.contains('show-calendars')) monitor.toggleCalendars(false);
    box.showModal();
    input.select();
    request();
  }

  function pick(index) {
    const item = items[index];
    if (!item || privacyUi.active || !box.open) return;
    close();
    planner.focus(item);
  }

  function highlight(index, scroll = false) {
    if (!items.length) return;
    if (selected !== -1) $('search-row-' + selected)?.setAttribute('aria-selected', 'false');
    selected = Math.max(0, Math.min(index, items.length - 1));
    const el = $('search-row-' + selected);
    el.setAttribute('aria-selected', 'true');
    input.setAttribute('aria-activedescendant', el.id);
    if (scroll) el.scrollIntoView({ block: 'nearest' });
  }

  function mount() {
    $('open-search').addEventListener('click', open);
    $('search-close').addEventListener('click', close);
    $('search-clear').addEventListener('click', () => { input.value = ''; input.focus(); request(); });
    box.addEventListener('cancel', e => { e.preventDefault(); close(); });
    box.addEventListener('click', e => {
      if (e.target === box) {
        const r = box.getBoundingClientRect();
        if (e.clientX < r.left || e.clientX > r.right || e.clientY < r.top || e.clientY > r.bottom) close();
      }
      if (e.target.dataset.filter) { chooseFilter(e.target.dataset.filter); input.focus(); request(); }
    });
    input.addEventListener('input', () => request(160));
    hidden.addEventListener('change', () => { input.focus(); request(); });
    more.addEventListener('click', () => { limit += batch; input.focus(); request(0, true); });
    list.addEventListener('click', e => {
      const row = e.target.closest('[role=option]');
      if (row) pick(Number(row.dataset.index));
    });
    document.addEventListener('keydown', e => {
      if (e.ctrlKey && !e.shiftKey && !e.altKey && e.code === 'KeyK' && !privacyUi.active) {
        if (!box.open && (e.target.closest('input,textarea,select,[contenteditable]') ||
            document.querySelector('.overlay.open, dialog[open]') || editing)) return;
        e.preventDefault();
        if (box.open) input.select();
        else open();
      }
    });
    box.addEventListener('keydown', e => {
      if (e.isComposing || e.ctrlKey || e.altKey || e.metaKey) return;
      e.stopPropagation();
      if (e.key === 'Escape') { e.preventDefault(); close(); }
      if (e.target !== input) return;
      if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
        e.preventDefault();
        highlight(selected + (e.key === 'ArrowUp' ? -1 : 1), true);
      } else if (e.key === 'Enter' && !e.repeat) { e.preventDefault(); pick(selected); }
    });
  }

  // Конец полного чтения не входит в интервал. Время важно, если
  // календарь загружен только до середины дня.
  function range({ fromLocal, toLocal }) {
    if (!fromLocal || !toLocal) return '';
    const format = d => d.toLocaleDateString('ru-RU', { day: 'numeric', month: 'short', year: 'numeric' });
    const start = new Date(fromLocal), end = new Date(toLocal);
    if (hhmm(start) === '00:00' && hhmm(end) === '00:00') {
      end.setDate(end.getDate() - 1);
      return format(start) + ' — ' + format(end);
    }
    return format(start) + ' ' + hhmm(start) + ' — до ' + format(end) + ' ' + hhmm(end);
  }

  function coverage(data) {
    const label = $('search-range');
    const period = range(data);
    label.textContent = (data.partial ? 'Данные неполные' : 'Загружено') + (period ? ' · ' + period : '');
    label.classList.toggle('partial', !!data.partial);
    label.title = (data.coverage || []).map(c =>
      [c.source, range(c), c.partial ? 'не всё загружено' : ''].filter(Boolean).join(' · ')).join('\n');
    if (!period && !data.partial) label.textContent = 'Поиск по загруженным встречам';
  }

  function element(tag, value, name) {
    const node = document.createElement(tag);
    node.textContent = value;
    if (name) node.className = name;
    return node;
  }

  function row(item, index, calendar) {
    const el = document.createElement('div');
    el.id = 'search-row-' + index;
    el.dataset.index = index;
    el.setAttribute('role', 'option');
    el.setAttribute('aria-selected', 'false');
    if (calendar?.color) el.style.setProperty('--search-color', calendar.color);
    const start = new Date(item.startLocal), end = new Date(item.endLocal);
    const title = element('strong', item.subject || 'Без названия');
    const time = element('span', item.allDay ? 'Весь день' : hhmm(start), 'search-time');
    if (!item.allDay) time.append(element('span', hhmm(end) + (sameDay(start, end) ? '' : ' +'+ daysBetween(end, start))));
    const main = document.createElement('div');
    const sub = [calendar?.name, item.organizer].filter(Boolean).join(' · ');
    main.append(title, element('span', sub));
    const tags = document.createElement('div');
    if (item.hidden) tags.append(element('span', 'Скрытый', 'search-badge'));
    const fields = (item.matchedFields || []).join(', ');
    tags.append(element('span', fields));
    el.title = [title.textContent, sub, fields].filter(Boolean).join('\n');
    el.append(time, main, tags);
    return el;
  }

  function receive(data) {
    if (!pending || data?.requestId !== pending || !box.open || privacyUi.active) return;
    pending = null;
    const oldIndex = selected, active = items[selected]?.id;
    const top = list.scrollTop;
    const wasMore = limit > items.length && !more.hidden && items.length > 0;
    const offset = items.length;
    clear();
    coverage(data);
    items = data.ok ? data.items || [] : [];
    if (!items.length) {
      $('search-empty').textContent = data.message || 'Совпадений нет. Измени запрос или фильтр.';
      if (data.ok && !input.value.trim()) $('search-empty').append(
        element('span', 'Ищу также в описаниях, среди организаторов и участников.'));
      return;
    }
    const fragment = document.createDocumentFragment();
    const byId = new Map(calendars.map(c => [c.id, c]));
    let previous;
    for (const [i, item] of items.entries()) {
      const date = item.startLocal.slice(0, 10);
      if (previous !== date) {
        previous = date;
        const d = parseLocal(date);
        const label = (sameDay(d, new Date()) ? 'Сегодня' : WEEKDAYS[d.getDay()]) +
          ', ' + d.getDate() + ' ' + MONTHS[d.getMonth()] + ' ' + d.getFullYear();
        const heading = element('div', label, 'search-date');
        heading.setAttribute('role', 'presentation');
        fragment.append(heading);
      }
      fragment.append(row(item, i, byId.get(item.calendarId)));
    }
    list.append(fragment);
    list.scrollTop = top;
    input.setAttribute('aria-expanded', 'true');
    more.hidden = items.length >= data.total;
    more.disabled = false;
    $('search-count').textContent = more.hidden ? 'Найдено ' + data.total : items.length + ' из ' + data.total;
    const index = items.findIndex(x => x.id === active);
    // Встреча могла пропасть при обновлении. Enter должен открывать строку,
    // которую видно после перестановки результатов.
    highlight(wasMore ? offset : index >= 0 ? index : oldIndex, wasMore || oldIndex >= 0);
  }

  return { mount, reset, snapshot() { if (box.open) request(0, true); }, receive };
})();
