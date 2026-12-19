# Studio editor module

Static ES module for the strategy editor. No build step, no framework, no CDN.

## Mounting from a host page

```html
<link rel="stylesheet" href="/editor/editor.css">
<div id="editor-root"></div>
<script type="module">
  import { mountEditor } from '/editor/editor.js';
  const controller = await mountEditor(document.getElementById('editor-root'));
  // controller.destroy() when the host view is torn down.
</script>
```

`mountEditor(host, options)` options:

- `apiBase` — API root, default `/api/editor`.
- `api` — custom API object, overriding `apiBase`.
- `fixture` — force the in-browser mock; otherwise `?fixture=1` enables it.
- `readOnly` — force read-only mode.

The returned controller exposes `editor`, `api`, `refresh()`, `destroy()` and
`getSourceHash()` (the last source hash accepted by the server or mock).

## API used

- `GET /api/editor/files`
- `GET /api/editor/files/{path}` → `{ path, text, sourceHash }`
- `PUT /api/editor/files/{path}` with `{ text, baseSourceHash }` → `{ sourceHash }` or `409`
- `POST /api/editor/compile` → `{ sourceHash, success, durationMs, diagnostics }`

A `409` on save shows a conflict notice and keeps the local draft; it never
retries or overwrites the server copy. Diagnostics are rendered as a list that
jumps to the file/line/column and are also installed as Monaco markers.
Strategy code is displayed with a plain unsandboxed-code notice. On narrow
screens the editor starts read-only; an "Editing enabled" toggle can re-enable
editing.

## Local try-out

For an isolated try-out, mount this module from a test host with `fixture: true`.
The mock serves one C# file with a missing semicolon and returns a location-aware
`CS1002` diagnostic until it is fixed. The former `/editor/index.html?fixture=1`
URL now redirects to Workspace. Do not use `?fixture=1` on Workspace as a complete
mock: editor, trades and curve reads use the in-browser sample while strategy and
run-document calls can remain live, and the sample URL is relative to `/workspace/`.

Monaco provenance is recorded in `../vendor/monaco/ORIGIN.md`.
