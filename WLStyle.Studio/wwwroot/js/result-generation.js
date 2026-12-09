// The result on screen, as a generation every load can be checked against.
//
// A view starts reading a result's artifacts, the reader switches result before the read answers,
// and the answer then describes a run nobody is looking at. Each view captures `resultGeneration()`
// before it starts and compares it before it publishes anything; the app bumps the generation when a
// result load begins, so a response from the previous result is simply dropped. One counter for the
// whole page, so every view checks the same thing.

let generation = 0;
let resultId = '';

/**
 * Marks the start of a result load. Every read that started under an earlier generation describes a
 * result the page has left.
 *
 * @param {string} id the result the page is about to show, '' for none
 * @returns {number} the generation that load's responses belong to
 */
export function beginResultLoad(id) {
  generation += 1;
  resultId = id || '';
  return generation;
}

/** The generation of the result currently on screen: capture it before an await, check it after. */
export function resultGeneration() {
  return generation;
}

/** The result currently on screen, '' when none is loaded. */
export function currentResultId() {
  return resultId;
}

/**
 * True while the result a read was started for is still the one on screen.
 *
 * @param {number} captured a generation taken from `resultGeneration()`
 * @param {string} [id] the result id that read was started for, when the caller knows it
 */
export function isCurrentResult(captured, id) {
  if (captured !== generation) return false;
  return id === undefined || (id || '') === resultId;
}
