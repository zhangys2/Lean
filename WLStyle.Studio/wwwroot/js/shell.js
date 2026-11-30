// Top-level Studio view switching. The results tabs inside #view-results are
// owned by app.js and are deliberately untouched here.

const viewNames = ['results', 'editor'];
const tabs = new Map(viewNames.map((name) => [name, document.getElementById(`view-tab-${name}`)]));
const panels = new Map(viewNames.map((name) => [name, document.getElementById(`view-${name}`)]));
const status = document.getElementById('editor-view-status');
let editorController = null;
let editorPromise = null;
let editorRequested = false;

function setUrl(view) {
  const url = new URL(window.location.href);
  if (view === 'editor') url.searchParams.set('view', 'editor');
  else url.searchParams.delete('view');
  window.history.replaceState(null, '', url);
}

async function ensureEditor() {
  editorRequested = true;
  if (editorController) return;
  if (editorPromise) return editorPromise;
  editorPromise = (async () => {
    const { mountEditor } = await import('../editor/editor.js');
    editorController = await mountEditor(document.getElementById('editor-root'), { fixture: false });
    status.textContent = '';
  })();
  try {
    await editorPromise;
  } catch (error) {
    status.textContent = `Editor failed to start: ${error.message}`;
  } finally {
    editorPromise = null;
  }
}

function activate(view) {
  for (const name of viewNames) {
    const selected = name === view;
    tabs.get(name).setAttribute('aria-selected', String(selected));
    panels.get(name).hidden = !selected;
  }
  setUrl(view);
  if (view === 'editor') ensureEditor();
}

for (const name of viewNames) {
  tabs.get(name).addEventListener('click', () => activate(name));
}

window.addEventListener('studio:authenticated', () => {
  if (editorRequested) ensureEditor();
});

activate(new URL(window.location.href).searchParams.get('view') === 'editor' ? 'editor' : 'results');
