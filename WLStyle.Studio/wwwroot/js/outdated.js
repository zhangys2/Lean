// The "Outdated" comparison of the workspace page: does the current code (the selected file
// plus shared/**, unsaved edits included) or the current settings differ from the shown run?
// Pure: no DOM, no fetch — the node test drives every rule here directly.
//
// Code is compared per file, matched by role so a rename does not by itself mark the code
// outdated: the run's selected file is compared with the current selected file, and shared
// files are compared by path. A file with unsaved edits is compared by its editor text (LF-
// normalized, the form a save would write) against the run's recorded text, so an edit that
// restores the run's exact source is not flagged; a clean file is compared by its content
// hash, because a save would write exactly those bytes. Files added or removed since the run
// are changes. When the run recorded no source, the code status is 'unknown' with the reason,
// never a guess.
//
// Settings are compared field by field against the run's recorded settings in the same shape
// the settings API serves; symbols are compared as a normalized set (trimmed, deduplicated
// case-insensitively, sorted) because the engine treats them as a set, and numbers compare as
// numbers when both sides parse.

/** The LF-normalized form a save writes and the editor API presents. */
export function normalizeLf(text) {
  return String(text ?? '').replace(/\r\n/g, '\n').replace(/\r/g, '\n');
}

function findFile(files, path) {
  if (!Array.isArray(files)) return null;
  return files.find((file) => file && file.path === path) ?? null;
}

function sharedPaths(files) {
  if (!Array.isArray(files)) return [];
  return files
    .map((file) => (file && typeof file.path === 'string' ? file.path : ''))
    .filter((path) => path.startsWith('shared/'));
}

function hashesDiffer(left, right) {
  return String(left ?? '').toLowerCase() !== String(right ?? '').toLowerCase();
}

/**
 * Compares the shown run's recorded source with the current scoped source.
 *
 * @param {{workspacePath: string, files: object[]}|null} runSource the run's recorded source
 *   (GET /api/runs/{id}/source); null when the run recorded none
 * @param {{path: string, files: object[]}|null} currentState the current scoped state
 *   (GET /api/workspace/source-state, plus the texts the page has loaded)
 * @param {Object<string, string>|Map<string, string>|null} unsavedCode the current editor text
 *   of each file with unsaved edits, keyed by workspace path
 * @returns {{status: 'current'|'outdated'|'unknown', reason: string|null, changedFiles: string[]}}
 */
export function compareCode(runSource, currentState, unsavedCode) {
  if (!runSource || typeof runSource.workspacePath !== 'string' || !Array.isArray(runSource.files)) {
    return { status: 'unknown', reason: 'the run recorded no source to compare against', changedFiles: [] };
  }
  if (!currentState || typeof currentState.path !== 'string' || !Array.isArray(currentState.files)) {
    return { status: 'unknown', reason: 'the current source state is unavailable', changedFiles: [] };
  }
  const dirty = unsavedCode instanceof Map ? unsavedCode : new Map(Object.entries(unsavedCode ?? {}));
  const changedFiles = [];
  const markChanged = (path) => {
    if (!changedFiles.includes(path)) changedFiles.push(path);
  };

  // Pairs: the selected file by role, then every shared path on either side, then any other
  // recorded file (defensive: the compiled set is the selected file plus shared/**).
  const pairs = [[runSource.workspacePath, currentState.path]];
  const shared = new Set([...sharedPaths(runSource.files), ...sharedPaths(currentState.files)]);
  for (const path of [...shared].sort()) pairs.push([path, path]);
  for (const file of runSource.files) {
    const path = file && file.path;
    if (typeof path === 'string' && path !== runSource.workspacePath && !path.startsWith('shared/')) {
      pairs.push([path, path]);
    }
  }

  for (const [runPath, currentPath] of pairs) {
    const runFile = findFile(runSource.files, runPath);
    const currentFile = findFile(currentState.files, currentPath);
    if (!runFile && !currentFile) continue;
    if (!runFile || !currentFile) {
      markChanged(currentPath);
      continue;
    }
    const unsavedText = dirty.get(currentPath);
    if (unsavedText !== undefined && unsavedText !== null) {
      // Unsaved edits: a run now would save this text first, so compare it with the run's
      // recorded text. Without a recorded text the safe answer is 'changed'.
      if (typeof runFile.text !== 'string'
        || normalizeLf(unsavedText) !== normalizeLf(runFile.text)) {
        markChanged(currentPath);
      }
      continue;
    }
    if (runFile.sourceHash && currentFile.sourceHash) {
      if (hashesDiffer(runFile.sourceHash, currentFile.sourceHash)) markChanged(currentPath);
    } else if (typeof runFile.text === 'string' && typeof currentFile.text === 'string') {
      if (normalizeLf(runFile.text) !== normalizeLf(currentFile.text)) markChanged(currentPath);
    } else {
      markChanged(currentPath);
    }
  }

  if (changedFiles.length > 0) {
    return { status: 'outdated', reason: null, changedFiles };
  }
  return { status: 'current', reason: null, changedFiles: [] };
}

function normalizeSymbols(symbols) {
  if (!Array.isArray(symbols)) return '';
  const seen = new Set();
  const normalized = [];
  for (const symbol of symbols) {
    const text = String(symbol ?? '').trim();
    if (text === '') continue;
    const key = text.toLowerCase();
    if (seen.has(key)) continue;
    seen.add(key);
    normalized.push(key);
  }
  normalized.sort();
  return normalized.join(',');
}

function numberField(left, right) {
  const a = left === null || left === undefined || left === '' ? null : left;
  const b = right === null || right === undefined || right === '' ? null : right;
  if (a === null && b === null) return true;
  if (a === null || b === null) return false;
  const na = Number(a);
  const nb = Number(b);
  if (Number.isFinite(na) && Number.isFinite(nb)) return na === nb;
  return String(a).trim() === String(b).trim();
}

function textField(left, right) {
  return String(left ?? '').trim() === String(right ?? '').trim();
}

function parametersEqual(left, right) {
  const a = left && typeof left === 'object' ? left : {};
  const b = right && typeof right === 'object' ? right : {};
  const aKeys = Object.keys(a).sort();
  const bKeys = Object.keys(b).sort();
  if (aKeys.join('') !== bKeys.join('')) return false;
  return aKeys.every((key) => String(a[key] ?? '').trim() === String(b[key] ?? '').trim());
}

const NumberFields = ['startingCapital', 'marginFactor', 'sizerAmount', 'commissionPerShare', 'slippagePercent'];
const TextFields = ['resolution', 'startDate', 'endDate', 'sizer'];

/**
 * Compares the shown run's recorded settings with the current settings (saved values plus any
 * unsaved form edits — the page passes the form state, so unsaved edits are included).
 *
 * @param {object|null} runSettings the run's settings in the settings-API shape
 * @param {object|null} currentSettings the current settings in the same shape
 * @returns {{status: 'current'|'outdated'|'unknown', reason: string|null, changed: boolean, fields: string[]}}
 */
export function compareSettings(runSettings, currentSettings) {
  if (!runSettings || typeof runSettings !== 'object') {
    return { status: 'unknown', reason: 'the run recorded no settings to compare against', changed: false, fields: [] };
  }
  if (!currentSettings || typeof currentSettings !== 'object') {
    return { status: 'unknown', reason: 'the current settings are unavailable', changed: false, fields: [] };
  }
  const fields = [];
  if (normalizeSymbols(runSettings.symbols) !== normalizeSymbols(currentSettings.symbols)) fields.push('symbols');
  for (const field of TextFields) {
    if (!textField(runSettings[field], currentSettings[field])) fields.push(field);
  }
  for (const field of NumberFields) {
    if (!numberField(runSettings[field], currentSettings[field])) fields.push(field);
  }
  if (!parametersEqual(runSettings.parameters, currentSettings.parameters)) fields.push('parameters');
  return fields.length === 0
    ? { status: 'current', reason: null, changed: false, fields: [] }
    : { status: 'outdated', reason: null, changed: true, fields };
}

/**
 * The whole badge: code and settings compared, with which of the two changed.
 *
 * @param {{source: object|null, settings: object|null}} run the shown run's recorded source and settings
 * @param {{state: object|null, settings: object|null, unsavedCode: Object<string, string>|Map|null}} current
 * @returns {{code: object, settings: object, outdated: boolean}}
 */
export function outdated(run, current) {
  const code = compareCode(run?.source ?? null, current?.state ?? null, current?.unsavedCode ?? null);
  const settings = compareSettings(run?.settings ?? null, current?.settings ?? null);
  return {
    code,
    settings,
    outdated: code.status === 'outdated' || settings.status === 'outdated'
  };
}
