using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Backtests;

/// <summary>Exclusive lease on one results root. A second host on the same root fails at startup.</summary>
public sealed class ResultsRootLease : IDisposable
{
    private readonly FileStream _stream;

    public ResultsRootLease(RootedPathResolver resolver)
    {
        var path = resolver.Resolve(StudioRootPaths.NameOfResults, ".studio-runner.lock");
        _stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public void Dispose() => _stream.Dispose();
}

public sealed class RunCoordinatorHostedService : IHostedService
{
    private readonly RunCoordinator _coordinator;
    private readonly ResultsRootLease _lease;

    public RunCoordinatorHostedService(RunCoordinator coordinator, ResultsRootLease lease)
    {
        _coordinator = coordinator;
        _lease = lease;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken) => await _coordinator.ShutdownAsync();
}

public static class RunHostingExtensions
{
    /// <summary>Host-owned coordinator, startup reconciliation, shutdown teardown and root lease.</summary>
    public static IServiceCollection AddBacktests(this IServiceCollection services)
    {
        services.AddSingleton(serviceProvider => BacktestRunOptions.Load(
            serviceProvider.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()));
        services.AddSingleton<ResultsRootLease>();
        services.AddSingleton<RunCoordinator>();
        services.AddSingleton<IHostedService, RunCoordinatorHostedService>();
        return services;
    }
}
