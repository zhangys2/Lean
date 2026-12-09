// The trade inspector panel: one selected closed trade, readable from any tab.
//
// It renders the model from inspector-model.js as elements and text nodes only, so a tag, a symbol or
// an indicator title out of an artifact can never become markup. The chart-derived half (signal tag,
// indicator values at the fills) arrives asynchronously from the per-run chart artifact; until then
// the panel states that it is reading it, and if the symbol was never captured it says so.

import { pick } from '../format.js';
import { selection } from '../selection.js';
import { loadChartArtifact, loadChartList } from '../chart-data.js';
import { chartEntryForSymbol } from './chart-link.js';
import { isCurrentResult, resultGeneration } from '../result-generation.js';
import { buildInspector, inspectorSources } from './inspector-model.js';

function text(tagName, value, className = '') {
  const element = document.createElement(tagName);
  if (className) element.className = className;
  element.textContent = value === null || value === undefined ? '' : String(value);
  return element;
}

/**
 * Mounts the inspector into `host` and keeps it pointed at the shared selection.
 *
 * @param {HTMLElement} host the panel element (usually an aside in the shell)
 * @param {{context: () => ({id: string, doc: object|null})}} options
 *   `context` reads the currently loaded result, so the panel never shows one run's trade while
 *   another run is open
 * @returns {{destroy: () => void}}
 */
export function mountInspector(host, { context } = {}) {
  let generation = 0;

  function setVisible(visible) {
    host.hidden = !visible;
    const shell = host.closest ? host.closest('.shell') : null;
    if (shell) shell.classList.toggle('has-inspector', visible);
  }

  function render(model, source) {
    host.replaceChildren();

    const header = document.createElement('div');
    header.className = 'inspector-head';
    const titles = document.createElement('div');
    titles.className = 'inspector-titles';
    titles.append(
      text('h2', model.title || 'Selected trade'),
      text('p', model.subtitle, 'inspector-subtitle'));
    const close = document.createElement('button');
    close.type = 'button';
    close.className = 'inspector-close';
    close.textContent = '✕';
    close.title = 'Clear the trade selection (Escape)';
    close.setAttribute('aria-label', 'Clear trade selection');
    close.addEventListener('click', () => selection.clear());
    header.append(titles, close);
    host.append(header);

    for (const group of model.groups) {
      const section = document.createElement('section');
      section.className = 'inspector-group';
      section.append(text('h3', group.title));
      const list = document.createElement('dl');
      for (const item of group.rows) {
        const dt = text('dt', item.label);
        const dd = text('dd', item.value, 'inspector-value');
        if (item.title) dd.title = item.title;
        list.append(dt, dd);
        if (item.note) {
          const note = text('dd', item.note, 'inspector-note');
          note.title = item.title || item.note;
          list.append(text('dt', ''), note);
        }
      }
      section.append(list);
      host.append(section);
    }

    for (const note of model.notes) {
      host.append(text('p', note, 'inspector-warning'));
    }
    host.append(text('p', source, 'inspector-source'));
  }

  async function show() {
    const mine = ++generation;
    const atShow = resultGeneration();
    const snapshot = selection.get();
    const loaded = typeof context === 'function' ? context() : null;
    const id = loaded && loaded.id ? loaded.id : '';
    if (!snapshot || !id) {
      setVisible(false);
      host.replaceChildren();
      return;
    }

    const currency = pick((loaded && loaded.doc && loaded.doc.configuration) || {}, 'accountCurrency', 'AccountCurrency') || 'USD';
    // First paint: everything the trade document already holds, with a note that the chart-derived
    // values are on their way.
    render(buildInspector({
      snapshot,
      currency,
      artifact: null,
      chartReason: 'Reading the captured chart artifact…'
    }), inspectorSources({ artifact: null }));
    setVisible(true);

    let artifact = null;
    let chartReason = '';
    try {
      const list = await loadChartList(id);
      const entries = list && Array.isArray(list.symbols) ? list.symbols : [];
      const entry = chartEntryForSymbol(snapshot.trade.symbol, entries);
      if (entry) artifact = await loadChartArtifact(id, entry.key);
      else {
        const captured = entries.map((item) => item.symbol || item.key).filter(Boolean).join(', ');
        chartReason = `The chart artifact of ${snapshot.trade.symbol} was not captured in this run`
          + `${captured ? ` (captured: ${captured})` : ''}, so the signal tag and the indicator values`
          + ' around the fills are not available.';
      }
    } catch (error) {
      chartReason = `The chart artifact of this symbol could not be read: ${error.message}`;
    }
    if (mine !== generation) return;
    if (!isCurrentResult(atShow, id)) return;
    if (selection.get()?.trade.key !== snapshot.trade.key) return;

    render(buildInspector({ snapshot, currency, artifact, chartReason }), inspectorSources({ artifact }));
    setVisible(true);
  }

  const unsubscribe = selection.subscribe(() => {
    if (!host.isConnected) {
      unsubscribe();
      return;
    }
    show().catch(() => {});
  });
  show().catch(() => {});

  return {
    destroy() {
      unsubscribe();
      generation += 1;
      setVisible(false);
      host.replaceChildren();
    }
  };
}
