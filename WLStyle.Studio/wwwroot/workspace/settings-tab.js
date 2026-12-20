// The Settings tab of the workspace page: Data (symbols, resolution, start, end) beside
// Position Sizing (capital, size type, amount, margin factor), then Costs (commission per
// order, slippage), then Parameters (value, with default and range shown; "set in code" ones
// read-only with the reason). Field errors from the server appear beside the field. All text
// reaches the DOM as textContent.
//
// The tab keeps the form values (which include unsaved edits) and the saved values, so the
// page can mark the strategy dirty and compare against the shown run for "Outdated".

import { deepEqual } from '../js/unsaved.js';

const Resolutions = ['', 'Tick', 'Second', 'Minute', 'Hour', 'Daily'];
const Sizers = ['', 'Quantity', 'FixedValue', 'PercentEquity', 'MaxRiskPercent'];

// The setting capability keys of the parameters endpoint, mapped to the form fields. A field
// whose capability is not applicable is disabled with the reason and is not sent to the run.
const CapabilityFields = {
  'wl-symbols': 'symbols',
  'wl-resolution': 'resolution',
  'wl-start': 'startDate',
  'wl-end': 'endDate',
  'wl-cash': 'startingCapital',
  'wl-margin-factor': 'marginFactor',
  'wl-sizer': 'sizer',
  'wl-sizer-amount': 'sizerAmount',
  'wl-commission': 'commissionPerShare',
  'wl-slippage': 'slippagePercent'
};

function numberOrNull(text) {
  const trimmed = String(text ?? '').trim();
  if (trimmed === '') return null;
  const parsed = Number(trimmed);
  return Number.isFinite(parsed) ? parsed : null;
}

function fieldRow(labelText, input, note) {
  const label = document.createElement('label');
  const span = document.createElement('span');
  span.textContent = labelText;
  label.append(span, input);
  const row = { label, input, error: null, note: null };
  if (note) {
    const noteEl = document.createElement('span');
    noteEl.className = 'workspace-field-note';
    noteEl.textContent = note;
    row.note = noteEl;
  }
  return row;
}

function card(title) {
  const section = document.createElement('section');
  section.className = 'card';
  const heading = document.createElement('h2');
  heading.textContent = title;
  const form = document.createElement('div');
  form.className = 'workspace-settings-form';
  section.append(heading, form);
  return { section, form };
}

/**
 * Creates the Settings tab controller.
 *
 * @param {HTMLElement} panel the tab panel
 * @param {{onChange?: (values: object) => void}} options onChange runs whenever the form
 *   values change (the page marks the strategy dirty and re-evaluates "Outdated")
 */
export function createSettingsTab(panel, options = {}) {
  panel.replaceChildren();
  const grid = document.createElement('div');
  grid.className = 'workspace-settings-grid';
  panel.append(grid);
  const data = card('Data');
  const sizing = card('Position Sizing');
  const costs = card('Costs');
  const params = card('Parameters');
  grid.append(data.section, sizing.section, costs.section, params.section);

  const fields = {};
  const addField = (cardRef, key, labelText, input, note) => {
    input.dataset.field = key;
    const row = fieldRow(labelText, input, note);
    fields[key] = row;
    cardRef.form.append(row.label);
    if (row.note) cardRef.form.append(row.note);
    return row;
  };

  const symbolsInput = document.createElement('input');
  symbolsInput.type = 'text';
  symbolsInput.placeholder = 'SPY, QQQ (comma separated)';
  addField(data, 'symbols', 'Symbols', symbolsInput, 'Empty means the strategy default universe.');

  const resolutionInput = document.createElement('select');
  for (const resolution of Resolutions) {
    const option = document.createElement('option');
    option.value = resolution;
    option.textContent = resolution === '' ? '(strategy default)' : resolution;
    resolutionInput.append(option);
  }
  addField(data, 'resolution', 'Resolution', resolutionInput);

  const startInput = document.createElement('input');
  startInput.type = 'date';
  addField(data, 'startDate', 'Start', startInput, 'Empty means the strategy default; overrides shorten only.');

  const endInput = document.createElement('input');
  endInput.type = 'date';
  addField(data, 'endDate', 'End', endInput);

  const capitalInput = document.createElement('input');
  capitalInput.type = 'number';
  capitalInput.step = 'any';
  addField(sizing, 'startingCapital', 'Starting capital', capitalInput, 'Empty means no override.');

  const sizerInput = document.createElement('select');
  for (const sizer of Sizers) {
    const option = document.createElement('option');
    option.value = sizer;
    option.textContent = sizer === '' ? '(strategy default)' : sizer;
    sizerInput.append(option);
  }
  addField(sizing, 'sizer', 'Position size type', sizerInput,
    'Opt-in: the strategy must declare the sizer capability, or the run is refused with the reason.');

  const sizerAmountInput = document.createElement('input');
  sizerAmountInput.type = 'number';
  sizerAmountInput.step = 'any';
  addField(sizing, 'sizerAmount', 'Amount', sizerAmountInput);

  const marginInput = document.createElement('input');
  marginInput.type = 'number';
  marginInput.step = 'any';
  marginInput.max = '50';
  addField(sizing, 'marginFactor', 'Margin factor', marginInput, 'Empty means no override.');

  const commissionInput = document.createElement('input');
  commissionInput.type = 'number';
  commissionInput.step = 'any';
  addField(costs, 'commissionPerShare', 'Commission per order', commissionInput,
    'Flat fee per order in account currency. Empty means no override.');

  const slippageInput = document.createElement('input');
  slippageInput.type = 'number';
  slippageInput.step = 'any';
  addField(costs, 'slippagePercent', 'Slippage %', slippageInput, 'Empty means no override.');

  // Parameters are rendered per strategy load; the container persists.
  const paramRows = new Map();
  const paramsEmpty = document.createElement('p');
  paramsEmpty.className = 'workspace-field-note';
  params.form.append(paramsEmpty);

  const actions = document.createElement('div');
  actions.className = 'workspace-settings-actions';
  const savedNote = document.createElement('span');
  savedNote.className = 'workspace-field-note';
  actions.append(savedNote);

  // The read-only notice (built-in open, nothing open) replaces the form visually without
  // destroying it: the grid and the actions stay mounted and load() brings them back.
  const noticeBox = document.createElement('div');
  noticeBox.className = 'card';
  noticeBox.hidden = true;
  panel.append(noticeBox, actions);

  // A settings problem (a corrupt settings file) is shown above the form, which stays visible
  // but disabled: the strategy still opens for code and runs.
  const problemNote = document.createElement('p');
  problemNote.className = 'workspace-field-error';
  problemNote.hidden = true;
  panel.prepend(problemNote);

  // Field errors for fields this form does not know are shown at the top of the panel; they
  // are tracked so clearFieldErrors can remove them again.
  const panelNotes = [];

  let values = emptyValues();
  let savedValues = emptyValues();
  let enabled = true;

  // The fixed inputs with their field keys, so setEnabled and getValues can treat a
  // capability-disabled field as one unit.
  const fixedInputs = [
    ['symbols', symbolsInput], ['resolution', resolutionInput], ['startDate', startInput],
    ['endDate', endInput], ['startingCapital', capitalInput], ['sizer', sizerInput],
    ['sizerAmount', sizerAmountInput], ['marginFactor', marginInput],
    ['commissionPerShare', commissionInput], ['slippagePercent', slippageInput]
  ];

  function emptyValues() {
    return {
      symbols: [], resolution: '', startDate: '', endDate: '',
      startingCapital: null, marginFactor: null, sizer: '', sizerAmount: null,
      commissionPerShare: null, slippagePercent: null, parameters: {}
    };
  }

  function emitChange() {
    if (typeof options.onChange === 'function') options.onChange(getValues());
  }

  function getValues(options = {}) {
    // A capability-disabled setting is not sent to the run: with includeDisabled false it
    // contributes its empty value (which the run request then omits). The settings save and the
    // Outdated comparison keep the full values, so a saved value is never silently erased.
    const includeDisabled = options.includeDisabled !== false;
    const off = (key) => !includeDisabled && Boolean(fields[key]?.capabilityReason);
    return {
      symbols: off('symbols') ? [] : symbolsInput.value.split(',').map((s) => s.trim()).filter((s) => s !== ''),
      resolution: off('resolution') ? '' : resolutionInput.value,
      startDate: off('startDate') ? '' : startInput.value,
      endDate: off('endDate') ? '' : endInput.value,
      startingCapital: off('startingCapital') ? null : numberOrNull(capitalInput.value),
      marginFactor: off('marginFactor') ? null : numberOrNull(marginInput.value),
      sizer: off('sizer') ? '' : sizerInput.value,
      sizerAmount: off('sizerAmount') ? null : numberOrNull(sizerAmountInput.value),
      commissionPerShare: off('commissionPerShare') ? null : numberOrNull(commissionInput.value),
      slippagePercent: off('slippagePercent') ? null : numberOrNull(slippageInput.value),
      parameters: Object.fromEntries([...paramRows.entries()]
        .filter(([, row]) => row.editable)
        .map(([name, row]) => [name, row.input.value.trim()])
        .filter(([, value]) => value !== ''))
    };
  }

  function setFormValues(next) {
    const v = next && typeof next === 'object' ? next : emptyValues();
    symbolsInput.value = Array.isArray(v.symbols) ? v.symbols.join(', ') : '';
    resolutionInput.value = Resolutions.includes(v.resolution) ? v.resolution : '';
    startInput.value = v.startDate ?? '';
    endInput.value = v.endDate ?? '';
    capitalInput.value = v.startingCapital ?? '';
    sizerInput.value = Sizers.includes(v.sizer) ? v.sizer : '';
    sizerAmountInput.value = v.sizerAmount ?? '';
    marginInput.value = v.marginFactor ?? '';
    commissionInput.value = v.commissionPerShare ?? '';
    slippageInput.value = v.slippagePercent ?? '';
    for (const [name, row] of paramRows) {
      const supplied = v.parameters && typeof v.parameters === 'object' ? v.parameters[name] : undefined;
      // Only a value actually present (saved or drafted) goes into the input; the parameter's
      // default is shown as the placeholder and in the note, never stored as a value (a later
      // change of the default in code must not be silently ignored).
      row.input.value = supplied !== undefined && supplied !== null ? String(supplied) : '';
    }
    values = getValues();
  }

  function setEnabled(next) {
    enabled = Boolean(next);
    for (const [key, input] of fixedInputs) {
      input.disabled = !enabled || Boolean(fields[key]?.capabilityReason);
    }
    for (const row of paramRows.values()) {
      row.input.disabled = !enabled || !row.editable;
    }
  }

  /**
   * Applies the strategy's setting capabilities (the parameters endpoint response): a field whose
   * capability is not applicable is disabled with the reason and is not sent to the run; when a
   * saved value exists in it, the note says the value is ignored. When the capabilities cannot be
   * read (null) every field stays enabled and the run check decides.
   */
  function applyCapabilities(capabilities) {
    for (const row of Object.values(fields)) {
      row.capabilityReason = null;
      if (row.capabilityNote) {
        row.capabilityNote.remove();
        row.capabilityNote = null;
      }
    }
    if (!Array.isArray(capabilities)) return;
    for (const capability of capabilities) {
      const key = CapabilityFields[String(capability && capability.key !== undefined ? capability.key : '')];
      const row = key ? fields[key] : null;
      if (!row || capability.applicable === true) continue;
      const reason = String(capability.reason ?? '').trim() || 'not supported by this strategy';
      row.capabilityReason = reason;
      const hasValue = String(row.input.value ?? '').trim() !== '';
      const note = document.createElement('span');
      note.className = 'workspace-field-note';
      note.textContent = hasValue
        ? `Not sent to the run: ${reason}. The saved value is ignored.`
        : `Not sent to the run: ${reason}.`;
      row.label.append(note);
      row.capabilityNote = note;
    }
  }

  function clearFieldErrors() {
    for (const row of Object.values(fields)) {
      if (row.error) { row.error.remove(); row.error = null; }
    }
    for (const row of paramRows.values()) {
      if (row.error) { row.error.remove(); row.error = null; }
    }
    for (const note of panelNotes.splice(0)) note.remove();
  }

  /** Shows server field errors beside their fields. errors: [{field, message}]. */
  function setFieldErrors(errors) {
    clearFieldErrors();
    const list = Array.isArray(errors) ? errors : [];
    for (const error of list) {
      const field = String(error.field ?? '');
      const message = String(error.message ?? '');
      let row = fields[field] ?? null;
      if (!row && field === 'parameters') {
        // Parameter errors name the parameter set; show them under the Parameters card.
        row = { error: null };
        const note = document.createElement('span');
        note.className = 'workspace-field-error';
        note.textContent = message;
        params.form.append(note);
        row.error = note;
        fields.__parametersError = row;
        continue;
      }
      if (!row) {
        // Unknown field (dataset, strategy, request, dateRange, captureCharts...): show at top.
        const note = document.createElement('span');
        note.className = 'workspace-field-error';
        note.textContent = `${field}: ${message}`;
        panel.prepend(note);
        panelNotes.push(note);
        continue;
      }
      const note = document.createElement('span');
      note.className = 'workspace-field-error';
      note.textContent = message;
      row.label.append(note);
      row.error = note;
    }
  }

  function renderParameters(parametersResponse) {
    for (const row of paramRows.values()) row.label.remove();
    paramRows.clear();
    paramsEmpty.textContent = '';
    const list = Array.isArray(parametersResponse?.parameters) ? parametersResponse.parameters : [];
    if (list.length === 0) {
      paramsEmpty.textContent = parametersResponse?.reason
        ? `No editable parameters: ${parametersResponse.reason}`
        : 'This strategy declares no parameters.';
      return;
    }
    paramsEmpty.textContent = 'Parameter values are validated at run time.';
    for (const parameter of list) {
      const name = String(parameter.name ?? '');
      const editable = parameter.editable === true;
      const input = document.createElement('input');
      input.type = 'text';
      input.dataset.field = `parameter:${name}`;
      input.disabled = !editable || !enabled;
      const range = [parameter.min, parameter.max].map((v) => (v === null || v === undefined ? '' : String(v)));
      const note = editable
        ? `default ${parameter.default ?? ''} · range ${range[0]}..${range[1]}${parameter.step !== null && parameter.step !== undefined ? ` · step ${parameter.step}` : ''} · ${parameter.type}`
        : (parameter.reason ?? 'not editable');
      const row = fieldRow(`${name} (${parameter.type ?? ''})`, input, note);
      row.editable = editable;
      row.defaultValue = parameter.default !== null && parameter.default !== undefined ? String(parameter.default) : '';
      if (!editable) {
        input.value = row.defaultValue;
        input.readOnly = true;
        input.title = parameter.reason ?? 'set in code';
      } else {
        // The default is a placeholder, not a value: only what the user enters is stored and
        // sent, so a later change of the default in code is not silently ignored.
        input.value = '';
        input.placeholder = row.defaultValue === '' ? '' : `default ${row.defaultValue}`;
      }
      input.addEventListener('input', () => { values = getValues(); emitChange(); });
      paramRows.set(name, row);
      params.form.append(row.label);
      if (row.note) params.form.append(row.note);
    }
  }

  for (const [, input] of fixedInputs) {
    input.addEventListener('input', () => { values = getValues(); emitChange(); });
    input.addEventListener('change', () => { values = getValues(); emitChange(); });
  }

  return {
    /** Loads a strategy's settings and parameters into the form. */
    load(settingsResponse, parametersResponse) {
      noticeBox.hidden = true;
      problemNote.hidden = true;
      grid.hidden = false;
      actions.hidden = false;
      clearFieldErrors();
      renderParameters(parametersResponse);
      const settings = settingsResponse?.settings ?? emptyValues();
      setFormValues(settings);
      savedValues = getValues();
      values = getValues();
      // Unsupported settings are disabled with the reason (C1); unreadable capabilities leave
      // every field enabled.
      applyCapabilities(parametersResponse?.capabilities);
      savedNote.textContent = settingsResponse?.revision
        ? `Saved on the server (revision ${String(settingsResponse.revision).slice(0, 12)}).`
        : '';
      setEnabled(true);
    },
    /**
     * Restores a stored unsaved draft into the form (switching back to a strategy). The saved
     * baseline stays the server's values, so the draft is still marked unsaved.
     */
    restoreDraft(draftValues) {
      if (!draftValues || typeof draftValues !== 'object') return;
      setFormValues(draftValues);
      values = getValues();
    },
    /** Shows a settings problem (a corrupt settings file) with the form visible but disabled. */
    showSettingsProblem(message, parametersResponse) {
      clearFieldErrors();
      noticeBox.hidden = true;
      grid.hidden = false;
      actions.hidden = false;
      // The form is blanked: the previous strategy's values must not sit in a disabled form.
      // The parameters still render (the source is readable); every input stays disabled.
      renderParameters(parametersResponse);
      setFormValues(emptyValues());
      savedValues = getValues();
      values = getValues();
      savedNote.textContent = '';
      problemNote.textContent = String(message ?? '');
      problemNote.hidden = false;
      setEnabled(false);
    },
    /** Renders the read-only notice for a built-in, a failed open or nothing open. */
    showNotice(title, reason) {
      clearFieldErrors();
      problemNote.hidden = true;
      // A notice means no editable strategy is loaded: the form must not accept input that a
      // later load would silently wipe, and it must not keep a previous strategy's values in
      // hidden inputs that a later save or run could read back.
      setEnabled(false);
      renderParameters(null);
      setFormValues(emptyValues());
      savedValues = getValues();
      values = getValues();
      savedNote.textContent = '';
      noticeBox.replaceChildren();
      const heading = document.createElement('h2');
      heading.textContent = title;
      const body = document.createElement('p');
      body.textContent = reason;
      noticeBox.append(heading, body);
      noticeBox.hidden = false;
      grid.hidden = true;
      actions.hidden = true;
    },
    getValues,
    getSavedValues: () => savedValues,
    isDirty: () => !deepEqual(getValues(), savedValues),
    /**
     * Marks the values that were sent as the saved baseline (after a successful PUT). The live
     * form is never re-read: text typed while the save was in flight stays in the form and is
     * marked unsaved against the sent baseline (B2). `sent` is { values, revision }.
     */
    markSaved(sent) {
      savedValues = sent && sent.values ? sent.values : getValues();
      values = getValues();
      const revision = sent && sent.revision;
      if (revision) {
        savedNote.textContent = `Saved on the server (revision ${String(revision).slice(0, 12)}).`;
      }
      emitChange();
    },
    setFieldErrors,
    clearFieldErrors,
    setEnabled,
    setSavedNote: (text) => { savedNote.textContent = text; }
  };
}
