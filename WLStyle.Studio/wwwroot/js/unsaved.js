// The unsaved-state store of the workspace page: the unsaved code and settings of every
// strategy the reader has opened, kept while switching strategies so nothing is lost, and
// marked so the tree can show which strategies carry unsaved work. Pure: no DOM, no fetch —
// the node test drives every rule here directly.
//
// One strategy is open at a time, but the store is keyed by strategy path, so switching away
// and back finds the unsaved work exactly as it was left. Code is tracked per file (the editor
// holds one model per file); settings are tracked as the form values against the values last
// loaded or saved. Dirty means "differs from the saved state": code text unequal to the saved
// text, settings unequal by deep comparison.

/** Deep equality for plain JSON-shaped values (settings forms). */
export function deepEqual(left, right) {
  if (left === right) return true;
  if (typeof left !== typeof right) return false;
  if (left === null || right === null) return false;
  if (typeof left !== 'object') return false;
  if (Array.isArray(left) !== Array.isArray(right)) return false;
  if (Array.isArray(left)) {
    return left.length === right.length && left.every((value, index) => deepEqual(value, right[index]));
  }
  const leftKeys = Object.keys(left);
  const rightKeys = Object.keys(right);
  if (leftKeys.length !== rightKeys.length) return false;
  return leftKeys.every((key) => Object.prototype.hasOwnProperty.call(right, key)
    && deepEqual(left[key], right[key]));
}

/**
 * @returns {{
 *   setCode: (strategyPath: string, filePath: string, text: string, savedText: string) => void,
 *   codeText: (strategyPath: string, filePath: string) => string|undefined,
 *   savedCodeText: (strategyPath: string, filePath: string) => string|undefined,
 *   isCodeDirty: (strategyPath: string, filePath: string) => boolean,
 *   dirtyCodePaths: (strategyPath: string) => string[],
 *   clearCode: (strategyPath: string, filePath: string) => void,
 *   setSettings: (strategyPath: string, values: object, savedValues: object) => void,
 *   settings: (strategyPath: string) => {values: object, savedValues: object}|null,
 *   isSettingsDirty: (strategyPath: string) => boolean,
 *   clearSettings: (strategyPath: string) => void,
 *   isDirty: (strategyPath: string) => boolean,
 *   dirtyStrategies: () => string[],
 *   drop: (strategyPath: string) => void,
 *   move: (fromPath: string, toPath: string) => void,
 *   clear: () => void
 * }}
 */
export function createUnsavedStore() {
  const strategies = new Map();

  function bucket(strategyPath) {
    let entry = strategies.get(strategyPath);
    if (!entry) {
      entry = { code: new Map(), settings: null };
      strategies.set(strategyPath, entry);
    }
    return entry;
  }

  function prune(strategyPath) {
    const entry = strategies.get(strategyPath);
    if (!entry) return;
    const anyCode = [...entry.code.values()].some((code) => code.text !== code.savedText);
    if (!anyCode && !entry.settings) strategies.delete(strategyPath);
    else if (!anyCode && entry.settings && deepEqual(entry.settings.values, entry.settings.savedValues)) {
      strategies.delete(strategyPath);
    }
  }

  return {
    setCode(strategyPath, filePath, text, savedText) {
      bucket(strategyPath).code.set(filePath, { text, savedText });
      prune(strategyPath);
    },
    codeText(strategyPath, filePath) {
      return strategies.get(strategyPath)?.code.get(filePath)?.text;
    },
    savedCodeText(strategyPath, filePath) {
      return strategies.get(strategyPath)?.code.get(filePath)?.savedText;
    },
    isCodeDirty(strategyPath, filePath) {
      const code = strategies.get(strategyPath)?.code.get(filePath);
      return Boolean(code) && code.text !== code.savedText;
    },
    dirtyCodePaths(strategyPath) {
      const entry = strategies.get(strategyPath);
      if (!entry) return [];
      return [...entry.code.entries()]
        .filter(([, code]) => code.text !== code.savedText)
        .map(([filePath]) => filePath);
    },
    clearCode(strategyPath, filePath) {
      const entry = strategies.get(strategyPath);
      if (!entry) return;
      entry.code.delete(filePath);
      prune(strategyPath);
    },
    setSettings(strategyPath, values, savedValues) {
      bucket(strategyPath).settings = { values, savedValues };
      prune(strategyPath);
    },
    settings(strategyPath) {
      return strategies.get(strategyPath)?.settings ?? null;
    },
    isSettingsDirty(strategyPath) {
      const settings = strategies.get(strategyPath)?.settings;
      return Boolean(settings) && !deepEqual(settings.values, settings.savedValues);
    },
    clearSettings(strategyPath) {
      const entry = strategies.get(strategyPath);
      if (!entry) return;
      entry.settings = null;
      prune(strategyPath);
    },
    isDirty(strategyPath) {
      const entry = strategies.get(strategyPath);
      if (!entry) return false;
      return [...entry.code.values()].some((code) => code.text !== code.savedText)
        || (entry.settings !== null && !deepEqual(entry.settings.values, entry.settings.savedValues));
    },
    dirtyStrategies() {
      return [...strategies.keys()].filter((path) => this.isDirty(path)).sort();
    },
    drop(strategyPath) {
      strategies.delete(strategyPath);
    },
    /**
     * Moves one strategy's unsaved state to a new path (a rename): the bucket key and the code
     * entry of the renamed file itself follow; entries of other files (shared/**) keep their
     * paths. When the target already holds unsaved state, the code entries merge and the moving
     * settings win (they are the ones the reader was just editing).
     */
    move(fromPath, toPath) {
      if (!fromPath || !toPath || fromPath === toPath) return;
      const entry = strategies.get(fromPath);
      if (!entry) return;
      strategies.delete(fromPath);
      const code = new Map();
      for (const [filePath, value] of entry.code) {
        code.set(filePath === fromPath ? toPath : filePath, value);
      }
      const target = strategies.get(toPath);
      if (target) {
        for (const [filePath, value] of code) target.code.set(filePath, value);
        if (entry.settings) target.settings = entry.settings;
      } else {
        strategies.set(toPath, { code, settings: entry.settings });
      }
    },
    clear() {
      strategies.clear();
    }
  };
}
