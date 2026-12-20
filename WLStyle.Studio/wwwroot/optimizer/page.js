// Thin boot module for the dedicated /optimizer/ host page (M3 PR4). It mounts the pinned
// read-only optimizer viewer and wires the shared login overlay; no optimizer logic lives here.

import { mountOptimizer } from './optimizer.js';
import { login } from '../js/api.js';
import { isStaleSessionRequest } from '../js/auth-session.js';

const $ = (id) => document.getElementById(id);
let controller = null;

function showError(message) {
  const box = $('optimizer-error');
  box.textContent = String(message ?? '');
  box.hidden = box.textContent === '';
}

async function mount() {
  showError('');
  try {
    controller = await mountOptimizer($('optimizer-root'));
  } catch (error) {
    // A 401 already announced itself through studio:auth-required; a stale session answer is
    // dropped by the module itself. Anything else is shown on the page.
    if (!isStaleSessionRequest(error) && $('login-overlay').hidden) showError(error.message);
  }
}

window.addEventListener('studio:auth-required', () => {
  $('login-message').textContent = 'This instance requires a credential. The credential is never stored in the browser.';
  $('login-overlay').hidden = false;
  $('login-credential').focus();
});

$('login-form').addEventListener('submit', async (event) => {
  event.preventDefault();
  const credential = $('login-credential').value;
  $('login-message').textContent = 'Signing in…';
  try {
    await login(credential);
    $('login-credential').value = '';
    $('login-overlay').hidden = true;
    $('login-message').textContent = '';
    // The session generation changed, so re-mount: answers of the pre-login mount are stale.
    await mount();
  } catch (error) {
    $('login-credential').value = '';
    $('login-message').textContent = error.message;
  }
});

window.addEventListener('studio:authenticated', () => {
  $('login-overlay').hidden = true;
});

void mount();
