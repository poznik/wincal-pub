'use strict';

// Настройки подключения не меняют учётные записи и не отправляют запросы в сеть.
const meetingSettings = (() => {
  const panel = document.getElementById('meeting-settings');
  panel.innerHTML = `
    <h3 class="dialog-section">Ссылки на встречи</h3>
    <p class="dialog-note">WinCal распознаёт TrueConf, Телемост, Контур.Толк, VK Teams, Teams, Zoom и Google Meet. Если ссылок несколько, можно выбрать нужную.</p>
    <label for="meeting-domains">Другие домены видеовстреч</label>
    <textarea id="meeting-domains" rows="3" placeholder="video.example.org" spellcheck="false"
              autocomplete="off" aria-describedby="meeting-hint" maxlength="4000"></textarea>
    <p class="dialog-note" id="meeting-hint">По одному имени в строке, без https:// и пути. Указывай только серверы созвонов. Поддомены добавляются отдельно.</p>
    <div class="dialog-buttons">
      <span id="meeting-result" role="status"></span>
      <button type="button" class="primary" id="save-domains" disabled>Сохранить домены</button>
    </div>
    <h3 class="dialog-section">Глобальные сочетания клавиш</h3>
    <p class="meeting-key">Подключиться <kbd id="key-join">Ctrl + Alt + Shift + J</kbd></p>
    <p class="meeting-key">Скрыть или показать детали <kbd id="key-privacy">Ctrl + Alt + Shift + P</kbd></p>
    <p class="dialog-note">Для подключения WinCal ищет текущую встречу или ближайшую в течение 10 минут. Если подходящих встреч несколько, откроется список.</p>`;
  const input = panel.querySelector('#meeting-domains');
  const save = panel.querySelector('#save-domains');
  const status = panel.querySelector('#meeting-result');
  let saved = '', draft = null;
  const changed = () => { save.disabled = input.value === saved; };

  input.addEventListener('keydown', ev => {
    if (ev.key === 'Enter') ev.stopPropagation();
  });
  input.addEventListener('input', () => { status.textContent = ''; changed(); });
  save.addEventListener('click', () => {
    if (privacyUi.active) return;
    save.disabled = true;
    send('saveMeetingDomains', { domains: input.value.split(/[\n,;]+/).map(s => s.trim()).filter(Boolean) });
  });

  function apply(data) {
    for (const [key, available] of [['join', data.joinHotkey], ['privacy', data.privacyHotkey]]) {
      const shortcut = panel.querySelector('#key-' + key);
      shortcut.classList.toggle('unavailable', available === false);
      shortcut.textContent = 'Ctrl + Alt + Shift + ' + (key === 'join' ? 'J' : 'P')
        + (available === false ? ' · недоступно' : '');
    }
    const clean = input.value === saved;
    saved = (data.domains ?? []).join('\n');
    if (!data.error && (data.saved || clean || draft !== null)) input.value = draft ?? saved;
    draft = null;
    status.className = data.error ? 'dialog-error' : 'dialog-ok';
    status.textContent = data.error || (data.saved ? 'Домены сохранены' : '');
    changed();
  }

  function reset(keepDraft = true) {
    if (!keepDraft) draft = null;
    else if (input.value !== saved) draft = input.value;
    input.value = saved = status.textContent = '';
    changed();
  }
  return { apply, reset };
})();
