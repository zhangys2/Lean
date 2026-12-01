# WLStyle Studio

Local, single-user research host for WLStyle strategies: a read-only results viewer, a backtest
runner, an optimizer viewer, a strategy editor and run history. It binds to loopback only and never
loads a strategy assembly into the host process.

## Capability declaration (P5-G)

An opt-in capability (`wl-symbols`, `wl-sizer` / `wl-sizer-amount`) is **declared by a build-bound
declaration authored alongside the strategy**, because there is **no engine-emitted shared contract
file yet**. The catalog reads that declaration (and the engine build's metadata) without executing
user code and without decoding IL. Anything not declared is reported as **`unknown`** and is never
guessed; the six base keys are advertised only when the configured engine build satisfies the P5-G
adapter contract. **Lean stays authoritative at runtime**: it still rejects a supplied key the running
strategy does not honour.

## Tests

The real-engine integration tests are **not hermetic**: they need the checkout's **Release** artifacts
(`Launcher/bin/Release/QuantConnect.Lean.Launcher.dll`, `QuantConnect.Algorithm.CSharp.dll` and its
pdb) and the local market `Data/` tree. Build the solution in Release and keep the data folder in
place before running the Studio suite.