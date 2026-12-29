// Все переходы из актуального снимка проходят через проверку версии встречи в оболочке.
const joinUi = (() => {
  'use strict';
  let dialog = null;
  const displayed = new Map();
  const signature = (e, links) => JSON.stringify([e.revision, e.subject, e.startLocal, links]);

  const arrow = '<svg width="15" height="15" viewBox="0 0 16 16" aria-hidden="true"><path d="M4 12l8-8M5 4h7v7"/></svg>';
  const enabled = e => e && !e.masked && !awaitingRead(e) && (privacyUi.mode === 'normal'
    || privacyUi.mode === 'personal' && e.calendarId?.startsWith('exchange:'));

  function options(e, meetings = true) {
    if (!enabled(e)) return [];
    // Совместимость с сообщениями 1.5, где был только один joinUrl.
    const source = Array.isArray(e.links) ? e.links : e.joinUrl ? [{ url: e.joinUrl, service: 'Встреча' }] : [];
    const result = [];
    for (const link of source) {
      if (!link || !!link.service !== meetings || typeof link.url !== 'string') continue;
      try {
        const url = new URL(link.url);
        if (!['https:', 'http:'].includes(url.protocol) || url.username || url.password) continue;
        result.push({ url: link.url, service: link.service, domain: url.host, path: url.pathname });
      } catch { /* Некорректный адрес пропускаем. */ }
    }
    return result;
  }

  function hero(e, camera) {
    const links = options(e);
    if (!links.length) return '';
    if (!Array.isArray(e.links)) {
      return `<a class="plan-join" href="${esc(links[0].url)}" data-plan="join"
        data-id="${esc(e.id)}">${camera}Подключиться</a>`;
    }
    const multiple = links.length > 1;
    const label = multiple ? 'Выбрать ссылку (' + links.length + ')' : 'Подключиться · ' + links[0].service;
    const hint = multiple ? [...new Set(links.map(l => l.service))].join(', ') : links[0].domain;
    return `<button type="button" class="plan-join" data-plan="join" data-id="${esc(e.id)}"
      ${multiple ? 'aria-haspopup="dialog"' : ''}>
      ${camera}<span class="join-caption"><span>${esc(label)}</span><small>${esc(hint)}</small></span>
    </button>`;
  }

  function reset() {
    displayed.clear();
    if (!dialog) return;
    dialog.close();
    dialog.remove();
    dialog = null;
  }

  // Встреча может стать приватной или сменить комнату, пока открыт выбор.
  // Сегодняшние встречи с горячей клавиши могут отсутствовать в выбранном дне.
  function reconcile(day, monitor) {
    if (!dialog) return;
    for (const [id, shown] of displayed) {
      const current = day.find(e => e.id === id) ?? monitor?.find(e => e.id === id);
      if (!current || signature(current, options(current)) !== shown) {
        reset();
        return;
      }
    }
  }

  function launch(e, link) {
    reset();
    if (!enabled(e)) return;
    if (!Array.isArray(e.links)) send('openLink', link.url);
    else send('joinMeeting', { id: e.id, revision: e.revision, url: link.url });
  }

  function open(e) {
    const links = options(e);
    if (links.length === 1) launch(e, links[0]);
    else if (links.length > 1) choose([e]);
  }

  // Домен виден всегда. Если один сервис дал несколько комнат, различаем
  // их по пути. Параметры приглашений в подписи и атрибуты не попадают.
  function row(link, index, attrs) {
    const path = link.path === '/' ? '' : link.path;
    const secondary = link.service ? link.domain + path : path;
    return `<button type="button" class="join-row" data-link-index="${index}" ${attrs}>
      <span class="join-caption"><span>${esc(link.service || link.domain)}</span>
        ${secondary ? `<small>${esc(secondary)}</small>` : ''}</span>${arrow}
    </button>`;
  }

  function materials(e) {
    const links = options(e, false);
    if (!links.length) return '';
    const attrs = `data-material="${esc(e.id)}" data-revision="${esc(e.revision)}"`;
    return `<div class="card join-materials"><div class="field-label">Материалы встречи</div>
      ${links.map((link, index) => row(link, index, attrs)).join('')}</div>`;
  }

  document.addEventListener('click', ev => {
    const button = ev.target.closest('.join-materials button[data-material]');
    if (!button) return;
    const { material, revision, linkIndex } = button.dataset;
    const e = events.find(x => x.id === material && (x.revision ?? '') === revision);
    const link = options(e, false)[Number(linkIndex)];
    if (link) launch(e, link);
  });

  function choose(meetings) {
    reset();
    const actions = [];
    const groups = [];
    for (const e of meetings) {
      const links = options(e);
      if (!links.length) continue;
      displayed.set(e.id, signature(e, links));
      const start = e.start || (e.startLocal ? new Date(e.startLocal) : null);
      const time = start instanceof Date && !isNaN(start) ? hhmm(start) + ' · ' : '';
      const rows = links.map(link => row(link, actions.push({ e, link }) - 1, '')).join('');
      groups.push(`<section><h3>${esc(time)}${esc(e.subject || 'Без темы')}</h3>${rows}</section>`);
    }
    if (!actions.length) return;
    dialog = document.createElement('dialog');
    dialog.id = 'join-choice';
    dialog.className = 'overlay open';
    dialog.setAttribute('aria-labelledby', 'join-choice-title');
    dialog.innerHTML = `<div class="dialog">
      <h2 id="join-choice-title">${groups.length > 1 ? 'Выбери встречу' : 'Выбери ссылку для подключения'}</h2>
      <div class="join-list">${groups.join('')}</div>
      <div class="dialog-buttons"><button type="button" id="join-cancel">Отмена</button></div>
    </div>`;
    document.body.append(dialog);
    dialog.addEventListener('click', ev => {
      if (ev.target === dialog || ev.target.closest('#join-cancel')) { reset(); return; }
      const button = ev.target.closest('button.join-row');
      if (!button) return;
      const { e, link } = actions[Number(button.dataset.linkIndex)];
      launch(e, link);
    });
    dialog.addEventListener('cancel', ev => { ev.preventDefault(); reset(); });
    dialog.addEventListener('keydown', ev => ev.stopPropagation());
    dialog.showModal();
  }

  return { hero, open, materials, choose, reset, reconcile };
})();
