'use strict';

// Срок и маски определяет приложение. Таймер страницы только обновляет
// подпись. При задержке сообщений нельзя раскрывать встречи самостоятельно.
const privacyUi = (() => {
  const names = { normal: 'Обычный режим', personal: 'Скрыть личное',
    busy: 'Только занятость', maximum: 'Максимальный' };
  const commands = new Set(['ready', 'selectDay', 'refresh', 'saveSettings', 'setPrivacy', 'cancelTransfer',
    'cancelInvitation', 'cancelSearch', 'requestWeek', 'cancelWeek',
    'maxButtonBounds', 'closeWindow', 'minimizeWindow', 'toggleMaximizeWindow']);
  let mode = 'normal', until = NaN, timer = null, minutes = 0;
  let selected = null, suspended = null, operationId = null, waiting = false;

  function permits(type) {
    return mode === 'normal' || commands.has(type) ||
      (mode === 'personal' && (type === 'joinMeeting' || type === 'openLink'));
  }

  function showStatus() {
    clearTimeout(timer);
    const active = mode !== 'normal';
    const left = until - Date.now();
    const time = !active || !Number.isFinite(left) ? '' :
      left > 0 ? Math.ceil(left / 60000) + ' мин' : 'меняется…';
    const label = [names[mode], time].filter(Boolean).join(' · ');
    $('privacy-label').textContent = active ? names[mode] : '';
    $('privacy-left').textContent = time;
    $('privacy-open').title = 'Приватность · ' + label;
    $('privacy-open').setAttribute('aria-label', $('privacy-open').title);
    $('privacy-status').textContent = label;
    if (active && left > 0) timer = setTimeout(showStatus, (left - 1) % 60000 + 1);
  }

  function duration(value) {
    minutes = value;
    for (const button of $('privacy-duration').children)
      button.setAttribute('aria-pressed', String(Number(button.dataset.minutes) === value));
  }

  function close(focus = false) {
    $('privacy-menu').hidden = true;
    $('privacy-open').setAttribute('aria-expanded', 'false');
    if (focus) $('privacy-open').focus();
  }

  function mount() {
    const button = $('privacy-open'), menu = $('privacy-menu');
    button.addEventListener('click', () => {
      if (!menu.hidden) { close(true); return; }
      duration(0);
      showStatus();
      menu.hidden = false;
      const bounds = button.getBoundingClientRect();
      menu.style.setProperty('--privacy-top', Math.ceil(bounds.bottom + 5) + 'px');
      menu.style.right = Math.max(8, Math.min(innerWidth - menu.offsetWidth - 8,
        innerWidth - bounds.right)) + 'px';
      button.setAttribute('aria-expanded', 'true');
      menu.querySelector('[data-minutes="0"]').focus();
    });
    document.addEventListener('pointerdown', e => {
      if (!menu.hidden && !menu.contains(e.target) && !button.contains(e.target)) close();
    }, true);
    document.addEventListener('focusin', e => {
      if (!menu.hidden && !menu.contains(e.target) && e.target !== button) close();
    });
    addEventListener('keydown', e => {
      if (e.key !== 'Escape' || menu.hidden) return;
      e.stopImmediatePropagation();
      close(true);
    }, true);
    addEventListener('resize', () => close());
    addEventListener('blur', () => close());
    $('privacy-duration').addEventListener('click', e => {
      const option = e.target.closest('[data-minutes]');
      if (option) duration(Number(option.dataset.minutes));
    });
    $('privacy-modes').addEventListener('click', e => {
      const option = e.target.closest('[data-mode]');
      if (!option) return;
      const choice = option.dataset.mode;
      send('setPrivacy', { mode: choice, minutes: choice === 'normal' ? 0 : minutes,
        protectPipe: $('privacy-pipe').checked });
      close(true);
    });
    $('privacy-pipe').addEventListener('change', e => send('setPrivacy', { protectPipe: e.target.checked }));
    apply({ mode: 'normal' });
  }

  // Черновик живёт только в памяти этой страницы и этой учётной записи.
  // Не переносим в него пароли, HTML, подтверждения и таймер ответа на приглашение.
  function capture() {
    const result = {};
    if (editing) {
      const fields = {};
      $('insp-body').querySelectorAll('input, textarea').forEach(el => { fields[el.id] = el.value; });
      result.edit = { event: editing.event, attendees: editing.attendees,
        calendar: pickerValue($('edit-calendar')), fields };
    }
    if (overlay.classList.contains('open')) {
      const reminder = pickerValue($('new-reminder'));
      result.create = { date: newEventDate, fromSearch: planner.isSearchDraft(),
        searchOptions: planner.searchOptions(),
        start: $('new-start').value, end: $('new-end').value, nextDay: $('new-next-day').checked,
        subject: $('new-subject').value, calendar: pickerValue($('new-calendar')),
        reminder: reminder ? Number(reminder) : null };
    }
    if (accountsOverlay.classList.contains('open')) {
      const fields = {};
      accountsOverlay.querySelectorAll('.settings-content[data-section="accounts"] input[type="text"]')
        .forEach(el => { fields[el.id] = el.value; });
      result.accounts = { fields, identity: savedIdentity,
        section: accountsOverlay.querySelector('.settings-nav .on').dataset.section };
    }
    return result;
  }

  function restore() {
    if (mode !== 'normal' || operationId || !suspended) return;
    const { edit, create, accounts, error, partial } = suspended;
    // До первого подключения сервер может вообще не прислать снимок.
    // У самой формы входа нет зависимости от списка встреч.
    if (waiting && (edit || create)) return;
    suspended = null;
    if (edit) {
      // Применяем правки к исходной версии. Если на сервере уже другая,
      // проверка revision не позволит её затереть.
      selectedId = edit.event.id;
      openEdit(edit.event, edit);
      applyInspectorVisibility();
    }
    if (create) openNewEvent(null, null, create.fromSearch, create);
    if (accounts) {
      openAccounts(accounts.identity);
      for (const [id, value] of Object.entries(accounts.fields)) $(id).value = value;
      updateAccountEdits();
      updatePasswordHints();
      showSettingsSection(accounts.section);
    }
    if (partial) toast('Результат не подтверждён полностью. Проверь оба календаря перед повтором.');
    else if (error) toast('Изменение не сохранено. Проверь календарь и повтори.');
  }

  function finishSuspendedWrite(result) {
    if (!operationId || result.operationId !== operationId) return false;
    operationId = null;
    if (result.ok) {
      delete suspended.edit;
      delete suspended.create;
    } else if (result.partial) suspended.partial = true;
    else suspended.error = true;
    applyDeletingMarks();
    restore();
    return true;
  }

  function apply(state) {
    const next = Object.hasOwn(names, state.mode) ? state.mode : 'maximum';
    if (next !== mode) {
      close();
      if (mode === 'normal' && !suspended) {
        suspended = capture();
        operationId = activeWrite?.operationId ?? null;
      }
      selected = selectedId;
      waiting = true;
      mode = next;
      document.body.dataset.privacy = mode;
      for (const id of ['new-event', 'open-search', 'open-settings', 'open-inbox', 'open-changes'])
        $(id).inert = mode !== 'normal';
      clearDisplay();
      renderEvents();
      restore();
      if (weekShown()) weekUi.render(shownDate());
    }
    until = Date.parse(state.untilUtc);
    showStatus();
    for (const button of $('privacy-modes').children)
      button.setAttribute('aria-pressed', String(button.dataset.mode === mode));
    $('privacy-pipe').checked = !!state.protectPipe;
    const disabled = state.privacyHotkey === false;
    const last = names[state.lastMode] ?? names.busy;
    $('privacy-shortcut').classList.toggle('unavailable', disabled);
    $('privacy-shortcut').textContent = disabled
      ? 'Ctrl+Alt+Shift+P недоступно. Переключай режим здесь или в трее.'
      : `Ctrl+Alt+Shift+P · ${mode === 'normal' ? last : 'Выключить защиту'}`;
  }

  // Содержимое удаляется ещё до отправки из WinCal. В разметке закрытых
  // встреч используем только время и занятость, даже при смене формата данных.
  function snapshot(s) {
    if (mode === 'normal') return s;
    const personal = mode === 'personal';
    const mask = e => {
      if (personal && !e.masked && e.calendarId?.startsWith('exchange:'))
        return { ...e, canEdit: false, canRespond: false, canDelete: false, canSetReminders: false };
      const { id, calendarId, startLocal, endLocal, allDay, busy } = e;
      return { id, calendarId, startLocal, endLocal, allDay, busy, masked: true,
        response: e.response === 'declined' ? 'declined' : 'accepted',
        subject: busy === false ? 'Свободно' : 'Занято' };
    };
    const calendars = (s.calendars ?? []).map((c, i) => ({
      ...c, pending: 0, canCreate: false,
      name: mode === 'maximum' ? 'Календарь' :
        personal && c.group === 'Exchange' ? c.name : 'Календарь ' + (i + 1),
      color: mode === 'maximum' ? '#818994' : c.color,
    }));
    return { ...s, calendars, events: s.events?.map(mask), monitorEvents: s.monitorEvents?.map(mask),
      inbox: [], localStarts: [] };
  }

  function afterState() {
    if (!waiting) return;
    waiting = false;
    if (selected) select(selected);
    selected = null;
    restore();
  }

  function reset() {
    close();
    suspended = selected = operationId = null;
    waiting = false;
  }

  return { mount, apply, reset, permits, snapshot, afterState, finishSuspendedWrite,
    get active() { return mode !== 'normal'; }, get mode() { return mode; } };
})();
