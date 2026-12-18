using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace WLStyle.Studio.Editor;

public static class EditorServiceCollectionExtensions
{
    /// <summary>Register the editor workspace and the bounded compile service.</summary>
    public static IServiceCollection AddEditorServices(
        this IServiceCollection services,
        EditorWorkspaceOptions workspaceOptions,
        CompileOptions compileOptions)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(workspaceOptions);
        ArgumentNullException.ThrowIfNull(compileOptions);

        services.AddSingleton(workspaceOptions);
        services.AddSingleton(compileOptions);
        services.AddSingleton<StrategyWorkspace>(provider =>
        {
            if (!OperatingSystem.IsLinux())
            {
                provider.GetService<ILogger<StrategyWorkspace>>()?.LogWarning(
                    "Editor workspace filesystem fallback is best effort; race protection is Linux only.");
            }

            return new StrategyWorkspace(workspaceOptions);
        });
        services.AddSingleton<CompileService>();
        services.AddSingleton<StudioSettingsStore>();
        services.AddSingleton<WorkspaceStrategyFiles>();
        return services;
    }
}
