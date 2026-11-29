using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.ResultImport;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Backtests;

public enum CancelOutcome { Accepted, AlreadyAccepted, AlreadyTerminal, NotFound }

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
    private RunState _current;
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

    /// <summary>Test seam invoked synchronously while the run gate is held (commit, cancel).</summary>
    public Action<string> LockedGate { get; set; }

    public StrategyCatalog Catalog => _catalog;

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
        var changed = _store.Reconcile();
        lock (_admission)
        {
            _opened = !_stopping;
        }
        return changed;
    }

    public IReadOnlyList<RunManifest> List() => _store.List();

    public RunManifest Get(string id) => _store.Exists(id) ? _store.Load(id) : null;

    public async Task<RunView> StartAsync(BacktestSettings settings)
    {
        var descriptor = _catalog.Find(settings?.Strategy);
        var errors = BacktestValidation.Validate(settings, descriptor, _resolver);
        if (errors.Count != 0)
        {
            throw new SettingsRejectedException(errors);
        }
        await SeamAsync("admit").ConfigureAwait(false);

        RunState state;
        RunView accepted;
        lock (_admission)
        {
            if (!_opened || _stopping)
            {
                throw new RunnerUnavailableException();
            }
            if (_current != null)
            {
                throw new RunActiveException();
            }
            var manifest = NewManifest(settings, descriptor);
            _store.Create(manifest);
            state = new RunState(manifest);
            try
            {
                var digest = SnapshotBuild(manifest);
                if (!string.Equals(digest, descriptor.BuildDigest, StringComparison.Ordinal))
                {
                    lock (state.Gate)
                    {
                        CommitLocked(state, RunStatus.Failed, FailureCodes.BuildChanged, null, null);
                    }
                    throw new BuildChangedException(manifest.Id);
                }
                lock (state.Gate)
                {
                    WriteLocked(state);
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
            _current = state;
            accepted = RunView.From(manifest);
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
            return _store.Exists(id)
                ? new CancelResult(CancelOutcome.AlreadyTerminal, RunView.From(_store.Load(id)).Status)
                : new CancelResult(CancelOutcome.NotFound, RunView.Unavailable);
        }
        lock (state.Gate)
        {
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
                    _store.Leaf(state.Id, state.Manifest.LaunchedAssembly), state.Manifest.Parameters);
                lock (state.Gate)
                {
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
            // The digest is re-taken at launch from the exact file Lean will load.
            var launchedDigest = "sha256:" + StrategyCatalog.Digest(_store.Leaf(state.Id, state.Manifest.LaunchedAssembly));
            if (!string.Equals(launchedDigest, state.Manifest.BuildDigest, StringComparison.Ordinal))
            {
                Commit(state, RunStatus.Failed, FailureCodes.BuildChanged);
                return;
            }

            await SeamAsync("launch").ConfigureAwait(false);
            lock (state.Gate)
            {
                // Final may-launch check and process creation are one step under the run gate.
                if (state.CancelAccepted)
                {
                    CommitLocked(state, RunStatus.Cancelled, FailureCodes.Cancelled, null, null);
                    return;
                }
                try
                {
                    child = ChildProcess.Start(startInfo, _store.Leaf(state.Id, "stdout.log"),
                        _store.Leaf(state.Id, "stderr.log"), state.Id, _options,
                        (lines, bytes) => OnOutput(state, lines, bytes));
                }
                catch (Exception exception) when (exception is System.ComponentModel.Win32Exception
                                                   or InvalidOperationException or IOException)
                {
                    CommitLocked(state, RunStatus.Failed, FailureCodes.LaunchFailed, null, null);
                    return;
                }
                state.Status = RunStatus.Running;
                state.Manifest.Status = RunStatus.Running;
                state.Manifest.Phase = RunStatus.Running;
                state.Manifest.StartedUtc = DateTimeOffset.UtcNow;
                _store.Append(state.Manifest, RunStatus.Running, "info", "process-started");
                WriteLocked(state);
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
                _log.LogError("Run {RunId}: process tree could not be reaped within the hard cap.", state.Id);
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
                Commit(state, RunStatus.Failed, FailureCodes.EngineError, exitCode);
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
            if (child != null)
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
        EffectiveSettings effective = null)
    {
        lock (state.Gate)
        {
            CommitLocked(state, status, code, exitCode, effective);
        }
    }

    /// <summary>
    /// The terminal decision and its durable write happen under the run gate. Once a cancel was
    /// accepted, the only possible outcomes are cancelled or failed/reap-timeout.
    /// </summary>
    private void CommitLocked(RunState state, string status, string code, int? exitCode,
        EffectiveSettings effective)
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
        manifest.Status = finalStatus;
        manifest.Phase = finalStatus;
        manifest.FailureCode = finalCode;
        manifest.FailureReason = finalCode;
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
        var persisted = false;
        for (var attempt = 0; attempt < 2 && !persisted; attempt++)
        {
            try
            {
                _store.Write(manifest);
                persisted = true;
            }
            catch (Exception exception)
            {
                _log.LogError(exception, "Run {RunId}: terminal manifest write failed.", state.Id);
            }
        }
        if (persisted)
        {
            lock (_admission)
            {
                if (ReferenceEquals(_current, state))
                {
                    _current = null;
                }
            }
        }
        else
        {
            // Fail closed: disk and memory disagree, so no new run is admitted until restart.
            state.PersistFailed = true;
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

    /// <summary>Caller holds the run gate. A failed nonterminal write is logged; the run continues.</summary>
    private void WriteLocked(RunState state)
    {
        try
        {
            _store.Write(state.Manifest);
        }
        catch (Exception exception)
        {
            _log.LogError(exception, "Run {RunId}: manifest write failed.", state.Id);
        }
    }

    private RunManifest NewManifest(BacktestSettings settings, StrategyDescriptor descriptor)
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
            Symbols = settings.Symbols.ToArray(),
            Resolution = settings.Resolution,
            StartDate = settings.StartDate,
            EndDate = settings.EndDate,
            StartingCapital = settings.StartingCapital,
            MarginFactor = settings.MarginFactor,
            Sizer = settings.Sizer,
            CommissionPerShare = settings.CommissionPerShare,
            SlippagePercent = settings.SlippagePercent,
            Parameters = parameters,
            Requested = new RequestedSettings(
                settings.Symbols.ToArray(), settings.Resolution, settings.StartDate, settings.EndDate,
                settings.StartingCapital.ToString(CultureInfo.InvariantCulture),
                settings.MarginFactor.ToString(CultureInfo.InvariantCulture), settings.Sizer,
                settings.CommissionPerShare.ToString(CultureInfo.InvariantCulture),
                settings.SlippagePercent.ToString(CultureInfo.InvariantCulture),
                new Dictionary<string, string>(parameters, StringComparer.Ordinal)),
            Effective = EffectiveSettings.Unknown(),
            BuildAssembly = _options.AlgorithmAssembly,
            BuiltType = descriptor.TypeName,
            SourceRevision = "unavailable",
            CreatedUtc = now,
            UpdatedUtc = now,
            Events = new List<RunEvent>()
        };
        _store.Append(manifest, RunStatus.Queued, "info", "run-queued");
        return manifest;
    }

    /// <summary>
    /// Copies the configured build (and its pdb, so Lean loads these exact bytes) into the run
    /// folder. The manifest digest is of this immutable copy, which is what Lean is pointed at.
    /// </summary>
    private string SnapshotBuild(RunManifest manifest)
    {
        var source = _catalog.AssemblyPath;
        var name = Path.GetFileName(source);
        var bytes = File.ReadAllBytes(source);
        Directory.CreateDirectory(_store.Leaf(manifest.Id, "build"));
        WriteNew(_store.Leaf(manifest.Id, "build/" + name), bytes);
        var pdb = Path.ChangeExtension(source, ".pdb");
        if (File.Exists(pdb))
        {
            WriteNew(_store.Leaf(manifest.Id, "build/" + Path.GetFileName(pdb)), File.ReadAllBytes(pdb));
        }
        var digest = StrategyCatalog.Digest(bytes);
        manifest.LaunchedAssembly = "build/" + name;
        manifest.BuildDigest = "sha256:" + digest;
        return digest;
    }

    private static void WriteNew(string path, byte[] bytes)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    private async Task SeamAsync(string name)
    {
        var gate = Gate;
        if (gate != null)
        {
            await gate(name).ConfigureAwait(false);
        }
    }

    private void LockedSeam(string name) => LockedGate?.Invoke(name);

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
        // Run-local values are assigned last, so they override anything inherited from the host.
        var privateTemp = _store.Leaf(id, ".tmp");
        Directory.CreateDirectory(privateTemp);
        startInfo.Environment["TMPDIR"] = privateTemp;
        startInfo.Environment[ChildProcess.MarkerVariable] = id;
        return startInfo;
    }

    private static string ResolveDotnet(string configured)
    {
        if (string.IsNullOrWhiteSpace(configured)) return "dotnet";
        if (Path.IsPathRooted(configured))
        {
            return File.Exists(configured) ? configured : throw new LaunchPreconditionException();
        }
        if (!configured.Contains('/')) return configured;
        throw new LaunchPreconditionException();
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
        public bool PersistFailed { get; set; }

        public bool CancelRequested()
        {
            lock (Gate)
            {
                return CancelAccepted;
            }
        }
    }
}
