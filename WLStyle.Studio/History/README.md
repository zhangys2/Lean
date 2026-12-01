# Studio run history: list, compare and delete

`/history/` and `/api/history*` read result folders under the configured results root through A2's
importer. Listing and comparing never write a file.

## Delete

Deleting takes two steps, and both pass A1's origin/CSRF/session gate:

1. `POST /api/history/{id}/delete-token` returns a single-use token that lives for two minutes. It
   is bound to the run id, the canonical path, a whole-run fingerprint, and the authenticated
   session (remote mode) or the empty local session binder.
2. `DELETE /api/history/{id}` with the token in the `X-Confirm-Token` header, never in the URL.

Only these folders count as runs:

- a P5-B owned run: an empty `.run-owned` sentinel and a `manifest.json` whose `id` is the folder
  name and whose `status` is `completed`, `failed`, `cancelled` or `interrupted`;
- a folder without a sentinel that A2 imports as a `Completed` Lean result.

Every other folder gives 404 `not-a-run`. This includes hidden folders, `.studio-trash`, and
the P5-B results-root lease file `.studio-runner.lock`. History never lists, compares,
fingerprints or deletes that lock (or any other `.`-prefixed results-root child).

A delete is **one** `renameat2(RENAME_NOREPLACE)`. It moves the run directory into
`<results>/.studio-trash/<id>-<utc>-<random>/`, relative to opened handles of the results root and
the trash. Studio never copies, purges or recursively removes anything.

### Emptying the trash is the operator's job

Studio never lists, compares or empties `.studio-trash`. Retired runs stay there until an operator
removes them by hand, for example:

```bash
ls -la <results>/.studio-trash/
rm -rf --one-file-system <results>/.studio-trash/<entry>
```

Check each entry before you remove it. Nothing in Studio depends on the trash's contents.

### Refusals

Every refusal uses the history error shape: `{"error": code, "reason": text, "id": id}`.

| Status | Code | Meaning |
|---|---|---|
| 400 | `Path rejected.` | The run, or something inside it, is a symlink, a special file, or a hard-linked regular file (`st_nlink > 1`). |
| 400 | `confirmation token required` | The `X-Confirm-Token` header is absent. |
| 400 | `invalid filter` | A compare query is malformed, or either equity curve exceeds the compare join budget (narrow `from`/`to`). |
| 403 | `invalid confirmation token` | The token is present but malformed, unknown, expired, already used, issued for another run, or bound to another session. It is checked before any run I/O. |
| 404 | `not found` / `not-a-run` | The folder doesn't exist, or it isn't a run as defined above. |
| 409 | `run-active` | An owned manifest isn't terminal, or is missing or invalid. Or an imported result isn't completed, a live process holds a path in the run, or another delete holds the per-run gate. |
| 409 | `run-active-unknown` | The `/proc` scan couldn't finish. An incomplete scan never counts as clear. |
| 409 | `run-changed` | The inventory, file contents or directory identity changed after confirmation, or at the rename boundary. |
| 409 | `trash-unavailable` | The trash isn't a private, user-owned directory on the run's filesystem. Or the rename failed with `EXDEV`/`EBUSY`, or the platform isn't Linux x86-64/arm64. Nothing is moved or copied. |
| 413 | `run-too-large` | The run exceeds the delete budget: 4,096 entries, depth 16, or 256 MiB hashed. |

After the token is consumed, any refusal needs a fresh confirmation.

### What the activity check can and can't establish

The `/proc` scan compares the cwd and every open descriptor of each process with the exact run
directory and every path beneath it. If something it is entitled to read can't be read, the scan
is incomplete and refuses the delete. The kernel hides the cwd and descriptors of other users'
processes, and of this user's non-dumpable processes (for example `ssh-agent`), and returns
`EACCES`. Those processes are counted as uninspectable and logged; they don't block the delete. No
scan can exclude a writer that opens the run after the scan. P5-B's terminal manifest is the
coordination contract for runs that Studio owns.

Kernel `readlink` targets ending in ` (deleted)` are checked via the open `/proc/.../fd/N` or
`/proc/.../cwd` link count (`st_nlink`, opened with `O_PATH`): an unlinked child or unlinked cwd
subdir (desktop indexers, a shell still `cd`'d there) does not block delete; a live file or
directory whose name ends with that suffix still does. The process scan fails closed under `/proc`
races or load: a delete can be refused with `run-active-unknown`; retry.

### Fingerprint is a best-effort stale-confirmation guard

Delete is a move into `.studio-trash`, never a purge. The whole-run fingerprint confirms the
inventory has not changed between the token and the `renameat2`; after the move, Studio
re-fingerprints the trash entry and restores with `RENAME_NOREPLACE` when the old name is free (or
names the retained trash entry when it is not). No code can freeze a writer that already holds an
open writable fd: such a process can rewrite the trashed copy after a matching post-move capture.
Regular files with `st_nlink > 1` are refused so an external hard-link alias is not an invisible
writer path. Treat the fingerprint as a stale-confirmation guard, not a lock.

### Known limits (compare)

`GET /api/history/compare` applies `from`/`to` when building the join index and refuses more than
`MaxCompareIndexedPoints` (100,000) retained timestamps per side. The ScoreCard equity artifact is
still fully deserialized by A2's importer first (default row cap 1,000,000 per curve) on the
request thread; windowing while reading that JSON is not implemented. This is a local single-user
tool bounded by that importer limit. Only the `equityAndDrawdownCurve` coverage row's
sample count, first/last times, and `TIME_RANGE_MISMATCH` use the windowed join index;
the `closedTrades`, `leanStatistics`, `wlStatistics`, `parameters`, and `configuration`
rows report full (unwindowed) counts.

### Known limits (delete tests on a desktop)

On a developer box with a desktop file indexer (for example GNOME `localsearch-3`),
`FlatOverBudgetInventoryIsRefusedAsTooLarge` can fail about 1 in 15 full Studio suite runs because
the indexer briefly holds a run file open and the `/proc` scan reports `run-active`. Rerun the
test or the suite; this is an environment flake, not a delete-path regression.
