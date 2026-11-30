using QuantConnect.WLStyle.Studio.Api;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.ResultImport;
using QuantConnect.WLStyle.Studio.OptimizerImport;
using QuantConnect.WLStyle.Studio.Security;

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
        builder.Services.AddSingleton<OptimizerImporter>();

        var app = builder.Build();
        app.UseStudioSecurity();
        // Explicit routing keeps the raw-target guard and the gate ahead of endpoint selection.
        app.UseRouting();
        app.UseDefaultFiles();
        app.UseStaticFiles();
        app.MapGet("/api/health", () => Results.Json(new { status = "ok" }));
        app.MapResultsEndpoints();
        app.MapOptimizationsEndpoints();
        configure?.Invoke(app);
        return app;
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
