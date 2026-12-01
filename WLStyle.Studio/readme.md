# WLStyle Studio

Local, single-user research host for WLStyle strategies: a read-only results viewer, a backtest
runner, an optimizer viewer, a strategy editor and run history. It binds to loopback only and never
loads a strategy assembly into the host process.

## Capability declaration (P5-G)

An opt-in capability (`wl-symbols`, `wl-sizer` / `wl-sizer-amount`) is **declared on the strategy
itself** with a small additive attribute (`WLStudioCapabilitiesAttribute`) in the engine assembly,
because there is **no engine-emitted shared contract file yet**. The catalog reads that attribute
with `System.Reflection.Metadata` from the strategy DLL next to the configured launcher — no
`Assembly.Load`, no execution, no IL decoding. A missing/unreadable DLL, a missing attribute, a
`BadImageFormatException` or a version mismatch fails **closed** to **`unknown`**: the opt-in keys
are not offered. The six base keys are advertised only when the engine build satisfies the P5-G
adapter contract. **Lean stays authoritative at runtime**: it still rejects a supplied key the running
strategy does not honour. The run view shows the **catalog universe, not manifest text**: symbols,
traded symbols and the recorded `wl-symbols` value are projected only against the catalog fixed set, so
a forged manifest cannot choose its own universe.

### Limits of the declaration check

- The strategy and engine assemblies are read with a **64 MiB ceiling** (`StudioCapabilityReader.MaxAssemblyBytes`); a larger file is treated as unreadable and fails closed to `unknown`.
- A start request body is capped at **6.3 MB** (`BacktestsEndpoints.MaxBodyBytes`), also for chunked bodies.
- The engine DLL is **re-verified by digest at launch**; a replacement between that check and the child's load is not excluded. This is a same-user local race on a single-user tool, and running the launcher from a pinned copy of the tree is deliberately not done.
- Chart artifacts are opened only as regular files inside the run's chart folder; symlinks, FIFOs, devices and sockets are refused. A **hard link** to another file is not detected and is served under its in-folder name. The regular-file check can race another process that swaps the entry for a FIFO before the descriptor is opened, so the open may block before containment is verified. The non-Linux, non-Windows fallback checks file attributes only, so it does not prove the entry is a regular file.

## Tests

The real-engine integration tests are **not hermetic**: they need the checkout's **Release** artifacts
(`Launcher/bin/Release/QuantConnect.Lean.Launcher.dll`, `QuantConnect.Algorithm.CSharp.dll` and its
pdb) and the local market `Data/` tree. Build the solution in Release and keep the data folder in
place before running the Studio suite.