// Small modal dialogs for the workspace page: a text prompt and a confirm, built as DOM so
// browser tests can drive them deterministically (window.prompt dialogs cannot be automated
// reliably). Text reaches the DOM as textContent.

function openDialog(build) {
  const overlay = document.createElement('div');
  overlay.className = 'workspace-dialog';
  const card = document.createElement('div');
  card.className = 'workspace-dialog-card';
  card.setAttribute('role', 'dialog');
  card.setAttribute('aria-modal', 'true');
  overlay.append(card);
  document.body.append(overlay);
  const close = () => overlay.remove();
  return { overlay, card, close };
}

/**
 * Asks for a text value. Resolves with the trimmed text, or null when cancelled.
 * @returns {Promise<string|null>}
 */
export function askText(title, labelText, defaultValue = '') {
  return new Promise((resolve) => {
    const { overlay, card, close } = openDialog();
    const heading = document.createElement('h2');
    heading.textContent = title;
    const form = document.createElement('form');
    const label = document.createElement('label');
    label.textContent = labelText;
    const input = document.createElement('input');
    input.type = 'text';
    input.value = defaultValue;
    label.append(input);
    const actions = document.createElement('div');
    actions.className = 'workspace-settings-actions';
    const ok = document.createElement('button');
    ok.type = 'submit';
    ok.textContent = 'OK';
    const cancel = document.createElement('button');
    cancel.type = 'button';
    cancel.textContent = 'Cancel';
    actions.append(ok, cancel);
    form.append(label, actions);
    card.append(heading, form);
    let done = false;
    const finish = (value) => {
      if (done) return;
      done = true;
      close();
      resolve(value);
    };
    form.addEventListener('submit', (event) => {
      event.preventDefault();
      const value = input.value.trim();
      if (value === '') return;
      finish(value);
    });
    cancel.addEventListener('click', () => finish(null));
    overlay.addEventListener('click', (event) => {
      if (event.target === overlay) finish(null);
    });
    input.focus();
    input.select();
  });
}

/**
 * Asks for confirmation. Resolves with true when confirmed.
 * @returns {Promise<boolean>}
 */
export function askConfirm(title, message, confirmLabel = 'OK') {
  return new Promise((resolve) => {
    const { overlay, card, close } = openDialog();
    const heading = document.createElement('h2');
    heading.textContent = title;
    const body = document.createElement('p');
    body.textContent = message;
    const actions = document.createElement('div');
    actions.className = 'workspace-settings-actions';
    const ok = document.createElement('button');
    ok.type = 'button';
    ok.textContent = confirmLabel;
    const cancel = document.createElement('button');
    cancel.type = 'button';
    cancel.textContent = 'Cancel';
    actions.append(ok, cancel);
    card.append(heading, body, actions);
    let done = false;
    const finish = (value) => {
      if (done) return;
      done = true;
      close();
      resolve(value);
    };
    ok.addEventListener('click', () => finish(true));
    cancel.addEventListener('click', () => finish(false));
    overlay.addEventListener('click', (event) => {
      if (event.target === overlay) finish(false);
    });
    ok.focus();
  });
}
