# Vendored dependency: Monaco Editor

- **Version:** 0.58.0 (authoritative: `package.json` in the npm package). The
  `min/vs/loader.js` banner still carries an older upstream development
  version string; that banner is not the package version.
- **License:** MIT. The upstream notice is preserved verbatim in `LICENSE`
  next to this file ("The MIT License (MIT), Copyright (c) 2016 - present
  Microsoft Corporation").
- **Download source:** npm registry tarball
  `https://registry.npmjs.org/monaco-editor/-/monaco-editor-0.58.0.tgz`
  (registry metadata: `https://registry.npmjs.org/monaco-editor/latest`,
  `"license": "MIT"`).
- **Integrity:** npm `dist.shasum` (SHA-1) `d0d8b439b377c46829daf1cf7a06510c7afcabb2`;
  local SHA-256 of the downloaded tarball
  `253af1cef64c21ada6743ab7b6786116fa00e30a0a42107f860e7a745d0ebfde`.
- **Downloaded:** 2026-11-29.
- **Vendored files:** the complete `min/vs` tree from that tarball (142 files,
  about 18 MB), including `loader.js`, `editor/editor.main.js`,
  `editor/editor.main.css`, the `basic-languages` contribution, the C# token
  chunk, the TypeScript contribution, locale data and the hashed worker/asset
  chunks. Keeping the full tree avoids broken lazy AMD loads; there is no
  build or transpilation step.
- **Runtime:** no CDN is contacted. The editor module loads
  `min/vs/loader.js` locally and configures the AMD `vs` path to this
  directory. Worker assets are served from `min/vs/assets/`.
- **Clean-room:** Monaco is an independently licensed editor component; no
  product-specific names, icons, screenshots or assets are included.
