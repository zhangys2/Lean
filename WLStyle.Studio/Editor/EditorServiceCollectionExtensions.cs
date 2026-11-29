using Microsoft.Extensions.DependencyInjection;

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
        services.AddSingleton<StrategyWorkspace>();
        services.AddSingleton<CompileService>();
        return services;
    }
}
