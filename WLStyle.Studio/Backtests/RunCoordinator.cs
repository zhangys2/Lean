using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Backtests;

/// <summary>
/// One active job at a time. Owns the queued → starting → running → finalizing →
/// completed|failed|cancelled state machine, truthful event phases, cancellation, timeout and
/// restart reconciliation. Terminal manifests are immutable; cancellation never writes completed.
/// </summary>
public sealed class RunCoordinator
{
    private readonly object _gate = new();
    private readonly RunStore _store;
    private readonly RootedPathResolver _resolver;
    private readonly BacktestRunOptions _options;
    private readonly StrategyCatalog _catalog;
    private readonly RunConfigWriter _configWriter;
    private readonly ConcurrentDictionary<string, ActiveRun> _active = new(StringComparer.Ordinal);

    public RunCoordinator(StudioRootPaths roots, RootedPathResolver resolver, BacktestRunOptions options)
    {
        ArgumentNullException.ThrowIfNull(roots);
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _store = new RunStore(resolver);
        _catalog = new StrategyCatalog(roots, resolver, options);
        _configWriter = new RunConfigWriter(roots, resolver, options);
        _store.Reconcile();
    }

    public IReadOnlyList<RunManifest> List() => _store.List();

    public RunManifest? Get(string id) => _store.Exists(id) ? _store.Load(id) : null;

    public IReadOnlyList<RunEvent> Events(string id)
    {
        if (_active.TryGetValue(id, out var active))
        {
            lock (active.EventGate)
            {
                return active.Events.ToArray();
            }
        }
        return _store.Exists(id) ? _store.Load(id).Events.ToArray() : Array.Empty<RunEvent>();
    }

    /// <summary>One active job at a time; a terminal manifest is kept as history until deleted.</summary>
    public bool HasActiveJob() => _active.Values.Any(run =>
    {
        if (run.Finished)
        {
            return false;
        }
        // The terminal manifest is written before the finally block removes the entry. Treat a
        // terminal manifest as inactive immediately so a new POST is not rejected by a race.
        var manifest = _store.Exists(run.Id) ? _store.Load(run.Id) : null;
        return manifest == null || !RunStatus.IsTerminal(manifest.Status);
    });

    public RunManifest Start(BacktestSettings settings)
    {
        var descriptor = _catalog.Find(settings?.Strategy)
                         ?? throw new ArgumentException(
                             $"Unsupported strategy '{settings?.Strategy}'.", nameof(settings));
        var errors = BacktestValidation.Validate(settings, _catalog, _resolver);
        if (errors.Count != 0)
        {
            throw new ArgumentException(string.Join("; ", errors.Select(error => $"{error.Field}: {error.Message}")));
        }

        var id = RunStore.NewId();
        var now = DateTimeOffset.UtcNow;
        var source = RunStore.ReadSourceInfo(_resolver.Resolve(StudioRootPaths.NameOfLeanCheckout, "."), _resolver);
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
            SourceRevision = source.Revision,
            SourceHash = source.Hash,
            CreatedUtc = now,
            UpdatedUtc = now,
            Events = new List<RunEvent>
            {
                new(now, RunStatus.Queued, "info", $"Run queued for {descriptor.TypeName}.")
            }
        };

        lock (_gate)
        {
            if (HasActiveJob())
            {
                throw new InvalidOperationException(
                    "Another backtest is active. Wait for it to finish or cancel it first.");
            }
            _store.Create(manifest);
            var active = new ActiveRun(id, manifest);
            _active[id] = active;
            _ = Task.Run(() => ExecuteAsync(active));
        }
        return manifest;
    }

    /// <summary>Idempotent cancellation: kills and reaps the process tree, never writes completed.</summary>
    public bool Cancel(string id)
    {
        RunStore.ValidateId(id);
        if (!_store.Exists(id))
        {
            return false;
        }
        if (!_active.TryGetValue(id, out var active))
        {
            return true; // already terminal; cancellation is a no-op
        }
        Interlocked.Exchange(ref active.CancelRequested, 1);
        try
        {
            active.Cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The run finished between lookup and cancellation; the flag still records the request.
        }
        var child = active.Child;
        child?.KillTree();
        AppendEvent(active, id, "warning", "Cancellation requested; process tree terminated.");
        return true;
    }

    private async Task ExecuteAsync(ActiveRun active)
    {
        ChildProcess child = null;
        try
        {
            SetPhase(active, RunStatus.Starting, "Preparing private per-run config.");
            if (IsCancelled(active))
            {
                await FinishAsync(active, RunStatus.Cancelled, "Cancelled before launch.", null);
                return;
            }

            var runDirectory = _store.RunDirectory(active.Id);
            var configPath = _configWriter.Write(runDirectory, active.Manifest.Strategy,
                new BacktestSettings
                {
                    Strategy = active.Manifest.Strategy,
                    Symbols = active.Manifest.Symbols,
                    Resolution = active.Manifest.Resolution,
                    Parameters = active.Manifest.Parameters
                });
            _store.TryUpdate(active.Id, manifest =>
            {
                manifest.ConfigPath = Path.GetRelativePath(runDirectory, configPath).Replace('\\', '/');
                manifest.StdoutPath = "stdout.log";
                manifest.StderrPath = "stderr.log";
            });
            AppendEvent(active, active.Id, "info", "Private config written; Launcher config.json untouched.");

            SetPhase(active, RunStatus.Running, "Launcher started.");
            if (IsCancelled(active))
            {
                await FinishAsync(active, RunStatus.Cancelled, "Cancelled before launch.", null);
                return;
            }

            var startInfo = BuildStartInfo(configPath, active.Id);
            child = ChildProcess.Start(startInfo,
                Path.Combine(runDirectory, "stdout.log"),
                Path.Combine(runDirectory, "stderr.log"),
                _options.MaxLogBytes, _options.MaxExcerptLines,
                line => AppendEvent(active, RunStatus.Running, "log", line));
            active.Child = child;
            var started = DateTimeOffset.UtcNow;
            _store.TryUpdate(active.Id, manifest => manifest.StartedUtc = started);
            AppendEvent(active, RunStatus.Running, "info", "Child process launched with an argument list.");

            var waitTask = child.WaitAsync();
            using var timeoutCancellation = new CancellationTokenSource();
            var timeoutTask = Task.Delay(TimeSpan.FromSeconds(_options.TimeoutSeconds), timeoutCancellation.Token);
            var first = await Task.WhenAny(waitTask, timeoutTask).ConfigureAwait(false);
            if (first == timeoutTask && !waitTask.IsCompleted)
            {
                Interlocked.Exchange(ref active.TimedOut, 1);
                AppendEvent(active, RunStatus.Running, "warning",
                    $"Timeout after {_options.TimeoutSeconds}s; killing the process tree.");
                child.KillTree();
            }
            var exitCode = await waitTask.ConfigureAwait(false);

            SetPhase(active, RunStatus.Finalizing, "Checking run artifacts.");
            if (IsCancelled(active))
            {
                await FinishAsync(active, RunStatus.Cancelled, "Cancelled by user.", exitCode);
                return;
            }
            if (IsTimedOut(active))
            {
                await FinishAsync(active, RunStatus.Failed,
                    $"Timeout after {_options.TimeoutSeconds}s.", exitCode);
                return;
            }
            if (exitCode != 0)
            {
                await FinishAsync(active, RunStatus.Failed,
                    $"Launcher exited with code {exitCode}.", exitCode);
                return;
            }
            if (!HasResultArtifact(runDirectory))
            {
                await FinishAsync(active, RunStatus.Failed, "Launcher produced no result JSON.", exitCode);
                return;
            }

            await FinishAsync(active, RunStatus.Completed, null, exitCode);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            child?.KillTree();
            var reason = Truncate(exception.Message);
            await FinishAsync(active, RunStatus.Failed, reason, child?.ExitCode);
        }
        finally
        {
            active.Child = null;
            lock (active.EventGate)
            {
                active.Finished = true;
            }
            _active.TryRemove(active.Id, out _);
            active.Cancellation.Dispose();
        }
    }

    private async Task FinishAsync(ActiveRun active, string status, string reason, int? exitCode)
    {
        var completed = DateTimeOffset.UtcNow;
        var terminalMessage = status == RunStatus.Completed
            ? "Run completed; result is available."
            : $"Run {status}. {reason}";
        var events = Snapshot(active).Concat(new[]
        {
            new RunEvent(completed, status, status == RunStatus.Completed ? "info" : "warning", terminalMessage)
        }).TakeLast(_options.MaxEventCount).ToList();
        var written = _store.TryUpdate(active.Id, manifest =>
        {
            manifest.Status = status;
            manifest.Phase = status;
            manifest.FailureReason = reason ?? string.Empty;
            manifest.ExitCode = exitCode;
            manifest.CompletedUtc = completed;
            if (status == RunStatus.Completed)
            {
                manifest.ResultId = active.Id;
            }
            manifest.Events = events;
        });
        if (!written && !_store.Exists(active.Id))
        {
            return;
        }
        AppendEvent(active, status, status == RunStatus.Completed ? "info" : "warning",
            status == RunStatus.Completed ? "Run completed; result is available." : $"Run {status}. {reason}");
        await Task.CompletedTask;
    }

    private void SetPhase(ActiveRun active, string phase, string message)
    {
        var now = DateTimeOffset.UtcNow;
        _store.TryUpdate(active.Id, manifest =>
        {
            manifest.Status = phase;
            manifest.Phase = phase;
            manifest.Events = Snapshot(active).ToList();
            RunStore.AppendEvent(manifest, new RunEvent(now, phase, "info", message), _options.MaxEventCount);
        });
        AppendEvent(active, phase, "info", message);
    }

    private ProcessStartInfo BuildStartInfo(string configPath, string id)
    {
        string fileName;
        var arguments = new List<string>();
        if (string.Equals(_options.LauncherKind, "executable", StringComparison.OrdinalIgnoreCase))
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
        // Pass the box-approved pythonnet environment through to the child; never hardcode a
        // machine-specific library path in committed code.
        foreach (var key in new[] { "PYTHONNET_PYDLL", "PYTHONPATH", "DOTNET_ROOT" })
        {
            var value = Environment.GetEnvironmentVariable(key);
            if (!string.IsNullOrWhiteSpace(value))
            {
                startInfo.Environment[key] = value;
            }
        }
        var temp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "tmp");
        Directory.CreateDirectory(temp);
        startInfo.Environment["TMPDIR"] = temp;
        startInfo.Environment["STUDIO_RUN_ID"] = id;
        return startInfo;
    }

    private static string ResolveDotnet(string configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            return "dotnet";
        }
        if (Path.IsPathRooted(configured) && File.Exists(configured))
        {
            return configured;
        }
        if (!configured.Contains(Path.DirectorySeparatorChar) && !configured.Contains('/'))
        {
            return configured; // resolved from PATH, never through a shell
        }
        throw new InvalidOperationException("DotnetPath must be an existing absolute path or a command name.");
    }

    private static bool HasResultArtifact(string runDirectory)
    {
        if (!Directory.Exists(runDirectory))
        {
            return false;
        }
        return Directory.EnumerateFiles(runDirectory, "*.json", SearchOption.TopDirectoryOnly)
            .Any(path =>
            {
                var name = Path.GetFileName(path);
                return name.Equals("result.json", StringComparison.OrdinalIgnoreCase)
                       || name.EndsWith("-summary.json", StringComparison.OrdinalIgnoreCase);
            });
    }

    private static bool IsCancelled(ActiveRun active) => Volatile.Read(ref active.CancelRequested) == 1;

    private static bool IsTimedOut(ActiveRun active) => Volatile.Read(ref active.TimedOut) == 1;

    private void AppendEvent(ActiveRun active, string phase, string level, string message)
    {
        lock (active.EventGate)
        {
            active.Events.Add(new RunEvent(DateTimeOffset.UtcNow, phase, level, Truncate(message)));
            while (active.Events.Count > _options.MaxEventCount)
            {
                active.Events.RemoveAt(0);
            }
        }
    }

    private IReadOnlyList<RunEvent> Snapshot(ActiveRun active)
    {
        lock (active.EventGate)
        {
            return active.Events.ToArray();
        }
    }

    private static string Truncate(string text) =>
        string.IsNullOrEmpty(text) ? string.Empty : text.Length <= 512 ? text : text[..512];

    private sealed class ActiveRun
    {
        public ActiveRun(string id, RunManifest manifest)
        {
            Id = id;
            Manifest = manifest;
        }

        public string Id { get; }
        public RunManifest Manifest { get; }
        public CancellationTokenSource Cancellation { get; } = new();
        public int CancelRequested;
        public int TimedOut;
        public ChildProcess Child { get; set; }
        public List<RunEvent> Events { get; } = new();
        public object EventGate { get; } = new();
        public bool Finished { get; set; }
    }
}

/// <summary>Process-wide registry keyed by the configured results root, so each host has one coordinator.</summary>
public static class RunCoordinatorRegistry
{
    private static readonly ConcurrentDictionary<string, RunCoordinator> Coordinators = new(StringComparer.Ordinal);

    public static RunCoordinator For(StudioRootPaths roots, RootedPathResolver resolver, BacktestRunOptions options)
    {
        var key = resolver.Resolve(StudioRootPaths.NameOfResults, ".");
        return Coordinators.GetOrAdd(key, _ => new RunCoordinator(roots, resolver, options));
    }
}
