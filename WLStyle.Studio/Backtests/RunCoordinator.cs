using System.Diagnostics;
using System.Text;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.ResultImport;
using QuantConnect.WLStyle.Studio.Security;
using WLStyle.Studio.Editor;
using RunFingerprint = QuantConnect.WLStyle.Studio.History.RunFingerprint;

namespace QuantConnect.WLStyle.Studio.Backtests;

public enum CancelOutcome { Accepted, AlreadyAccepted, AlreadyTerminal, NotFound, PersistenceFault }

/// <summary>A cancel decision and the status taken under the same lock as that decision.</summary>
public sealed record CancelResult(CancelOutcome Outcome, string Status);

public sealed class SettingsRejectedException : ArgumentException
{
    public SettingsRejectedException(IReadOnlyList<ValidationError> errors) : base("Settings validation failed.")
    {
        Errors = errors;
    }

    public IReadOnlyList<ValidationError> Errors { get; }
}

public sealed class RunActiveException : InvalidOperationException
{
    public RunActiveException() : base("Another backtest is active.")
    {
    }
}

public sealed class RunnerUnavailableException : InvalidOperationException
{
    public RunnerUnavailableException() : base("The runner is not accepting runs.")
    {
    }
}

/// <summary>Admission is closed until restart or operator action (persistence fault, unverified reap).</summary>
public sealed class RunnerQuarantinedException : InvalidOperationException
{
    public RunnerQuarantinedException(string code) : base("The runner is quarantined.")
    {
        Code = code;
    }

    public string Code { get; }
}

/// <summary>The configured build has no pdb, so Lean would not load the snapshot's own bytes.</summary>
public sealed class BuildUnverifiableException : InvalidOperationException
{
    public BuildUnverifiableException() : base("The configured build cannot be loaded from its snapshot.")
    {
    }
}

public sealed class BuildChangedException : InvalidOperationException
{
    public BuildChangedException(string id) : base("The configured build changed after validation.")
    {
        Id = id;
    }

    public string Id { get; }
}

/// <summary>
/// Host-owned runner.
/// <list type="bullet">
/// <item>Admission: one lock covers the "is a run active" check and the reservation of the slot.</item>
/// <item>Per run, one gate linearizes cancel acceptance, the final may-launch check together with
/// process creation, every manifest write, and the durable terminal write. The slot is released
/// only after that terminal manifest is on disk.</item>
/// <item>Teardown is owned by the worker, which reaps the whole tree before any terminal state.</item>
/// </list>
/// The constructor does no disk I/O; <see cref="Open"/> reconciles, and is called only after the
/// hosted service holds the results-root lease.
/// </summary>
public sealed class RunCoordinator
{
    private readonly RunStore _store;
    private readonly BacktestRunOptions _options;
    private readonly StrategyCatalog _catalog;
    private readonly RunConfigWriter _configWriter;
    private readonly ResultImporter _importer;
    private readonly RootedPathResolver _resolver;
    private readonly ILogger _log;

    private readonly object _admission = new();
    private readonly List<Task> _workers = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _projectionLogged = new();
    private RunState _current;
    private RunState _quarantine;
    private string _quarantineCode;
    private bool _opened;
    private bool _stopping;

    public RunCoordinator(StudioRootPaths roots, RootedPathResolver resolver,
        BacktestRunOptions options, ResultImporter importer, ILogger<RunCoordinator> logger = null)
    {
        ArgumentNullException.ThrowIfNull(roots);
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _importer = importer ?? throw new ArgumentNullException(nameof(importer));
        _log = (ILogger)logger ?? NullLogger.Instance;
        _store = new RunStore(roots, resolver, options.MaxEventCount);
        _catalog = new StrategyCatalog(roots, resolver, options);
        _configWriter = new RunConfigWriter(roots, resolver, options);
    }

    /// <summary>Test seam awaited by the runner outside every lock (admit, prelaunch, launch, postexit, preimport, precommit).</summary>
    public Func<string, Task> Gate { get; set; }

    /// <summary>
    /// Test seam invoked synchronously at the run gate: "cancel-wait", "launch-wait" and
    /// "commit-wait" immediately before the gate is taken, "cancel" and "commit" while it is held.
    /// </summary>
    public Action<string> LockedGate { get; set; }

    /// <summary>Test seam for process supervision faults ("root-pidfd", "pidfd-open", "not-gone").</summary>
    public Func<string, bool> ProcessFault { get; set; }

    /// <summary>Test seam for manifest persistence faults ("write", "rename", "sync").</summary>
    public Func<string, bool> PersistFault
    {
        get => _store.FaultSeam;
        set => _store.FaultSeam = value;
    }

    /// <summary>Fixed code while admission is quarantined; null when runs are admitted.</summary>
    public string QuarantineCode
    {
        get
        {
            lock (_admission)
            {
                return _quarantineCode;
            }
        }
    }

    public StrategyCatalog Catalog => _catalog;

    /// <summary>True while a run holds the admission slot; checked before a workspace compile.</summary>
    public bool HasActiveRun
    {
        get
        {
            lock (_admission)
            {
                return _current != null;
            }
        }
    }

    public RootedPathResolver Resolver => _resolver;

    /// <summary>Reconciles nonterminal manifests as interrupted. The caller must hold the root lease.</summary>
    public int Open()
    {
        lock (_admission)
        {
            if (_opened || _stopping)
            {
                throw new InvalidOperationException("The runner was already opened or stopped.");
            }
        }
        // Fail closed before reconcile: a nondurable reap-timeout leaves a nonterminal manifest
        // without Recovery. Reconstruct ownership from the run id and refuse admission while any
        // process still carries that exact marker.
        var liveBeforeReconcile = _store.List().Any(manifest =>
            !RunStatus.IsTerminal(manifest.Status)
            && ChildProcess.AnyLiveMember(ChildProcess.MarkerVariable + "=" + manifest.Id));
        var changed = _store.Reconcile();
        // After reconcile: interrupted runs with a live marker, plus durable reap-timeout recovery.
        // Recovery.ProcessGroup is tested with the literal ESRCH rule (zombies still count).
        var orphaned = liveBeforeReconcile || _store.List().Any(manifest =>
            (manifest.Status == RunStatus.Interrupted
                && ChildProcess.AnyLiveMember(ChildProcess.MarkerVariable + "=" + manifest.Id))
            || (manifest.Recovery != null
                && manifest.FailureCode == FailureCodes.ReapTimeout
                && (ChildProcess.AnyLiveMember(manifest.Recovery.Marker)
                    || ChildProcess.GroupExists(manifest.Recovery.ProcessGroup))));
        lock (_admission)
        {
            _opened = !_stopping;
            if (orphaned)
            {
                _quarantineCode = FailureCodes.ReapTimeout;
            }
        }
        return changed;
    }

    public IReadOnlyList<RunManifest> List() => _store.List();

    /// <summary>The manifest of this run folder; a manifest naming another run is not served.</summary>
    public RunManifest Get(string id)
    {
        if (!_store.Exists(id))
        {
            return null;
        }
        var manifest = _store.Load(id);
        return string.Equals(manifest.Id, id, StringComparison.Ordinal) ? manifest : null;
    }

    /// <summary>
    /// Browser projection of one run. The active run in persistence fault is projected from its
    /// in-memory record with the fixed persistence-fault overlay, whatever the disk currently shows.
    /// </summary>
    public RunView View(string id)
    {
        try
        {
            var active = ActiveState(id);
            if (active != null)
            {
                var (faulted, held) = DurabilityDecision(active);
                if (faulted)
                {
                    return RunView.From(held, id, Context(), true);
                }
                if (held != null)
                {
                    // Committing: the rename may be visible before it is durable, so the last
                    // nonterminal record is reported until the commit outcome is known.
                    return RunView.From(held, id, Context(), false);
                }
                // Test seam between the active-state check and the disk read.
                LockedSeam("view-checked");
            }
            var manifest = Get(id);
            if (active != null)
            {
                // Re-evaluate under the run gate after the read. A commit can begin between the
                // state check and the disk read, making a terminal manifest visible before it is
                // durable; hold the prior state until the durable decision is known.
                var (faulted, held) = DurabilityDecision(active);
                if (faulted)
                {
                    return RunView.From(held, id, Context(), true);
                }
                if (held != null)
                {
                    return RunView.From(held, id, Context(), false);
                }
            }
            return manifest == null ? null : RunView.From(manifest, id, Context(), false);
        }
        catch (UnauthorizedAccessException)
        {
            // Path rejection (symlinked manifest, illegal id) stays 403 path-rejected.
            throw;
        }
        catch (Exception exception)
        {
            // Detail, SSE and non-active cancel all call View: a real projection/parse failure must
            // yield a fixed row (id visible), never a 500. Log once per run id, not per poll.
            return ProjectFailure(id, exception);
        }
    }

    public IReadOnlyList<RunView> Views()
    {
        var context = Context();
        RunState active;
        lock (_admission)
        {
            active = _current;
        }
        // Test seam after the active snapshot and before the stored run list.
        LockedSeam("views-snapshot");
        var views = new List<RunView>();
        foreach (var manifest in _store.List())
        {
            if (active != null && string.Equals(manifest.Id, active.Id, StringComparison.Ordinal))
            {
                continue;
            }
            try
            {
                // Couple each stored row to the live per-run durability decision. A run admitted
                // after the snapshot, or one committing now, can have a terminal manifest on disk
                // that is not yet durable; project it through the same gate as detail and SSE.
                if (ActiveState(manifest.Id) is { } live && View(live.Id) is { } current)
                {
                    views.Add(current);
                }
                else
                {
                    views.Add(RunView.From(manifest, manifest.Id, context, false));
                }
            }
            catch (Exception exception)
            {
                views.Add(ProjectFailure(manifest.Id, exception));
            }
        }
        if (active != null)
        {
            try
            {
                if (View(active.Id) is { } current)
                {
                    views.Insert(0, current);
                }
            }
            catch (Exception exception)
            {
                // Re-evaluate live admission state; the captured snapshot may finish during projection.
                views.Insert(0, ProjectFailure(active.Id, exception));
            }
        }
        return views;
    }

    private RunView ProjectFailure(string id, Exception exception)
    {
        if (_projectionLogged.TryAdd(id, true))
        {
            _log.LogWarning(exception, "Run {RunId} could not be projected; showing unavailable", id);
        }
        return RunView.ProjectionFailed(id, terminal: ActiveState(id) == null);
    }

    private RunState ActiveState(string id)
    {
        lock (_admission)
        {
            return _current != null && string.Equals(_current.Id, id, StringComparison.Ordinal) ? _current : null;
        }
    }

    /// <summary>
    /// The row a per-run durability decision permits while a commit may be visible but unsynced.
    /// <c>Faulted</c> selects the persistence-fault overlay; otherwise <c>Held</c> is the prior
    /// nonterminal manifest (or null when nothing needs to be held back).
    /// </summary>
    private static (bool Faulted, RunManifest Held) DurabilityDecision(RunState active)
    {
        lock (active.Gate)
        {
            if (active.PersistenceFault)
            {
                return (true, active.Manifest);
            }
            return (false, active.Terminal && !active.Durable ? active.PreTerminal : null);
        }
    }

    private ProjectionContext Context()
    {
        IReadOnlyList<StrategyDescriptor> strategies;
        try
        {
            strategies = _catalog.List();
        }
        catch (Exception)
        {
            strategies = Array.Empty<StrategyDescriptor>();
        }
        return new ProjectionContext(
            strategies.ToDictionary(strategy => strategy.TypeName, StringComparer.Ordinal),
            _options.AlgorithmAssembly);
    }

    public async Task<RunView> StartAsync(BacktestSettings settings)
    {
        var descriptor = _catalog.Find(settings?.Strategy);
        var errors = BacktestValidation.Validate(settings, descriptor, _resolver);
        if (errors.Count != 0)
        {
            throw new SettingsRejectedException(errors);
        }
        return await StartValidatedAsync(settings, descriptor, null, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Admits a run of one exact workspace build. The descriptor and the bytes come from the same
    /// compile; the run snapshots those bytes and their sources, never the configured DLL or an
    /// earlier build. Admission re-checks the active-run slot and the caller's cancellation.
    /// </summary>
    public async Task<RunView> StartWorkspaceAsync(BacktestSettings settings, StrategyDescriptor descriptor,
        WorkspaceBuild build, CancellationToken cancellationToken, string strategyId = null)
    {
        ArgumentNullException.ThrowIfNull(build);
        RefuseUndeletableSourcePaths(build);
        var errors = BacktestValidation.Validate(settings, descriptor, _resolver);
        if (errors.Count != 0)
        {
            throw new SettingsRejectedException(errors);
        }
        return await StartValidatedAsync(settings, descriptor, build, cancellationToken, strategyId).ConfigureAwait(false);
    }

    /// <summary>
    /// A workspace source tree the delete fingerprint could never walk would make the run
    /// permanently undeletable, so it is refused before any run folder exists. source/ consumes
    /// one directory level of the fingerprint's depth budget and its prefix counts toward the
    /// per-path byte budget; the constants are shared with <see cref="RunFingerprint"/>.
    /// </summary>
    private static void RefuseUndeletableSourcePaths(WorkspaceBuild build)
    {
        foreach (var relative in build.Sources.Keys.OrderBy(key => key, StringComparer.Ordinal))
        {
            var segments = relative.Split('/');
            if (segments.Length > RunFingerprint.MaxDepth)
            {
                throw new EditorValidationException(
                    $"The source path '{relative}' is nested deeper than the run delete budget allows " +
                    $"(at most {RunFingerprint.MaxDepth} path segments under source/); shorten the path.");
            }
            if (Encoding.UTF8.GetByteCount("source/" + relative) > RunFingerprint.MaxNameBytes)
            {
                throw new EditorValidationException(
                    $"The source path '{relative}' exceeds the run delete budget of " +
                    $"{RunFingerprint.MaxNameBytes} bytes per path; shorten the path.");
            }
        }
    }

    private async Task<RunView> StartValidatedAsync(BacktestSettings settings, StrategyDescriptor descriptor,
        WorkspaceBuild build, CancellationToken cancellationToken, string strategyId = null)
    {
        await SeamAsync("admit").ConfigureAwait(false);

        RunState state;
        RunView accepted;
        lock (_admission)
        {
            if (!_opened || _stopping)
            {
                throw new RunnerUnavailableException();
            }
            if (_quarantineCode != null)
            {
                throw new RunnerQuarantinedException(_quarantineCode);
            }
            if (_current != null)
            {
                if (_current.PersistenceFault)
                {
                    throw new RunnerQuarantinedException(FailureCodes.PersistenceFault);
                }
                throw new RunActiveException();
            }
            if (build == null)
            {
                if (!File.Exists(Path.ChangeExtension(_catalog.AssemblyPath, ".pdb")))
                {
                    // Without a pdb Lean calls Assembly.LoadFrom, which can bind an already-loaded
                    // same-identity assembly instead of the snapshot; with one it loads the bytes.
                    throw new BuildUnverifiableException();
                }
            }
            else if (build.Assembly == null || build.Assembly.Length == 0
                     || build.Symbols == null || build.Symbols.Length == 0)
            {
                throw new BuildUnverifiableException();
            }
            // A disconnect after the compile but before admission starts no run; once the run is
            // created a disconnect changes nothing. Checked inside the admission lock, immediately
            // before the run folder is created.
            cancellationToken.ThrowIfCancellationRequested();
            var manifest = NewManifest(settings, descriptor, build, strategyId);
            _store.Create(manifest);
            state = new RunState(manifest);
            // Retain the candidate before any fallible durable transition so a refused/unsynced
            // terminal write keeps the slot and exposes persistence-fault (never a free empty slot).
            _current = state;
            try
            {
                var digest = build == null ? SnapshotBuild(manifest) : SnapshotWorkspaceBuild(manifest, build);
                if (!string.Equals(digest, descriptor.BuildDigest, StringComparison.Ordinal))
                {
                    lock (state.Gate)
                    {
                        CommitLocked(state, RunStatus.Failed, FailureCodes.BuildChanged, null, null);
                    }
                    throw new BuildChangedException(manifest.Id);
                }
                if (build != null)
                {
                    WriteWorkspaceSources(manifest, build);
                }
                lock (state.Gate)
                {
                    if (WriteLocked(state) != PersistResult.Durable)
                    {
                        throw new IOException("The snapshot record is not durable.");
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                lock (state.Gate)
                {
                    CommitLocked(state, RunStatus.Failed, FailureCodes.ConfigFailed, null, null);
                }
                throw new RunnerUnavailableException();
            }
            accepted = RunView.From(manifest, manifest.Id, Context(), false);
            _workers.RemoveAll(task => task.IsCompleted);
            _workers.Add(Task.Run(() => ExecuteAsync(state)));
        }
        return accepted;
    }

    /// <summary>Accepts a cancel under the run gate; the worker owns the actual teardown.</summary>
    public CancelResult Cancel(string id)
    {
        RunStore.ValidateId(id);
        RunState state;
        bool opened;
        lock (_admission)
        {
            state = _current != null && string.Equals(_current.Id, id, StringComparison.Ordinal) ? _current : null;
            opened = _opened;
        }
        if (state == null && !opened)
        {
            // Before the lease is held (or after shutdown) disk state is not reconciled.
            throw new RunnerUnavailableException();
        }
        if (state == null)
        {
            // Not active: the slot is released only after the terminal manifest is durable.
            var view = View(id);
            return view != null
                ? new CancelResult(CancelOutcome.AlreadyTerminal, view.Status)
                : new CancelResult(CancelOutcome.NotFound, RunView.Unavailable);
        }
        LockedSeam("cancel-wait");
        lock (state.Gate)
        {
            if (state.PersistenceFault)
            {
                // A decision without a durable record is never reported as a final status.
                return new CancelResult(CancelOutcome.PersistenceFault, RunStatus.PersistenceFault);
            }
            if (state.Terminal)
            {
                return new CancelResult(CancelOutcome.AlreadyTerminal, state.TerminalStatus);
            }
            if (state.CancelAccepted)
            {
                return new CancelResult(CancelOutcome.AlreadyAccepted, RunStatus.Cancelled);
            }
            state.CancelAccepted = true;
            LockedSeam("cancel");
            _store.Append(state.Manifest, state.Manifest.Status, "warning", "cancel-requested");
            WriteLocked(state);
            state.CancelSignal.TrySetResult();
        }
        return new CancelResult(CancelOutcome.Accepted, RunStatus.Cancelled);
    }

    /// <summary>
    /// Stops admission, asks the active worker to cancel, and joins every worker. Each worker reaps
    /// its process tree and writes its terminal manifest before it completes.
    /// </summary>
    public async Task ShutdownAsync()
    {
        RunState state;
        Task[] workers;
        lock (_admission)
        {
            _stopping = true;
            _opened = false;
            state = _current;
            workers = _workers.ToArray();
        }
        if (state != null)
        {
            lock (state.Gate)
            {
                if (!state.Terminal && !state.CancelAccepted)
                {
                    state.CancelAccepted = true;
                    state.ShutdownRequested = true;
                    _store.Append(state.Manifest, state.Manifest.Status, "warning", "shutdown-requested");
                    WriteLocked(state);
                }
                state.CancelSignal.TrySetResult();
            }
        }
        await Task.WhenAll(workers).ConfigureAwait(false);
    }

    private async Task ExecuteAsync(RunState state)
    {
        ChildProcess child = null;
        try
        {
            Phase(state, RunStatus.Starting, "run-starting");
            await SeamAsync("prelaunch").ConfigureAwait(false);

            ProcessStartInfo startInfo;
            try
            {
                var configPath = _configWriter.Write(_store, state.Id, state.Manifest.Strategy,
                    _store.Leaf(state.Id, state.Manifest.LaunchedAssembly), LeanParameters(state.Manifest),
                    state.Manifest.PassedParameters);
                lock (state.Gate)
                {
                    // "Passed" is only the user overrides written as wl-* studio parameters — not the
                    // LeanParameters defaults (strategy knobs / injected catalog margin).
                    state.Manifest.PassedParameters = new Dictionary<string, string>(
                        state.Manifest.PassedParameters, StringComparer.Ordinal);
                    state.Manifest.PassedProvenance = SettingKeys.PassedProvenance;
                    state.Manifest.ConfigPath = RunConfigWriter.ConfigLeaf;
                    state.Manifest.StdoutPath = "stdout.log";
                    state.Manifest.StderrPath = "stderr.log";
                    WriteLocked(state);
                }
                startInfo = BuildStartInfo(configPath, state.Id);
            }
            catch (LaunchPreconditionException)
            {
                Commit(state, RunStatus.Failed, FailureCodes.LaunchFailed);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                               or ArgumentException or InvalidOperationException)
            {
                Commit(state, RunStatus.Failed, FailureCodes.ConfigFailed);
                return;
            }
            await SeamAsync("launch").ConfigureAwait(false);
            LockedSeam("launch-wait");
            lock (state.Gate)
            {
                // Final may-launch check and process creation are one step under the run gate.
                if (state.CancelAccepted)
                {
                    CommitLocked(state, RunStatus.Cancelled, FailureCodes.Cancelled, null, null);
                    return;
                }
                // The digest is re-taken at launch, under the gate, from the exact file Lean loads.
                var launchedDigest = "sha256:" + StrategyCatalog.Digest(_store.Leaf(state.Id, state.Manifest.LaunchedAssembly));
                if (!string.Equals(launchedDigest, state.Manifest.BuildDigest, StringComparison.Ordinal))
                {
                    CommitLocked(state, RunStatus.Failed, FailureCodes.BuildChanged, null, null);
                    return;
                }
                // Pin the engine contract to the bytes that will load at launch, under the same gate
                // and immediately before process creation. Always force-refresh (ignore List stamp
                // cache) so a same-length+mtime rewrite is still build-changed. The "unavailable"
                // skip is only the test seam; every production descriptor carries a sha256 digest.
                if (!string.Equals(state.Manifest.EngineDigest, "unavailable", StringComparison.Ordinal)
                    && !string.Equals(_catalog.ReadContract(forceRefresh: true).EngineDigest,
                        state.Manifest.EngineDigest, StringComparison.Ordinal))
                {
                    CommitLocked(state, RunStatus.Failed, FailureCodes.BuildChanged, null, null);
                    return;
                }
                var rootHandleFailed = false;
                try
                {
                    child = ChildProcess.Start(startInfo, _store.Leaf(state.Id, "stdout.log"),
                        _store.Leaf(state.Id, "stderr.log"), state.Id, _options,
                        (lines, bytes) => OnOutput(state, lines, bytes), name => ProcessFault?.Invoke(name) == true);
                }
                catch (RootHandleUnavailableException exception)
                {
                    // Owned teardown outside the gate: keep admission until the group is verified gone.
                    child = exception.Child;
                    rootHandleFailed = true;
                }
                catch (Exception exception) when (exception is System.ComponentModel.Win32Exception
                                                   or InvalidOperationException or IOException)
                {
                    CommitLocked(state, RunStatus.Failed, FailureCodes.LaunchFailed, null, null);
                    return;
                }
                if (rootHandleFailed)
                {
                    // Do not publish running: the root has no stable handle yet.
                }
                else
                {
                    state.Status = RunStatus.Running;
                    state.Manifest.Status = RunStatus.Running;
                    state.Manifest.Phase = RunStatus.Running;
                    state.Manifest.StartedUtc = DateTimeOffset.UtcNow;
                    _store.Append(state.Manifest, RunStatus.Running, "info", "process-started");
                    WriteLocked(state);
                }
            }

            if (child != null && state.Status != RunStatus.Running && !state.Terminal)
            {
                // Root pidfd failure: reap under ownership, or quarantine with recovery.
                CleanupResult rootCleanup;
                try
                {
                    rootCleanup = await child.CleanupAsync(terminate: true).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    rootCleanup = new CleanupResult(false, true, false);
                }
                var rootExit = child.RootExited.IsCompleted ? child.RootExited.Result : -1;
                if (!rootCleanup.Reaped)
                {
                    _log.LogError(
                        "Run {RunId}: root handle unavailable and process tree could not be reaped; admission quarantined.",
                        state.Id);
                    state.Recovery = new RecoveryInfo(child.ProcessGroup, child.ProcessGroup,
                        ChildProcess.MarkerVariable + "=" + state.Id);
                    state.Child = child;
                    Commit(state, RunStatus.Failed, FailureCodes.ReapTimeout, rootExit);
                    return;
                }
                Commit(state, RunStatus.Failed, FailureCodes.LaunchFailed, rootExit);
                return;
            }

            using var timeout = new CancellationTokenSource();
            var timeoutTask = Task.Delay(TimeSpan.FromSeconds(_options.TimeoutSeconds), timeout.Token);
            var first = await Task.WhenAny(child.RootExited, state.CancelSignal.Task, timeoutTask).ConfigureAwait(false);
            timeout.Cancel();
            var timedOut = false;
            CleanupResult cleanup;
            if (first == child.RootExited)
            {
                cleanup = await child.CleanupAsync(terminate: false).ConfigureAwait(false);
            }
            else
            {
                if (first == timeoutTask)
                {
                    lock (state.Gate)
                    {
                        timedOut = !state.CancelAccepted;
                    }
                    if (timedOut)
                    {
                        Phase(state, RunStatus.Finalizing, "timeout-teardown");
                    }
                }
                cleanup = await child.CleanupAsync(terminate: true).ConfigureAwait(false);
            }
            var exitCode = child.RootExited.IsCompleted ? child.RootExited.Result : -1;
            if (cleanup.Escalated && cleanup.Reaped)
            {
                Event(state, "warning", "descendants-killed");
            }

            await SeamAsync("postexit").ConfigureAwait(false);
            if (!cleanup.Reaped)
            {
                _log.LogError("Run {RunId}: process tree could not be reaped within the hard cap; admission quarantined.",
                    state.Id);
                state.Recovery = new RecoveryInfo(child.ProcessGroup, child.ProcessGroup,
                    ChildProcess.MarkerVariable + "=" + state.Id);
                // The supervisor (root handle, readers) stays owned by the quarantined state.
                state.Child = child;
                Commit(state, RunStatus.Failed, FailureCodes.ReapTimeout, exitCode);
                return;
            }
            if (state.CancelRequested())
            {
                Commit(state, RunStatus.Cancelled, FailureCodes.Cancelled, exitCode);
                return;
            }
            if (timedOut)
            {
                Commit(state, RunStatus.Failed, FailureCodes.Timeout, exitCode);
                return;
            }
            if (exitCode != 0)
            {
                // Surface the engine's own message, bounded and scrubbed (never raw output).
                Commit(state, RunStatus.Failed, FailureCodes.EngineError, exitCode,
                    failureDetail: ReadFailureDiagnostic(state.Id));
                return;
            }

            Phase(state, RunStatus.Finalizing, "run-finalizing");
            await SeamAsync("preimport").ConfigureAwait(false);
            // A2's importer must open a completed result before completed/link is published.
            EffectiveSettings effective = null;
            var code = FailureCodes.None;
            try
            {
                if (!_importer.TryImport(state.Id, out var document) || document == null)
                {
                    code = FailureCodes.ResultMissing;
                }
                else if (!string.Equals(document.Run?.Status, "Completed", StringComparison.Ordinal))
                {
                    code = FailureCodes.ResultIncomplete;
                }
                else
                {
                    effective = RunStore.EffectiveFrom(document);
                }
            }
            catch (Exception)
            {
                code = FailureCodes.ResultMissing;
            }
            await SeamAsync("precommit").ConfigureAwait(false);
            if (code != FailureCodes.None)
            {
                Commit(state, RunStatus.Failed, code, exitCode);
                return;
            }
            Commit(state, RunStatus.Completed, FailureCodes.None, exitCode, effective);
        }
        catch (Exception exception)
        {
            _log.LogError(exception, "Run {RunId}: runner fault.", state.Id);
            var reaped = true;
            if (child != null)
            {
                try
                {
                    reaped = (await child.CleanupAsync(terminate: true).ConfigureAwait(false)).Reaped;
                }
                catch (Exception)
                {
                    reaped = false;
                }
            }
            Commit(state, RunStatus.Failed, reaped ? FailureCodes.UnknownError : FailureCodes.ReapTimeout);
        }
        finally
        {
            // An unverified tree keeps its supervisor (handles and ownership) until restart.
            if (child != null && !state.Quarantined)
            {
                try
                {
                    await child.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    _log.LogError(exception, "Run {RunId}: child disposal failed.", state.Id);
                }
            }
            try
            {
                lock (state.Gate)
                {
                    if (!state.Terminal)
                    {
                        CommitLocked(state, RunStatus.Failed, FailureCodes.UnknownError, null, null);
                    }
                }
            }
            catch (Exception exception)
            {
                // The worker task never faults: shutdown joins it unconditionally.
                _log.LogError(exception, "Run {RunId}: final commit failed.", state.Id);
            }
        }
    }

    private void Commit(RunState state, string status, string code, int? exitCode = null,
        EffectiveSettings effective = null, string failureDetail = null)
    {
        LockedSeam("commit-wait");
        lock (state.Gate)
        {
            CommitLocked(state, status, code, exitCode, effective, failureDetail);
        }
    }

    /// <summary>
    /// The terminal decision and its durable write happen under the run gate. Once a cancel was
    /// accepted, the only possible outcomes are cancelled or failed/reap-timeout.
    /// </summary>
    private void CommitLocked(RunState state, string status, string code, int? exitCode,
        EffectiveSettings effective, string failureDetail = null)
    {
        if (state.Terminal)
        {
            return;
        }
        string finalStatus;
        string finalCode;
        if (code == FailureCodes.ReapTimeout)
        {
            finalStatus = RunStatus.Failed;
            finalCode = FailureCodes.ReapTimeout;
        }
        else if (state.CancelAccepted)
        {
            finalStatus = RunStatus.Cancelled;
            finalCode = state.ShutdownRequested ? FailureCodes.Shutdown : FailureCodes.Cancelled;
        }
        else
        {
            finalStatus = status;
            finalCode = code;
        }
        LockedSeam("commit");
        var manifest = state.Manifest;
        state.PreTerminal = RunStore.Clone(manifest);
        manifest.Status = finalStatus;
        manifest.Phase = finalStatus;
        manifest.FailureCode = finalCode;
        manifest.FailureReason = finalCode;
        manifest.FailureDetail = finalStatus == RunStatus.Failed && finalCode == FailureCodes.EngineError
            ? failureDetail
            : null;
        manifest.ExitCode = exitCode;
        manifest.CompletedUtc = DateTimeOffset.UtcNow;
        if (finalStatus == RunStatus.Completed)
        {
            manifest.Effective = effective ?? EffectiveSettings.Unknown();
            manifest.ResultId = state.Id;
        }
        else
        {
            manifest.ResultId = string.Empty;
        }
        _store.Append(manifest, finalStatus, finalStatus == RunStatus.Completed ? "info" : "warning",
            finalStatus == RunStatus.Completed ? "run-completed" : "run-" + finalCode);
        state.Terminal = true;
        state.TerminalStatus = finalStatus;
        state.Status = finalStatus;
        if (finalCode == FailureCodes.ReapTimeout)
        {
            manifest.Recovery = state.Recovery;
            state.Quarantined = true;
        }
        // One retry for a refusal; a visible-but-unsynced rename retries only the directory sync.
        var result = _store.Write(manifest);
        if (result == PersistResult.Refused)
        {
            result = _store.Write(manifest);
        }
        for (var attempt = 0; attempt < 3 && result == PersistResult.VisibleNotSynced; attempt++)
        {
            result = _store.Resync(state.Id);
        }
        lock (_admission)
        {
            if (finalCode == FailureCodes.ReapTimeout)
            {
                // Quarantine admission; ownership stays with this state until restart.
                _quarantine = state;
                _quarantineCode = FailureCodes.ReapTimeout;
            }
            if (result == PersistResult.Durable)
            {
                state.Durable = true;
                if (ReferenceEquals(_current, state))
                {
                    _current = null;
                }
            }
            else
            {
                // Keep the slot: no new run, and no final status reported, without a durable record.
                state.PersistenceFault = true;
            }
        }
        if (result != PersistResult.Durable)
        {
            _log.LogError("Run {RunId}: terminal manifest is not durable ({Result}); admission held.", state.Id, result);
        }
    }

    private void Phase(RunState state, string phase, string code)
    {
        lock (state.Gate)
        {
            if (state.Terminal || state.CancelAccepted)
            {
                return;
            }
            state.Status = phase;
            state.Manifest.Status = phase;
            state.Manifest.Phase = phase;
            _store.Append(state.Manifest, phase, "info", code);
            WriteLocked(state);
        }
    }

    private void Event(RunState state, string level, string code)
    {
        lock (state.Gate)
        {
            if (state.Terminal)
            {
                return;
            }
            _store.Append(state.Manifest, state.Manifest.Status, level, code);
            WriteLocked(state);
        }
    }

    private void OnOutput(RunState state, long lines, long bytes)
    {
        lock (state.Gate)
        {
            if (state.Terminal)
            {
                return;
            }
            _store.Append(state.Manifest, state.Manifest.Status, "info", "output-progress",
                new Dictionary<string, long>(StringComparer.Ordinal) { ["lines"] = lines, ["bytes"] = bytes });
            WriteLocked(state);
        }
    }

    /// <summary>Caller holds the run gate. A nondurable progress write is logged; the run continues.</summary>
    private PersistResult WriteLocked(RunState state)
    {
        var result = _store.Write(state.Manifest);
        if (result != PersistResult.Durable)
        {
            _log.LogWarning("Run {RunId}: progress manifest write was {Result}.", state.Id, result);
        }
        return result;
    }

    private RunManifest NewManifest(BacktestSettings settings, StrategyDescriptor descriptor,
        WorkspaceBuild build = null, string strategyId = null)
    {
        var now = DateTimeOffset.UtcNow;
        var parameters = new Dictionary<string, string>(settings.Parameters ?? new Dictionary<string, string>(),
            StringComparer.Ordinal);
        var manifest = new RunManifest
        {
            Id = RunStore.NewId(),
            Status = RunStatus.Queued,
            Phase = RunStatus.Queued,
            Strategy = descriptor.TypeName,
            Dataset = settings.Dataset,
            Symbols = (settings.Symbols ?? Array.Empty<string>()).ToArray(),
            Resolution = settings.Resolution ?? string.Empty,
            StartDate = settings.StartDate ?? string.Empty,
            EndDate = settings.EndDate ?? string.Empty,
            StartingCapital = settings.StartingCapital,
            MarginFactor = settings.MarginFactor,
            Sizer = settings.Sizer ?? string.Empty,
            CommissionPerShare = settings.CommissionPerShare,
            SlippagePercent = settings.SlippagePercent,
            Parameters = parameters,
            PassedParameters = BacktestValidation.PassedParameters(settings, descriptor, workspaceRun: build != null),
            PassedProvenance = string.Empty,
            Requested = new RequestedSettings(
                (settings.Symbols ?? Array.Empty<string>()).ToArray(), settings.Resolution ?? string.Empty,
                settings.StartDate ?? string.Empty, settings.EndDate ?? string.Empty,
                settings.StartingCapital?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                settings.MarginFactor?.ToString(CultureInfo.InvariantCulture) ?? string.Empty, settings.Sizer,
                settings.SizerAmount?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                settings.CommissionPerShare?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                settings.SlippagePercent?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                new Dictionary<string, string>(parameters, StringComparer.Ordinal),
                settings.CaptureCharts is { Enabled: true } chartCapture
                    ? new ChartCaptureRequest(true, chartCapture.Symbols.ToArray(), chartCapture.Indicators.ToArray())
                    : new ChartCaptureRequest(false, Array.Empty<string>(), Array.Empty<string>())),
            Effective = EffectiveSettings.Unknown(),
            BuildAssembly = build == null ? _options.AlgorithmAssembly : WorkspaceBuildIdentity.AssemblyName,
            BuiltType = descriptor.TypeName,
            EngineDigest = descriptor.EngineDigest,
            SourceRevision = build == null ? "unavailable" : build.AggregateHash,
            WorkspaceSource = build == null
                ? null
                : new WorkspaceSourceRecord(build.WorkspacePath, build.AggregateHash, build.FileHashes),
            StrategyId = build == null ? null : strategyId,
            CreatedUtc = now,
            UpdatedUtc = now,
            Events = new List<RunEvent>()
        };
        _store.Append(manifest, RunStatus.Queued, "info", "run-queued");
        return manifest;
    }

    /// <summary>
    /// Copies the configured build and its pdb into the run folder. With the pdb outside Lean's
    /// base directory, Lean's loader reads these exact bytes (Assembly.Load(bytes, pdb)); the
    /// manifest digest is of this copy. Files and folder are made read-only: the snapshot is
    /// immutable for the trusted local user, not a sandbox against same-UID rewrites.
    /// </summary>
    private string SnapshotBuild(RunManifest manifest)
    {
        var source = _catalog.AssemblyPath;
        var pdb = Path.ChangeExtension(source, ".pdb");
        return SnapshotBuildBytes(manifest, File.ReadAllBytes(source), File.ReadAllBytes(pdb),
            Path.GetFileName(source), Path.GetFileName(pdb));
    }

    /// <summary>Snapshots one exact workspace build's bytes under their fixed identity.</summary>
    private string SnapshotWorkspaceBuild(RunManifest manifest, WorkspaceBuild build) =>
        SnapshotBuildBytes(manifest, build.Assembly, build.Symbols,
            WorkspaceBuildIdentity.AssemblyFileName, WorkspaceBuildIdentity.SymbolsFileName);

    private string SnapshotBuildBytes(RunManifest manifest, byte[] bytes, byte[] symbols,
        string name, string pdbName)
    {
        var folder = _store.Leaf(manifest.Id, "build");
        Directory.CreateDirectory(folder);
        var assemblyCopy = _store.Leaf(manifest.Id, "build/" + name);
        var pdbCopy = _store.Leaf(manifest.Id, "build/" + pdbName);
        WriteNew(assemblyCopy, bytes);
        WriteNew(pdbCopy, symbols);
        foreach (var file in new[] { assemblyCopy, pdbCopy })
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.GroupRead);
        }
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute
                                     | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        if (!RunStore.SyncDirectory(folder) || !RunStore.SyncDirectory(_store.RunDirectory(manifest.Id)))
        {
            throw new IOException("The build snapshot is not durable.");
        }
        var digest = StrategyCatalog.Digest(bytes);
        manifest.LaunchedAssembly = "build/" + name;
        manifest.BuildDigest = "sha256:" + digest;
        return digest;
    }

    /// <summary>
    /// Writes the exact compiled sources into the run's read-only source/ folder, keeping their
    /// workspace-relative paths. Runs before launch, inside admission.
    /// </summary>
    private void WriteWorkspaceSources(RunManifest manifest, WorkspaceBuild build)
    {
        var folder = _store.Leaf(manifest.Id, "source");
        Directory.CreateDirectory(folder);
        var directories = new List<string> { folder };
        foreach (var (relative, bytes) in build.Sources.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var destination = _store.Leaf(manifest.Id, "source/" + relative);
            var parent = Path.GetDirectoryName(destination)!;
            for (var current = parent; current.Length > folder.Length; current = Path.GetDirectoryName(current)!)
            {
                if (directories.Contains(current))
                {
                    break;
                }
                directories.Add(current);
            }
            Directory.CreateDirectory(parent);
            WriteNew(destination, bytes);
            File.SetUnixFileMode(destination, UnixFileMode.UserRead | UnixFileMode.GroupRead);
        }
        foreach (var directory in directories)
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute
                                                 | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        }
        foreach (var directory in directories)
        {
            if (!RunStore.SyncDirectory(directory))
            {
                throw new IOException("The source snapshot is not durable.");
            }
        }
        if (!RunStore.SyncDirectory(_store.RunDirectory(manifest.Id)))
        {
            throw new IOException("The source snapshot is not durable.");
        }
    }

    /// <summary>
    /// The exact compiled sources recorded for a workspace run. Null when the run does not exist or
    /// carries no valid workspace source record. Throws <see cref="RunSourceMismatchException"/>
    /// when a stored file no longer matches its recorded hash.
    /// </summary>
    public WorkspaceRunSource ReadSource(string id)
    {
        var manifest = Get(id);
        if (manifest == null || !WorkspaceSourceFacts.IsValid(manifest.WorkspaceSource))
        {
            return null;
        }
        var record = manifest.WorkspaceSource;
        var files = new List<WorkspaceRunSourceFile>();
        foreach (var (relative, hash) in record.FileHashes.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var path = _store.Leaf(id, "source/" + relative);
            byte[] bytes;
            try
            {
                // Bounded at 1 MiB: an oversized stored file is refused without reading it whole.
                bytes = ReadSourceBounded(path, MaxSourceFileBytes);
            }
            catch (IOException)
            {
                throw new RunSourceMismatchException(id, relative);
            }
            if (bytes == null
                || !string.Equals(SourceHash.Compute(bytes), hash, StringComparison.OrdinalIgnoreCase))
            {
                throw new RunSourceMismatchException(id, relative);
            }
            files.Add(new WorkspaceRunSourceFile(relative, hash, SourceText.Decode(bytes)));
        }
        return new WorkspaceRunSource(record.WorkspacePath, record.AggregateHash, files);
    }

    private const int MaxSourceFileBytes = 1_048_576;

    /// <summary>
    /// Reads at most maxBytes and never more: null when the file is larger (also when it grows
    /// during the read), so an oversized stored file is refused without allocating its size.
    /// </summary>
    private static byte[] ReadSourceBounded(string path, int maxBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > maxBytes)
        {
            return null;
        }
        using var memory = new MemoryStream((int)Math.Max(0, stream.Length));
        var chunk = new byte[81920];
        while (true)
        {
            var remaining = maxBytes + 1L - memory.Length;
            if (remaining <= 0)
            {
                return null;
            }
            var read = stream.Read(chunk, 0, (int)Math.Min(chunk.Length, remaining));
            if (read == 0)
            {
                return memory.ToArray();
            }
            memory.Write(chunk, 0, read);
        }
    }

    private static void WriteNew(string path, byte[] bytes)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    internal async Task SeamAsync(string name)
    {
        var gate = Gate;
        if (gate != null)
        {
            await gate(name).ConfigureAwait(false);
        }
    }

    private void LockedSeam(string name) => LockedGate?.Invoke(name);

    /// <summary>
    /// First recognized rejection, scanning stderr before stdout before log.txt. Selection is by
    /// source, never "the last lines", so teardown noise cannot replace a genuine rejection.
    /// Collection is best-effort: a throwing or non-regular leaf still ends as engine-error.
    /// </summary>
    private string ReadFailureDiagnostic(string id)
    {
        try
        {
            if (!QuantConnect.WLStyle.Studio.History.NativeRunFs.Supported)
            {
                return null;
            }
            foreach (var name in new[] { "stderr.log", "stdout.log", "log.txt" })
            {
                var path = Path.Combine(_store.RunDirectory(id), name);
                if (!File.Exists(path))
                {
                    continue;
                }
                string diagnostic;
                try
                {
                    diagnostic = FailureDiagnostic.Classify(FailureDiagnosticReader.ReadTail(path, MaxDiagnosticBytes));
                }
                catch (IOException)
                {
                    continue;
                }
                catch (UnauthorizedAccessException)
                {
                    continue;
                }
                if (diagnostic != null)
                {
                    return diagnostic;
                }
            }
            return null;
        }
        catch (Exception)
        {
            // Best-effort only: never let diagnostic collection change the failure code.
            return null;
        }
    }

    private const int MaxDiagnosticBytes = 64 * 1024;

    private ProcessStartInfo BuildStartInfo(string configPath, string id)
    {
        string fileName;
        var arguments = new List<string>();
        var launcher = _resolver.Resolve(StudioRootPaths.NameOfLeanCheckout, _options.LauncherAssembly);
        if (!File.Exists(launcher))
        {
            throw new LaunchPreconditionException();
        }
        if (_options.LauncherKind == "executable")
        {
            fileName = launcher;
        }
        else
        {
            fileName = ResolveDotnet(_options.DotnetPath);
            arguments.Add(launcher);
        }
        arguments.Add("--config");
        arguments.Add(configPath);
        arguments.Add("--close-automatically");
        arguments.Add("true");

        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = _resolver.Resolve(StudioRootPaths.NameOfLeanCheckout, _options.WorkingDirectory),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }
        // Minimal environment (like the editor child): do not inherit Studio credentials/tokens.
        var privateTemp = _store.Leaf(id, ".tmp");
        Directory.CreateDirectory(privateTemp);
        startInfo.Environment.Clear();
        foreach (var (name, value) in ChildLaunchEnvironment())
        {
            startInfo.Environment[name] = value;
        }
        startInfo.Environment["TMPDIR"] = privateTemp;
        startInfo.Environment[ChildProcess.MarkerVariable] = id;
        return startInfo;
    }

    /// <summary>
    /// Allowlisted host variables plus run-local keys set by the caller. PATH/HOME/DOTNET_ROOT are
    /// required for launcher and Lean; everything else stays out of the child.
    /// </summary>
    internal static Dictionary<string, string> ChildLaunchEnvironment()
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in new[]
                 {
                     "PATH", "HOME", "USER", "LANG", "LC_ALL", "LC_CTYPE",
                     "DOTNET_ROOT", "DOTNET_CLI_HOME", "DOTNET_NOLOGO", "DOTNET_CLI_TELEMETRY_OPTOUT",
                     "PYTHONNET_PYDLL", "PYTHONPATH", "LD_LIBRARY_PATH"
                 })
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(value))
            {
                environment[name] = value;
            }
        }
        return environment;
    }

    /// <summary>
    /// Strategy parameter knobs plus P5-G setting keys the runner applies. Catalog margin becomes
    /// <c>wl-margin-factor</c> so Security.Leverage matches the declared factor (P5-G verifies it).
    /// </summary>
    internal static Dictionary<string, string> LeanParameters(RunManifest manifest)
    {
        var parameters = new Dictionary<string, string>(
            manifest.Parameters ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        // Inject catalog/request margin only when the request carried a factor (>= 1). A blank
        // omission (null) leaves the engine default alone; PassedParameters still carries overrides.
        if (manifest.MarginFactor is { } margin && margin >= 1m)
        {
            parameters[SettingKeys.Margin] = margin.ToString(CultureInfo.InvariantCulture);
        }
        return parameters;
    }

    /// <summary>
    /// DotnetPath is resolved to an absolute executable at options load. A relative PATH name or a
    /// missing file is rejected here so launch never inherits an ambiguous PATH lookup.
    /// </summary>
    private static string ResolveDotnet(string configured)
    {
        if (string.IsNullOrWhiteSpace(configured) || !Path.IsPathRooted(configured) || !File.Exists(configured))
        {
            throw new LaunchPreconditionException();
        }
        return configured;
    }

    private sealed class LaunchPreconditionException : Exception
    {
    }

    private sealed class RunState
    {
        public RunState(RunManifest manifest)
        {
            Manifest = manifest;
            Id = manifest.Id;
        }

        public string Id { get; }
        public object Gate { get; } = new();
        public RunManifest Manifest { get; }
        public TaskCompletionSource CancelSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Status { get; set; } = RunStatus.Queued;
        public bool CancelAccepted { get; set; }
        public bool ShutdownRequested { get; set; }
        public bool Terminal { get; set; }
        public string TerminalStatus { get; set; }
        public bool Durable { get; set; }
        public bool PersistenceFault { get; set; }
        public bool Quarantined { get; set; }
        public RecoveryInfo Recovery { get; set; }
        public ChildProcess Child { get; set; }
        public RunManifest PreTerminal { get; set; }

        public bool CancelRequested()
        {
            lock (Gate)
            {
                return CancelAccepted;
            }
        }
    }
}
