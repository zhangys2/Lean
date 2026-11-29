using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Backtests;

/// <summary>
/// Exclusive lease on one results root (an flock-backed <see cref="FileShare.None"/> handle).
/// Acquiring it opens an existing lock file without modifying it; a second holder fails.
/// </summary>
public sealed class ResultsRootLease : IDisposable
{
    public const string LockFileName = ".studio-runner.lock";

    private readonly FileStream _stream;

    private ResultsRootLease(FileStream stream) => _stream = stream;

    /// <exception cref="IOException">Another host already holds this results root.</exception>
    public static ResultsRootLease Acquire(RootedPathResolver resolver)
    {
        var path = resolver.Resolve(StudioRootPaths.NameOfResults, LockFileName);
        return new ResultsRootLease(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
    }

    public void Dispose() => _stream.Dispose();
}

/// <summary>
/// Owns the runner's lifetime. The lease is acquired before the coordinator touches any manifest,
/// and it is released only after every worker has reaped its tree and written its terminal state.
/// </summary>
public sealed class RunCoordinatorHostedService : IHostedService, IDisposable
{
    private readonly RunCoordinator _coordinator;
    private readonly RootedPathResolver _resolver;
    private ResultsRootLease _lease;

    public RunCoordinatorHostedService(RunCoordinator coordinator, RootedPathResolver resolver)
    {
        _coordinator = coordinator;
        _resolver = resolver;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _lease = ResultsRootLease.Acquire(_resolver);
        _coordinator.Open();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // Cleanup is bounded by the reap hard cap, so the join is not abandoned on the host token.
        await _coordinator.ShutdownAsync().ConfigureAwait(false);
        Dispose();
    }

    public void Dispose()
    {
        _lease?.Dispose();
        _lease = null;
    }
}

public static class RunHostingExtensions
{
    /// <summary>Host-owned coordinator, lease-gated startup reconciliation and joined shutdown.</summary>
    public static IServiceCollection AddBacktests(this IServiceCollection services)
    {
        services.AddSingleton(serviceProvider => BacktestRunOptions.Load(
            serviceProvider.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()));
        services.AddSingleton<RunCoordinator>();
        services.AddSingleton<IHostedService, RunCoordinatorHostedService>();
        return services;
    }
}
