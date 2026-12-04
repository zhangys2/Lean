let generation = 0;

export class StaleSessionRequestError extends Error {
  constructor() {
    super('The session changed while this request was in flight.');
    this.name = 'StaleSessionRequestError';
  }
}

export function captureSessionGeneration() {
  return generation;
}

export function isSessionCurrent(requestGeneration) {
  return requestGeneration === generation;
}

export function assertSessionCurrent(requestGeneration) {
  if (!isSessionCurrent(requestGeneration)) throw new StaleSessionRequestError();
}

export async function fetchInSession(url, options) {
  const requestGeneration = captureSessionGeneration();
  const response = await fetch(url, options);
  assertSessionCurrent(requestGeneration);
  return { response, requestGeneration };
}

export function announceAuthRequired(url, requestGeneration) {
  assertSessionCurrent(requestGeneration);
  if (typeof window !== 'undefined') {
    window.dispatchEvent(new CustomEvent('studio:auth-required', { detail: { url } }));
  }
}

export function markAuthenticated() {
  generation++;
  if (typeof window !== 'undefined') {
    window.dispatchEvent(new CustomEvent('studio:authenticated'));
  }
}

export function isStaleSessionRequest(error) {
  return error instanceof StaleSessionRequestError;
}
