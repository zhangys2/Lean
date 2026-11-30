import { pathToFileURL } from 'node:url';

const [baseUrl, origin, csrfCookie, editorModule] = process.argv.slice(2);
if (!baseUrl || !origin || !csrfCookie || !editorModule) {
  throw new Error('Expected host URL, origin, CSRF cookie, and editor module path.');
}

globalThis.document = { cookie: csrfCookie };
const nativeFetch = globalThis.fetch;
globalThis.fetch = (url, init = {}) => {
  const headers = new Headers(init.headers || {});
  if (init.credentials === 'same-origin') headers.set('cookie', csrfCookie);
  if (['PUT', 'POST'].includes(String(init.method || 'GET').toUpperCase())) headers.set('origin', origin);
  return nativeFetch(url, { ...init, headers });
};

const { createApi } = await import(pathToFileURL(editorModule).href);
const api = createApi(new URL('/api/editor', baseUrl).href);
const file = await api.getFile('AlphaOne.cs');
const saved = await api.putFile(file.path, `${file.text}// saved by editor client\n`, file.sourceHash);
if (saved.path !== 'AlphaOne.cs' || !saved.sourceHash) {
  throw new Error('The editor client did not receive the saved file response.');
}

const compiled = await api.compile();
if (!compiled.success) {
  throw new Error(`The editor client compile failed: ${JSON.stringify(compiled.diagnostics)}`);
}

console.log('Editor client PUT and POST passed against the CSRF-protected host.');
