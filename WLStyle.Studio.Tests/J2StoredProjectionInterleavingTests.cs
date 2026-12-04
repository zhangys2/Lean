using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;

namespace QuantConnect.WLStyle.Studio.Tests.Optimizations;

[TestFixture, NonParallelizable]
public sealed class J2StoredProjectionInterleavingTests
{
    [Test]
    public async Task AdmissionAfterActiveSnapshotKeepsStoredProjectionFallbackNonTerminal()
    {
        var roots = BacktestTestSupport.NewScratch("j2-admission-projection-fallback");
        await using var host = await BacktestHostFixture.StartAsync(roots);
        var coordinator = host.Services.GetRequiredService<RunCoordinator>();
        var projectionProbe = typeof(RunView).GetProperty("ProjectionProbe",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Public);
        Assert.That(projectionProbe, Is.Not.Null, "ProjectionProbe seam missing on this build");

        var launchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLaunch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.Gate = name =>
        {
            if (name == "launch")
            {
                launchEntered.TrySetResult();
                return releaseLaunch.Task;
            }
            return Task.CompletedTask;
        };

        string id = null;
        coordinator.LockedGate = name =>
        {
            if (name != "views-snapshot") return;
            id = coordinator.StartAsync(BacktestTestSupport.Settings()).GetAwaiter().GetResult().Id;
            if (!launchEntered.Task.Wait(TimeSpan.FromSeconds(20)))
                throw new TimeoutException("Run did not reach the launch seam.");
        };
        projectionProbe.SetValue(null, new Action<RunManifest>(manifest =>
        {
            if (manifest.Id == id) throw new InvalidOperationException("forced admission projection failure");
        }));

        try
        {
            using var response = await host.Client.GetAsync("/api/runs");
            var text = await response.Content.ReadAsStringAsync();
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), text);
            using var document = JsonDocument.Parse(text);
            var row = document.RootElement.EnumerateArray()
                .Single(entry => entry.GetProperty("id").GetString() == id);
            var status = row.GetProperty("status").GetString();
            Assert.That(RunStatus.IsTerminal(status), Is.False,
                "a run admitted after the active snapshot must keep its projection fallback non-terminal");
            Assert.That(row.GetProperty("failureCode").GetString(), Is.EqualTo("projection-failed"));
        }
        finally
        {
            coordinator.LockedGate = null;
            projectionProbe.SetValue(null, null);
            var stopping = coordinator.ShutdownAsync();
            releaseLaunch.TrySetResult();
            await stopping;
        }
    }
}
