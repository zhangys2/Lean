// Small modal dialogs for the workspace page: a text prompt and a confirm, built as DOM so
// browser tests can drive them deterministically (window.prompt dialogs cannot be automated
// reliably). Text reaches the DOM as textContent.
//
// Every dialog: Escape closes it (with the cancel answer), Tab keeps the focus inside the card,
// and the focus returns to the control that opened it when it closes.

/**
 * Registers the dialog key rules for a card: Escape calls onEscape, Tab cycles inside the card.
 * Returns the unsubscribe function. Shared by the ask dialogs and the page's static dialogs.
 */
export function trapDialogKeys(card, onEscape) {
  const focusable = () => [...card.querySelectorAll(
    'button, input, select, textarea, a[href], [tabindex]:not([tabindex="-1"])')]
    .filter((element) => !element.disabled && element.offsetParent !== null);
  const onKeyDown = (event) => {
    if (event.key === 'Escape') {
      event.preventDefault();
      event.stopPropagation();
      onEscape();
      return;
    }
    if (event.key !== 'Tab') return;
    const items = focusable();
    if (items.length === 0) {
      event.preventDefault();
      return;
    }
    const first = items[0];
    const last = items[items.length - 1];
    const active = document.activeElement;
    if (event.shiftKey && (active === first || !card.contains(active))) {
      event.preventDefault();
      last.focus();
    } else if (!event.shiftKey && (active === last || !card.contains(active))) {
      event.preventDefault();
      first.focus();
    }
  };
  document.addEventListener('keydown', onKeyDown, true);
  return () => document.removeEventListener('keydown', onKeyDown, true);
}

function openDialog(onCancel) {
  // The control that opened the dialog gets the focus back when it closes.
  const returnFocus = document.activeElement;
  const overlay = document.createElement('div');
  overlay.className = 'workspace-dialog workspace-ask-dialog';
  const card = document.createElement('div');
  card.className = 'workspace-dialog-card';
  card.setAttribute('role', 'dialog');
  card.setAttribute('aria-modal', 'true');
  overlay.append(card);
  document.body.append(overlay);
  let closed = false;
  const untrap = trapDialogKeys(card, () => onCancel());
  const close = () => {
    if (closed) return;
    closed = true;
    untrap();
    overlay.remove();
    if (returnFocus && typeof returnFocus.focus === 'function' && document.contains(returnFocus)) {
      returnFocus.focus();
    }
  };
  return { overlay, card, close };
}

/**
 * Asks for a text value. Resolves with the trimmed text, or null when cancelled.
 * @returns {Promise<string|null>}
 */
export function askText(title, labelText, defaultValue = '') {
  return new Promise((resolve) => {
    let finish = () => {};
    const { overlay, card, close } = openDialog(() => finish(null));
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
    finish = (value) => {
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
    let finish = () => {};
    const { overlay, card, close } = openDialog(() => finish(false));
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
    finish = (value) => {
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
