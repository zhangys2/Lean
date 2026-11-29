using QuantConnect.WLStyle.Studio.Api;
using QuantConnect.WLStyle.Studio.Backtests;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.ResultImport;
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

    public static WebApplication Build(WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = builder.Configuration.GetSection(StudioOptions.SectionName).Get<StudioOptions>()
            ?? new StudioOptions();
        var bind = StudioBinding.Resolve(options);
        var roots = ResolveRoots(options.Roots);
        var credentialPath = Path.Combine(roots.Results, ".studio", "credential");

        builder.WebHost.UseUrls($"http://{bind}:{options.Port}");
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(roots);
        builder.Services.AddSingleton(new RootedPathResolver(roots));
        builder.Services.AddSingleton(new RemoteCredentialStore(credentialPath));
        builder.Services.AddSingleton<ResultImporter>();
        builder.Services.AddBacktests();

        var app = builder.Build();
        app.UseStudioSecurity();
        app.UseDefaultFiles();
        app.UseStaticFiles();
        app.MapGet("/api/health", () => Results.Json(new
        {
            status = "ok",
            remote = options.RemoteAccessEnabled,
            bind
        }));
        app.MapResultsEndpoints();
        app.MapBacktestsEndpoints().MapStrategiesEndpoints();
        return app;
    }

    private static StudioRootPaths ResolveRoots(StudioRootOptions options)
    {
        var paths = new[]
        {
            options.LeanCheckout, options.StrategyWorkspace, options.Data, options.Results
        };
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path) || !Directory.Exists(path))
            {
                throw new InvalidOperationException(
                    "Every Studio root must be an existing absolute directory.");
            }
        }

        return new StudioRootPaths(
            Path.GetFullPath(options.LeanCheckout),
            Path.GetFullPath(options.StrategyWorkspace),
            Path.GetFullPath(options.Data),
            Path.GetFullPath(options.Results));
    }
}
