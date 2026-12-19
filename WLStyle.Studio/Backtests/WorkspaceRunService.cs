using System.Text.RegularExpressions;
using WLStyle.Studio.Editor;

namespace QuantConnect.WLStyle.Studio.Backtests;

/// <summary>
/// One request compiles one workspace strategy and backtests exactly that build. The selected
/// file plus shared/** is compiled against the assemblies beside the configured launcher; the
/// built bytes must yield exactly one runnable WLStrategyBase type, and the run snapshots those
/// bytes and their sources. Built-in strategies keep running through POST /api/backtests.
/// </summary>
public sealed class WorkspaceRunService(StrategyWorkspace workspace, CompileService compile,
    RunCoordinator coordinator, StudioSettingsStore settingsStore)
{
    private static readonly Regex SafeFieldPattern = new("^[A-Za-z][A-Za-z0-9_-]{0,39}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public async Task<RunView> StartAsync(WorkspaceRunRequest request, CancellationToken cancellationToken)
    {
        if (request == null)
        {
            throw new EditorValidationException("A JSON body is required.");
        }
        if (request.Unknown.Count != 0)
        {
            throw new SettingsRejectedException(request.Unknown.Keys
                .Select(name => new ValidationError(SafeField(name), "Unrecognized setting.")).ToArray());
        }
        if (string.IsNullOrWhiteSpace(request.Path))
        {
            throw new EditorValidationException("A workspace path is required.");
        }
        if (string.IsNullOrWhiteSpace(request.SourceHash))
        {
            throw new EditorValidationException("A source hash is required.");
        }
        if (request.Settings == null)
        {
            throw new EditorValidationException("Settings are required.");
        }

        // Bad paths are client errors and surface before any compile or admission check. A path
        // named by a rename record that could not be finished is refused first, so a half-moved
        // strategy is a 409 "rename-pending" rather than a 404 or a run without an id.
        workspace.RefuseIfRenamePendingPath(request.Path);
        workspace.ValidateSourcePath(request.Path);

        // One run at a time: checked before compiling and again at admission.
        if (coordinator.HasActiveRun)
        {
            throw new RunActiveException();
        }

        WorkspaceCompileResult compiled;
        try
        {
            compiled = await compile.CompileWorkspaceAsync(
                new CompileRequestDto(request.SourceHash, request.Path), cancellationToken).ConfigureAwait(false);
        }
        catch (EditorNotFoundException)
        {
            // The file vanished after validation: it no longer matches the requested hash.
            throw new WorkspaceSourceChangedException();
        }
        if (compiled.Outcome == WorkspaceCompileOutcome.SourceChanged)
        {
            throw new WorkspaceSourceChangedException();
        }
        if (compiled.Outcome == WorkspaceCompileOutcome.Cancelled)
        {
            // A client disconnect cancels the compile; surface cancellation, not a 422.
            throw new OperationCanceledException(cancellationToken);
        }
        if (compiled.Outcome != WorkspaceCompileOutcome.Success)
        {
            throw new WorkspaceCompileFailedException(compiled);
        }

        IReadOnlyList<string> typeNames;
        try
        {
            typeNames = StrategyCatalog.ReadStrategyTypeNames(compiled.Assembly);
        }
        catch (Exception exception) when (exception is BadImageFormatException or ArgumentException
                                           or InvalidOperationException)
        {
            throw new WorkspaceCompileFailedException(compiled);
        }
        if (typeNames.Count != 1)
        {
            var diagnostic = new CompileDiagnosticDto(request.Path, 0, 0, 0, 0, "error",
                typeNames.Count == 0 ? "STUDIO005" : "STUDIO006",
                typeNames.Count == 0
                    ? "The compiled file contains no runnable WLStrategyBase strategy."
                    : $"The compiled file contains {typeNames.Count} runnable strategies; exactly one is required.");
            throw new WorkspaceCompileFailedException(compiled with
            {
                Diagnostics = compiled.Diagnostics.Concat(new[] { diagnostic }).ToArray()
            });
        }
        var typeName = typeNames[0];

        // The one runnable type must be declared in the selected file, not only in shared/**:
        // otherwise a strategy living in shared/ would run when any file is selected. Decided from
        // the build's portable pdb (method documents plus Roslyn's TypeDefinitionDocuments custom
        // debug information), never by text search; a partial class with a part in the selected
        // file counts as declared there. Unreadable symbols fail closed.
        var declaredInSelectedFile = compiled.TypeDeclarations != null
            && compiled.TypeDeclarations.TryGetValue(typeName, out var declaringFiles)
            && declaringFiles.Contains(request.Path, StringComparer.Ordinal);
        if (!declaredInSelectedFile)
        {
            var diagnostic = new CompileDiagnosticDto(request.Path, 0, 0, 0, 0, "error",
                "STUDIO008",
                compiled.TypeDeclarations == null
                    ? "The build's portable symbols could not be read, so the strategy's declaring file cannot be verified."
                    : $"The runnable strategy {typeName} is not declared in the selected file '{request.Path}'; select the file that declares it.");
            throw new WorkspaceCompileFailedException(compiled with
            {
                Diagnostics = compiled.Diagnostics.Concat(new[] { diagnostic }).ToArray()
            });
        }

        var descriptor = coordinator.Catalog.DescribeFromBytes(compiled.Assembly, typeName);
        if (descriptor == null)
        {
            throw new WorkspaceCompileFailedException(compiled);
        }

        // Parameters come from the exact compiled snapshot (never the live file): the bound
        // AddParameter calls of the strategy class and its in-set base classes, read from one
        // in-memory compilation against the same references the run build used. They are validated
        // with the existing checks — unknown, non-editable ("set in code", duplicates) or
        // out-of-range values are rejected with 400 before any run is admitted — and only supplied
        // values reach Lean through the existing manifest.Parameters path.
        var references = StrategySemantics.AnalysisReferences(compile.RunAssemblyReferences);
        // The scan parses with the symbols of the configuration the run build itself uses.
        var scan = WorkspaceParameters.Scan(compiled.Sources, request.Path, references,
            WorkspaceBuildIdentity.Configuration);
        var parameterDescriptors = scan.Parameters.Select(parameter => new ParameterDescriptor(
                parameter.Name, parameter.Type, parameter.Default, parameter.Min, parameter.Max,
                parameter.Step,
                parameter.Editable ? StrategyCatalog.MetadataAvailable : StrategyCatalog.MetadataUnavailable,
                parameter.Reason, parameter.Editable))
            .ToArray();
        descriptor = descriptor with
        {
            Parameters = parameterDescriptors,
            ParametersApplicable = parameterDescriptors.Any(parameter => parameter.Applicable),
            ParametersFromSourceScan = true
        };

        // The scorecard switch is reserved: Studio sends it with every workspace run, so a strategy
        // knob of this name would collide with the sent key and fail in the engine with a type parse
        // error. Refuse the run here with a clear error instead.
        if (parameterDescriptors.Any(parameter =>
                string.Equals(parameter.Name, SettingKeys.ScoreCard, StringComparison.OrdinalIgnoreCase)))
        {
            throw new SettingsRejectedException(new[]
            {
                new ValidationError("parameters",
                    $"A strategy parameter named '{SettingKeys.ScoreCard}' is reserved by Studio; rename the parameter.")
            });
        }

        // The compiled file defines the strategy; a request-carried strategy name is not
        // authoritative and is replaced with the type the build actually contains.
        var settings = request.Settings;
        settings.Strategy = typeName;

        // Workspace runs capture chart data for their own symbols by default: when the request
        // does not mention chart capture, capture is enabled for the run's symbols — the first
        // 8 the engine's ticker grammar accepts, duplicates removed — and stays off when no
        // symbol is known or capturable. Symbols are normalized (trimmed, upper-cased) before the
        // check, as the run itself treats them, so a lower-case ticker the run trades (spy) is
        // captured as SPY. The manifest records the capture actually requested, so
        // the page can say which symbols were left out. An explicit captureCharts request wins.
        // Capture only writes chart artifacts; it never changes trading results (proved by the
        // real-engine test that runs the same strategy with and without it).
        if (settings.CaptureCharts == null)
        {
            var capturable = (settings.Symbols ?? Array.Empty<string>())
                .Select(BacktestValidation.NormalizeEngineSymbol)
                .Where(BacktestValidation.IsEngineSymbol)
                .Distinct(StringComparer.Ordinal)
                .Take(ChartCaptureBudget.MaxSymbols)
                .ToArray();
            if (capturable.Length > 0)
            {
                settings.CaptureCharts = new ChartCaptureSettings { Enabled = true, Symbols = capturable };
            }
        }

        var build = new WorkspaceBuild(request.Path, compiled.AggregateHash,
            compiled.Sources.ToDictionary(pair => pair.Key, pair => SourceHash.Compute(pair.Value),
                StringComparer.Ordinal),
            compiled.Sources, compiled.Assembly, compiled.Symbols);
        // The remembered-settings id is created on first need so runs can be found after a
        // rename; a corrupt settings file is left untouched and the run carries no id.
        var strategyId = settingsStore.GetOrCreateId(request.Path);
        return await coordinator.StartWorkspaceAsync(settings, descriptor, build, cancellationToken,
            strategyId).ConfigureAwait(false);
    }

    private static string SafeField(string name) =>
        name != null && SafeFieldPattern.IsMatch(name) ? name : "request";
}
