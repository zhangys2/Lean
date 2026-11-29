using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.ResultImport;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Backtests;

public enum CancelOutcome { Accepted, AlreadyAccepted, AlreadyTerminal, NotFound }

/// <summary>
/// Host-owned runner with one synchronization point for cancel acceptance and terminal commit.
/// All browser-facing text is an allowlisted code; raw child output stays on disk.
/// </summary>
public sealed class RunCoordinator
{
    private readonly RunStore _store;
    private readonly BacktestRunOptions _options;
    private readonly StrategyCatalog _catalog;
    private readonly RunConfigWriter _configWriter;
    private readonly ResultImporter _importer;
    private readonly ConcurrentDictionary<string, RunState> _active = new(StringComparer.Ordinal);

    public RunCoordinator(StudioRootPaths roots, RootedPathResolver resolver,
        BacktestRunOptions options, ResultImporter importer)
    {
        ArgumentNullException.ThrowIfNull(roots);
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _importer = importer ?? throw new ArgumentNullException(nameof(importer));
        _store = new RunStore(roots, resolver);
        _catalog = new StrategyCatalog(roots, resolver, options);
        _configWriter = new RunConfigWriter(roots, resolver, options);
        _store.Reconcile();
    }

    private readonly RootedPathResolver _resolver;

    /// <summary>Deterministic test seams. Gates are awaited by the worker; no sleeps are needed.</summary>
    public Func<string, Task> Gate { get; set; }

    public Func<ProcessStartInfo, IChildProcess> ChildFactory { get; set; }

    public StrategyCatalog Catalog => _catalog;

    public RootedPathResolver Resolver => _resolver;

    public IReadOnlyList<RunManifest> List() => _store.List();

    public RunManifest? Get(string id) => _store.Exists(id) ? _store.Load(id) : null;

    public IReadOnlyList<RunEvent> Events(string id)
    {
        RunStore.ValidateId(id);
        return _store.Exists(id) ? _store.Load(id).Events.ToArray() : Array.Empty<RunEvent>();
    }

    public bool HasActiveJob() => _active.Values.Any(state =>
    {
        lock (state.Gate)
        {
            return !state.Finished && !state.Committed;
        }
    });

    public RunManifest Start(BacktestSettings settings)
    {
        var descriptor = _catalog.Find(settings?.Strategy)
                         ?? throw new ArgumentException("Unsupported strategy.");
        var errors = BacktestValidation.Validate(settings, descriptor, _resolver);
        if (errors.Count != 0)
        {
            throw new ArgumentException("Settings validation failed.");
        }

        var id = RunStore.NewId();
        var now = DateTimeOffset.UtcNow;
        var buildPath = _resolver.Resolve(StudioRootPaths.NameOfLeanCheckout, _options.AlgorithmAssembly);
        var (digest, revision) = RunStore.ReadBuildIdentity(buildPath);
        var manifest = new RunManifest
        {
            Id = id,
            Status = RunStatus.Queued,
            Phase = RunStatus.Queued,
            Strategy = descriptor.TypeName,
            Dataset = settings.Dataset,
            Symbols = (settings.Symbols ?? Array.Empty<string>()).ToArray(),
            Resolution = settings.Resolution,
            StartDate = settings.StartDate,
            EndDate = settings.EndDate,
            StartingCapital = settings.StartingCapital,
            MarginFactor = settings.MarginFactor,
            Sizer = settings.Sizer,
            CommissionPerShare = settings.CommissionPerShare,
            SlippagePercent = settings.SlippagePercent,
            Parameters = new Dictionary<string, string>(settings.Parameters ?? new Dictionary<string, string>(),
                StringComparer.Ordinal),
            Requested = new RequestedSettings(
                (settings.Symbols ?? Array.Empty<string>()).ToArray(), settings.Resolution,
                settings.StartDate, settings.EndDate,
                settings.StartingCapital.ToString(CultureInfo.InvariantCulture),
                settings.MarginFactor.ToString(CultureInfo.InvariantCulture), settings.Sizer,
                settings.CommissionPerShare.ToString(CultureInfo.InvariantCulture),
                settings.SlippagePercent.ToString(CultureInfo.InvariantCulture),
                new Dictionary<string, string>(settings.Parameters ?? new Dictionary<string, string>(),
                    StringComparer.Ordinal)),
            Effective = EffectiveSettings.Unknown(),
            BuildAssembly = _options.AlgorithmAssembly,
            BuildDigest = digest,
            SourceRevision = revision,
            BuiltType = descriptor.TypeName,
            CreatedUtc = now,
            UpdatedUtc = now,
            Events = new List<RunEvent>()
        };
        RunStore.Append(manifest, RunStatus.Queued, "info", "run-queued");

        var state = new RunState(id);
        if (_active.Values.Any(existing =>
                {
                    lock (existing.Gate)
                    {
                        return !existing.Finished && !existing.Committed;
                    }
                }))
        {
            throw new InvalidOperationException("Another backtest is active.");
        }
        _store.Create(manifest);
        Remember(state, manifest);
        _active[id] = state;
        _ = Task.Run(() => ExecuteAsync(state));
        return manifest;
    }

    /// <summary>Single synchronization point: cancel acceptance and terminal commit share one lock.</summary>
    public CancelOutcome Cancel(string id)
    {
        RunStore.ValidateId(id);
        if (!_active.TryGetValue(id, out var state))
        {
            return _store.Exists(id) ? CancelOutcome.AlreadyTerminal : CancelOutcome.NotFound;
        }
        string finalStatus;
        lock (state.Gate)
        {
            if (state.Committed)
            {
                return CancelOutcome.AlreadyTerminal;
            }
            finalStatus = state.Status;
            if (state.CancelAccepted)
            {
                return CancelOutcome.AlreadyAccepted;
            }
            state.CancelAccepted = true;
        }
        _store.TryUpdate(id, manifest => RunStore.Append(manifest, finalStatus, "warning", "cancel-requested"));
        var child = state.Child;
        if (child != null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await child.TeardownAsync("cancel").ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Safe code is committed by the worker; raw failure text is never published.
                }
            });
        }
        return CancelOutcome.Accepted;
    }

    /// <summary>Startup/shutdown hook: cancel and reap active children before the host stops.</summary>
    public async Task ShutdownAsync()
    {
        var states = _active.Values.ToArray();
        foreach (var state in states)
        {
            lock (state.Gate)
            {
                state.CancelAccepted = true;
            }
            var child = state.Child;
            if (child != null)
            {
                try
                {
                    await child.TeardownAsync("shutdown").ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }
            await CommitAsync(state, RunStatus.Cancelled, FailureCodes.Shutdown).ConfigureAwait(false);
        }
    }

    private async Task ExecuteAsync(RunState state)
    {
        IChildProcess child = null;
        try
        {
            await PhaseAsync(state, RunStatus.Starting, "run-starting").ConfigureAwait(false);
            await GateAsync("prelaunch").ConfigureAwait(false);
            var cancelledBeforeLaunch = state.CancelRequested();
            if (cancelledBeforeLaunch)
            {
                // Cancel before launch: no child is ever created.
                await FinishAsync(state, RunStatus.Cancelled, FailureCodes.Cancelled).ConfigureAwait(false);
                return;
            }

            var runDirectory = _store.RunDirectory(state.Id);
            string configPath;
            try
            {
                configPath = _configWriter.Write(runDirectory, state.Manifest.Strategy,
                    new BacktestSettings { Strategy = state.Manifest.Strategy, Parameters = state.Manifest.Parameters });
            }
            catch (Exception)
            {
                await FinishAsync(state, RunStatus.Failed, FailureCodes.ConfigFailed).ConfigureAwait(false);
                return;
            }
            _store.TryUpdate(state.Id, manifest =>
            {
                manifest.ConfigPath = Path.GetRelativePath(runDirectory, configPath).Replace('\\', '/');
                manifest.StdoutPath = "stdout.log";
                manifest.StderrPath = "stderr.log";
            });

            var startInfo = BuildStartInfo(configPath, state.Id, runDirectory);
            child = ChildFactory?.Invoke(startInfo) ?? ChildProcess.Start(startInfo,
                _store.Leaf(state.Id, "stdout.log"), _store.Leaf(state.Id, "stderr.log"),
                state.Id, _options);
            bool cancelled;
            lock (state.Gate)
            {
                state.Child = child;
                cancelled = state.CancelAccepted;
            }
            if (cancelled)
            {
                await child.TeardownAsync("cancel").ConfigureAwait(false);
                await FinishAsync(state, RunStatus.Cancelled, FailureCodes.Cancelled).ConfigureAwait(false);
                return;
            }

            // Running is published only after a successful process start.
            await PhaseAsync(state, RunStatus.Running, "launcher-started").ConfigureAwait(false);
            var started = DateTimeOffset.UtcNow;
            _store.TryUpdate(state.Id, manifest => manifest.StartedUtc = started);

            using var timeoutCancellation = new CancellationTokenSource();
            var waitTask = child.WaitAsync(timeoutCancellation.Token);
            var timeoutTask = Task.Delay(TimeSpan.FromSeconds(_options.TimeoutSeconds), timeoutCancellation.Token);
            var first = await Task.WhenAny(waitTask, timeoutTask).ConfigureAwait(false);
            var timedOut = false;
            if (first == timeoutTask && !waitTask.IsCompleted)
            {
                lock (state.Gate)
                {
                    timedOut = !state.CancelAccepted;
                    state.TimedOut = timedOut;
                }
                if (timedOut)
                {
                    await PhaseAsync(state, RunStatus.Finalizing, "timeout-teardown").ConfigureAwait(false);
                    await child.TeardownAsync("timeout").ConfigureAwait(false);
                }
            }
            int exitCode;
            try
            {
                exitCode = await waitTask.ConfigureAwait(false);
            }
            catch (Exception)
            {
                exitCode = -1;
            }
            await GateAsync("postexit").ConfigureAwait(false);
            if (state.CancelRequested())
            {
                await child.TeardownAsync("cancel").ConfigureAwait(false);
                await FinishAsync(state, RunStatus.Cancelled, FailureCodes.Cancelled, exitCode).ConfigureAwait(false);
                return;
            }
            if (timedOut)
            {
                await FinishAsync(state, RunStatus.Failed, FailureCodes.Timeout, exitCode).ConfigureAwait(false);
                return;
            }

            await PhaseAsync(state, RunStatus.Finalizing, "run-finalizing").ConfigureAwait(false);
            if (exitCode != 0)
            {
                await FinishAsync(state, RunStatus.Failed, FailureCodes.EngineError, exitCode).ConfigureAwait(false);
                return;
            }

            await GateAsync("precommit").ConfigureAwait(false);
            if (state.CancelRequested())
            {
                await FinishAsync(state, RunStatus.Cancelled, FailureCodes.Cancelled, exitCode).ConfigureAwait(false);
                return;
            }

            // A2's importer decides importability before completed/link is published.
            EffectiveSettings effective;
            try
            {
                if (!_importer.TryImport(state.Id, out var document) || document == null)
                {
                    await FinishAsync(state, RunStatus.Failed, FailureCodes.ResultMissing, exitCode).ConfigureAwait(false);
                    return;
                }
                effective = RunStore.EffectiveFrom(document);
            }
            catch (Exception)
            {
                await FinishAsync(state, RunStatus.Failed, FailureCodes.ResultMissing, exitCode).ConfigureAwait(false);
                return;
            }

            var committed = await CommitAsync(state, RunStatus.Completed, FailureCodes.None, exitCode,
                effective).ConfigureAwait(false);
            if (!committed)
            {
                // Cancel won the single synchronization point.
                await child.TeardownAsync("cancel").ConfigureAwait(false);
                await FinishAsync(state, RunStatus.Cancelled, FailureCodes.Cancelled, exitCode).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            if (child != null)
            {
                try
                {
                    await child.TeardownAsync("fault").ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }
            await FinishAsync(state, RunStatus.Failed, FailureCodes.UnknownError).ConfigureAwait(false);
        }
        finally
        {
            lock (state.Gate)
            {
                state.Finished = true;
            }
            _active.TryRemove(state.Id, out _);
        }
    }

    private async Task<bool> FinishAsync(RunState state, string status, string code, int? exitCode = null,
        EffectiveSettings? effective = null)
    {
        return await CommitAsync(state, status, code, exitCode, effective).ConfigureAwait(false);
    }

    private Task<bool> CommitAsync(RunState state, string status, string code, int? exitCode = null,
        EffectiveSettings? effective = null)
    {
        string committedStatus;
        string committedCode;
        lock (state.Gate)
        {
            if (state.Committed || state.CancelAccepted)
            {
                committedStatus = state.CancelAccepted ? RunStatus.Cancelled : state.Status;
                committedCode = state.CancelAccepted ? FailureCodes.Cancelled : code;
            }
            else
            {
                committedStatus = status;
                committedCode = code;
            }
            state.Committed = true;
            state.Status = committedStatus;
        }
        var now = DateTimeOffset.UtcNow;
        var updated = _store.TryUpdate(state.Id, manifest =>
        {
            manifest.Status = committedStatus;
            manifest.Phase = committedStatus;
            manifest.FailureCode = committedCode;
            manifest.FailureReason = committedCode;
            manifest.ExitCode = exitCode;
            manifest.CompletedUtc = now;
            if (committedStatus == RunStatus.Completed && effective != null)
            {
                manifest.Effective = effective;
                manifest.ResultId = state.Id;
            }
            RunStore.Append(manifest, committedStatus,
                committedStatus == RunStatus.Completed ? "info" : "warning",
                committedStatus == RunStatus.Completed ? "run-completed" : "run-" + committedCode);
        });
        return Task.FromResult(committedStatus == status && updated);
    }

    private async Task PhaseAsync(RunState state, string phase, string code)
    {
        string current;
        lock (state.Gate)
        {
            if (state.Committed || state.CancelAccepted)
            {
                return;
            }
            state.Status = phase;
            current = phase;
        }
        _store.TryUpdate(state.Id, manifest =>
        {
            manifest.Status = current;
            manifest.Phase = current;
            RunStore.Append(manifest, current, "info", code);
        });
        await Task.CompletedTask;
    }

    private async Task GateAsync(string name)
    {
        var gate = Gate;
        if (gate != null)
        {
            await gate(name).ConfigureAwait(false);
        }
    }

    private ProcessStartInfo BuildStartInfo(string configPath, string id, string runDirectory)
    {
        string fileName;
        var arguments = new List<string>();
        if (_options.LauncherKind == "executable")
        {
            fileName = _resolver.Resolve(StudioRootPaths.NameOfLeanCheckout, _options.LauncherAssembly);
        }
        else
        {
            fileName = ResolveDotnet(_options.DotnetPath);
            arguments.Add(_resolver.Resolve(StudioRootPaths.NameOfLeanCheckout, _options.LauncherAssembly));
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
        foreach (var key in new[] { "PYTHONNET_PYDLL", "PYTHONPATH", "DOTNET_ROOT" })
        {
            var value = Environment.GetEnvironmentVariable(key);
            if (!string.IsNullOrWhiteSpace(value))
            {
                startInfo.Environment[key] = value;
            }
        }
        var privateTemp = _store.Leaf(id, ".tmp");
        Directory.CreateDirectory(privateTemp);
        startInfo.Environment["TMPDIR"] = privateTemp;
        startInfo.Environment["STUDIO_RUN_ID"] = id;
        return startInfo;
    }

    private static string ResolveDotnet(string configured)
    {
        if (string.IsNullOrWhiteSpace(configured)) return "dotnet";
        if (Path.IsPathRooted(configured) && File.Exists(configured)) return configured;
        if (!configured.Contains(Path.DirectorySeparatorChar) && !configured.Contains('/')) return configured;
        throw new InvalidOperationException("DotnetPath must be an existing absolute path or a command name.");
    }

    private sealed class RunState
    {
        public RunState(string id) => Id = id;

        public string Id { get; }
        public object Gate { get; } = new();
        public string Status { get; set; } = RunStatus.Queued;
        public bool CancelAccepted { get; set; }
        public bool Committed { get; set; }
        public bool Finished { get; set; }
        public bool TimedOut { get; set; }
        public IChildProcess Child { get; set; }
        public RunManifest Manifest { get; set; }

        public bool CancelRequested()
        {
            lock (Gate)
            {
                return CancelAccepted;
            }
        }
    }

    // The initial manifest is kept on the state for traceability without exposing raw text.
    private void Remember(RunState state, RunManifest manifest) => state.Manifest = manifest;
}
