# Optimizer results viewer module

Read-only front-end for existing optimizer output. It never launches an optimization.

```html
<link rel="stylesheet" href="/css/studio.css">
<link rel="stylesheet" href="/optimizer/optimizer.css">
<div id="optimizer-root"></div>
<script type="module">
  import { mountOptimizer } from '/optimizer/optimizer.js';
  const controller = await mountOptimizer(document.getElementById('optimizer-root'));
  // controller.choose(id), controller.document, controller.destroy()
</script>
```

The shell's Optimizer tab should call `mountOptimizer` once and keep the returned controller.
The module uses only:

- `GET /api/optimizations`
- `GET /api/optimizations/{id}`
- `GET /api/optimizations/{id}/table?offset=...&limit=...`

Producer ranks are displayed unchanged. Failed, infeasible and out-of-sample rows are flagged
and always sorted below usable candidates, so they are never ranked first. Walk-forward
in-sample and out-of-sample values stay in separate labelled columns. The 2-D grid is rendered
only when two axes have usable numeric values across successful candidates; an empty cell is
shown as "missing", never as zero.

Host integration note: `StudioHost.Build` must call `app.MapOptimizationsEndpoints()` once for
these endpoints to be routed. That one-line registration lives outside this ticket's owned paths.
