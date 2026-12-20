using QuantConnect.WLStyle.Studio.Api;
using QuantConnect.WLStyle.Studio.Backtests;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.ResultImport;
using QuantConnect.WLStyle.Studio.OptimizerImport;
using QuantConnect.WLStyle.Studio.Security;
using WLStyle.Studio.Api;
using WLStyle.Studio.Editor;

namespace QuantConnect.WLStyle.Studio;

/// <summary>Builds the Studio web host with explicit roots and no default remote exposure.</summary>
public static class StudioHost
{
    public static WebApplicationBuilder CreateBuilder(string[] args, string contentRoot = null)
    {
        return WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = string.IsNullOrEmpty(contentRoot) ? Directory.GetCurrentDirectory() : contentRoot
        });
    }

    public static WebApplication Build(WebApplicationBuilder builder, Action<WebApplication> configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        RejectAlternateBindSources(builder);

        var options = builder.Configuration.GetSection(StudioOptions.SectionName).Get<StudioOptions>()
            ?? new StudioOptions();
        var endpoint = StudioBinding.Resolve(options);
        var bind = new StudioBindInfo(endpoint.Address, endpoint.Port);
        var roots = ResolveRoots(options.Roots);
        var resolver = new RootedPathResolver(roots);
        var credentialPath = ResolveCredentialPath(options.CredentialPath, resolver.CanonicalRoots);
        var backtestOptions = BacktestRunOptions.Load(builder.Configuration);

        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(bind.Address, bind.Port));
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(bind);
        builder.Services.AddSingleton(roots);
        builder.Services.AddSingleton(resolver);
        if (options.RemoteAccessEnabled)
        {
            builder.Services.AddSingleton(new RemoteCredentialStore(credentialPath));
        }
        builder.Services.AddSingleton<ResultImporter>();
        builder.Services.AddSingleton<StudioChartReader>();
        builder.Services.AddBacktests();
        builder.Services.AddSingleton<OptimizerImporter>();
        builder.Services.AddEditorServices(
            new EditorWorkspaceOptions
            {
                RootPath = roots.StrategyWorkspace,
                MaxFiles = 200,
                MaxFileBytes = 1_048_576,
                MaxTotalBytes = 8_388_608
            },
            new CompileOptions
            {
                DotnetPath = string.IsNullOrWhiteSpace(options.Editor.DotnetPath)
                    ? "dotnet" : options.Editor.DotnetPath,
                BuildRoot = ResolveEditorBuildRoot(options.Editor.BuildRoot, roots),
                Configuration = ResolveEditorConfiguration(options.Editor.Configuration),
                Timeout = TimeSpan.FromSeconds(Math.Clamp(options.Editor.TimeoutSeconds, 1, 3600)),
                MaxCpuCount = Math.Clamp(options.Editor.MaxCpuCount, 1, 8),
                AssemblyReferences = ResolveLeanAssemblyReferences(roots.LeanCheckout, options.Editor.Configuration),
                RunAssemblyReferences = ResolveRunAssemblyReferences(roots.LeanCheckout, backtestOptions.LauncherAssembly)
            });
        builder.Services.AddSingleton<WorkspaceRunService>();

        var app = builder.Build();
        app.UseStudioSecurity();
        // Explicit routing keeps the raw-target guard and the gate ahead of endpoint selection.
        app.UseRouting();
        app.UseDefaultFiles();
        app.UseStaticFiles();
        // M3 PR4: the workspace page is the home page. The removed old pages answer with a
        // temporary redirect (legacy query strings are dropped); the kept pages, shared assets
        // and every API route stay exactly as they were. The old files are deleted, so the
        // default-files and static-file middleware never answer these paths first.
        foreach (var oldPath in new[]
                 {
                     "/", "/index.html", "/editor/", "/editor/index.html", "/backtest/", "/backtest/index.html"
                 })
        {
            app.MapGet(oldPath, () => Results.Redirect("/workspace/", permanent: false));
        }
        app.MapGet("/api/health", () => Results.Json(new { status = "ok" }));
        app.MapResultsEndpoints();
        app.MapHistoryEndpoints();
        app.MapBacktestsEndpoints().MapStrategiesEndpoints();
        app.MapWorkspaceRunsEndpoints();
        app.MapWorkspaceParametersEndpoints();
        app.MapWorkspaceSettingsEndpoints();
        app.MapWorkspaceStrategiesEndpoints();
        app.MapOptimizationsEndpoints();
        // Behind UseStudioSecurity: remote-mode login and CSRF apply to these too.
        app.MapEditorEndpoints();
        configure?.Invoke(app);
        return app;
    }

    private static string ResolveEditorConfiguration(string configured) => configured switch
    {
        "Debug" => "Debug",
        "Release" => "Release",
        _ => throw new InvalidOperationException("Editor build configuration must be Debug or Release.")
    };

    private static readonly (string Project, string Assembly)[] LeanReferences =
    {
        ("Algorithm.WLStyle", "QuantConnect.Algorithm.WLStyle.dll"),
        ("Algorithm.Framework", "QuantConnect.Algorithm.Framework.dll"),
        ("Algorithm", "QuantConnect.Algorithm.dll"),
        ("Common", "QuantConnect.Common.dll"),
        ("Indicators", "QuantConnect.Indicators.dll")
    };

    private static IReadOnlyList<string> ResolveLeanAssemblyReferences(string leanCheckout, string configuration) =>
        LeanReferences.Select(reference => Path.Combine(
            leanCheckout, reference.Project, "bin", configuration, reference.Assembly)).ToArray();

    /// <summary>
    /// A build meant for a run references the same assemblies beside the configured launcher, so it
    /// is compiled against the exact engine identities that will run it. Two further assemblies
    /// that sit beside the launcher and that catalog built-in sources require are referenced when
    /// present: Python.Runtime (QCAlgorithm.Log has a PyObject overload, so any strategy calling
    /// Log fails CS0012 without it — e.g. BollingerSqueezeWLStyle), QuantConnect.Configuration
    /// (WLParityDemo reads Config.Get) and NodaTime (the WLPhase4Transactions* algorithms bind
    /// market-hours APIs whose signatures expose DateTimeZone). Editor (diagnostics) compiles
    /// keep the per-project reference set, where these are not present.
    /// </summary>
    private static readonly string[] OptionalRunAssemblies =
        { "Python.Runtime.dll", "QuantConnect.Configuration.dll", "NodaTime.dll" };

    private static IReadOnlyList<string> ResolveRunAssemblyReferences(string leanCheckout, string launcherAssembly)
    {
        var directory = Path.GetDirectoryName(launcherAssembly) ?? string.Empty;
        var references = LeanReferences.Select(reference => Path.Combine(
            leanCheckout, directory, reference.Assembly)).ToList();
        foreach (var name in OptionalRunAssemblies)
        {
            var candidate = Path.Combine(leanCheckout, directory, name);
            if (File.Exists(candidate))
            {
                references.Add(candidate);
            }
        }
        return references;
    }

    private static void RejectAlternateBindSources(WebApplicationBuilder builder)
    {
        var kestrelEndpoints = builder.Configuration.GetSection("Kestrel:Endpoints");
        if (kestrelEndpoints.GetChildren().Any()
            || !string.IsNullOrWhiteSpace(kestrelEndpoints.Value))
        {
            throw new InvalidOperationException(
                "Studio does not allow Kestrel:Endpoints configuration; bind only through Studio options.");
        }

        if (!string.IsNullOrWhiteSpace(builder.Configuration["urls"]))
        {
            throw new InvalidOperationException(
                "Studio does not allow ASPNETCORE_URLS, --urls or urls configuration.");
        }
    }

    private static StudioRootPaths ResolveRoots(StudioRootOptions options)
    {
        foreach (var path in new[]
                 {
                     options.LeanCheckout, options.StrategyWorkspace, options.Data, options.Results
                 })
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path) || !Directory.Exists(path))
            {
                throw new InvalidOperationException("Every Studio root must be an existing absolute directory.");
            }
        }
        return new StudioRootPaths(
            Path.GetFullPath(options.LeanCheckout),
            Path.GetFullPath(options.StrategyWorkspace),
            Path.GetFullPath(options.Data),
            Path.GetFullPath(options.Results));
    }

    private static string ResolveEditorBuildRoot(string configured, StudioRootPaths roots)
    {
        string buildRoot;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (!Path.IsPathRooted(configured))
            {
                throw new InvalidOperationException("The editor build root must be an absolute directory.");
            }

            buildRoot = Path.GetFullPath(configured);
        }
        else
        {
            // Generated projects must never live inside the editable workspace: their
            // obj/ files would otherwise be picked up as user sources. Creation is
            // deferred to CompileService's descriptor-relative no-follow path handling.
            var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(roots.StrategyWorkspace));
            if (string.IsNullOrEmpty(parent))
            {
                throw new InvalidOperationException("The strategy workspace needs a parent for editor scratch.");
            }

            buildRoot = Path.Combine(parent, ".studio-editor-build");
        }

        buildRoot = Path.GetFullPath(buildRoot);
        if (roots.All.Any(root => IsWithinOrEqual(buildRoot, root)))
        {
            throw new InvalidOperationException("The editor build root must be outside all configured Studio roots.");
        }

        return buildRoot;
    }

    private static bool IsWithinOrEqual(string path, string root)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var relative = Path.GetRelativePath(fullRoot, Path.GetFullPath(path));
        if (relative == ".")
        {
            return true;
        }

        if (Path.IsPathRooted(relative))
        {
            return false;
        }

        var firstSegment = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
        return !string.Equals(firstSegment, "..", StringComparison.Ordinal);
    }

    private static string ResolveCredentialPath(string configured, IEnumerable<string> canonicalRoots)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (string.IsNullOrWhiteSpace(configHome))
            {
                configHome = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            }
            configured = Path.Combine(configHome, "wlstyle-studio", "credential");
        }

        // Inspect the configured components before canonicalization can replace a link with its target.
        var full = Path.GetFullPath(configured);
        RemoteCredentialStore.ValidateConfiguredPathLinks(full);
        var canonical = RootedPathResolver.Canonicalize(full);
        if (canonicalRoots.Any(root => canonical == root || IsUnder(root, canonical)))
        {
            throw new InvalidOperationException("The Studio credential must be outside all configured roots.");
        }
        return full;
    }

    private static bool IsUnder(string root, string path)
    {
        var prefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.Ordinal);
    }
}
