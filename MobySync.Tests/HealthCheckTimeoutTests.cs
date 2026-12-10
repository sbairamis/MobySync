using System.Diagnostics;
using Docker.DotNet.Models;
using Microsoft.Extensions.Logging.Abstractions;
using MobySync.Helpers;

namespace MobySync.Tests;

/// <summary>
/// Containers with a slow HEALTHCHECK (long interval or start period) must get the time Docker needs to reach a
/// verdict, instead of a fixed global timeout that rolls them back every night.
/// </summary>
[Collection("SequentialEnvTests")]
public class HealthCheckTimeoutTests
{
    private static HealthcheckConfig Healthcheck(TimeSpan interval, TimeSpan timeout, long retries, TimeSpan? startPeriod = null) => new()
    {
        Test = ["CMD", "true"],
        Interval = interval,
        Timeout = timeout,
        Retries = retries,
        StartPeriod = startPeriod
    };

    [Theory]
    [InlineData(0, 0, 0, 0, 240)]     // Docker defaults: interval 30s, timeout 30s, retries 3
    [InlineData(30, 10, 30, 3, 190)]  // MobySync's own HEALTHCHECK
    [InlineData(60, 30, 0, 5, 540)]   // slow interval, more retries
    [InlineData(30, 10, 600, 3, 760)] // long start period
    [InlineData(2, 1, 0, 2, 60)]      // fast check: never below the 60s minimum
    public void CalculateHealthCheckTimeout_CoversDockersWorstCaseVerdictTime(
        int intervalSeconds, int timeoutSeconds, int startPeriodSeconds, long retries, int expectedSeconds)
    {
        var healthcheck = new HealthcheckConfig
        {
            Test = ["CMD", "true"],
            Interval = intervalSeconds > 0 ? TimeSpan.FromSeconds(intervalSeconds) : null,
            Timeout = timeoutSeconds > 0 ? TimeSpan.FromSeconds(timeoutSeconds) : null,
            StartPeriod = startPeriodSeconds > 0 ? TimeSpan.FromSeconds(startPeriodSeconds) : null,
            Retries = retries > 0 ? retries : null
        };

        var timeout = ContainerHealthVerifier.CalculateHealthCheckTimeout(
            healthcheck, ContainerHealthVerifier.DefaultMinimumHealthCheckTimeout);

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), timeout);
    }

    [Fact]
    public void CalculateHealthCheckTimeout_WithoutHealthcheckConfig_UsesDockerDefaults() =>
        Assert.Equal(TimeSpan.FromSeconds(240),
            ContainerHealthVerifier.CalculateHealthCheckTimeout(null, ContainerHealthVerifier.DefaultMinimumHealthCheckTimeout));

    [Fact]
    public async Task VerifyContainerStartupAsync_WithoutOverride_WaitsForSlowHealthcheckWithinItsDerivedWindow()
    {
        var state = new SimulatedDockerState();
        var clock = Stopwatch.StartNew();

        // Derived window: (200ms + 100ms) x (2 + 1) = 900ms; the container turns healthy after ~150ms
        state.Containers["slow-id"] = new SimulatedContainer
        {
            Id = "slow-id",
            Name = "slow-app",
            HealthStatus = "starting",
            Healthcheck = Healthcheck(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(100), retries: 2)
        };
        state.OnInspectContainer = c =>
        {
            if (clock.ElapsedMilliseconds > 150)
                c.HealthStatus = "healthy";
        };

        var verifier = new ContainerHealthVerifier(
            state.CreateClient(),
            NullLogger.Instance,
            stabilityWindow: TimeSpan.FromMilliseconds(5),
            healthCheckTimeoutOverride: null,
            pollInterval: TimeSpan.FromMilliseconds(5),
            minimumHealthCheckTimeout: TimeSpan.FromMilliseconds(1));

        await verifier.VerifyContainerStartupAsync("slow-id", "slow-app");

        Assert.Equal("healthy", state.Containers["slow-id"].HealthStatus);
    }

    [Fact]
    public async Task VerifyContainerStartupAsync_WithoutOverride_StillTimesOutWhenHealthcheckNeverReachesVerdict()
    {
        var state = new SimulatedDockerState();
        state.Containers["stuck-id"] = new SimulatedContainer
        {
            Id = "stuck-id",
            Name = "stuck-app",
            HealthStatus = "starting",
            Healthcheck = Healthcheck(TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(10), retries: 1)
        };

        var verifier = new ContainerHealthVerifier(
            state.CreateClient(),
            NullLogger.Instance,
            stabilityWindow: TimeSpan.FromMilliseconds(5),
            healthCheckTimeoutOverride: null,
            pollInterval: TimeSpan.FromMilliseconds(5),
            minimumHealthCheckTimeout: TimeSpan.FromMilliseconds(1));

        var clock = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            verifier.VerifyContainerStartupAsync("stuck-id", "stuck-app"));

        Assert.Contains("healthcheck timed out", ex.Message);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"Expected the derived ~60ms window, took {clock.Elapsed}");
    }

    [Fact]
    public async Task VerifyContainerStartupAsync_WithOverride_UsesItExactlyEvenWhenHealthcheckIsSlower()
    {
        var state = new SimulatedDockerState();
        state.Containers["slow-id"] = new SimulatedContainer
        {
            Id = "slow-id",
            Name = "slow-app",
            HealthStatus = "starting",
            Healthcheck = Healthcheck(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(1), retries: 3)
        };

        var verifier = new ContainerHealthVerifier(
            state.CreateClient(),
            NullLogger.Instance,
            stabilityWindow: TimeSpan.FromMilliseconds(5),
            healthCheckTimeoutOverride: TimeSpan.FromMilliseconds(30),
            pollInterval: TimeSpan.FromMilliseconds(5));

        var clock = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            verifier.VerifyContainerStartupAsync("slow-id", "slow-app"));

        Assert.Contains("healthcheck timed out", ex.Message);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"Expected the 30ms override, took {clock.Elapsed}");
    }

    [Fact]
    public async Task CheckForImageUpdates_WhenHealthcheckTimeoutEnvIsSet_AppliesItToContainersWithHealthchecks()
    {
        const string originalId = "app-orig-000011112222";
        var previous = Environment.GetEnvironmentVariable("HEALTHCHECK_TIMEOUT_SECONDS");
        Environment.SetEnvironmentVariable("HEALTHCHECK_TIMEOUT_SECONDS", "1");

        try
        {
            var state = new SimulatedDockerState();
            state.Containers[originalId] = new SimulatedContainer
            {
                Id = originalId,
                Name = "app",
                Image = "myorg/app:latest",
                ImageId = "sha256:app-old",
                Healthcheck = Healthcheck(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(30), retries: 3)
            };
            state.ImageDigests["sha256:app-old"] = ["myorg/app@sha256:old"];

            // The replacement never leaves "starting"
            state.OnInspectContainer = c =>
            {
                if (c.Id != originalId)
                    c.HealthStatus = "starting";
            };

            var helper = new DockerHelper(
                NullLogger<DockerHelper>.Instance,
                new FakeCredentialsHelper(),
                new FakeRegistryHelper(new Dictionary<string, string?> { ["myorg/app:latest"] = "sha256:new" }),
                state.CreateClient(),
                stabilityWindow: TimeSpan.FromMilliseconds(5),
                selfHostname: "not-a-container-id",
                pollInterval: TimeSpan.FromMilliseconds(20));

            var summary = await TestEnv.WithCleanUpdateEnv(() => helper.CheckForImageUpdates());

            var rollback = Assert.Single(summary.Rollbacks);
            Assert.Contains("timed out after 1s", rollback.ErrorMessage);
            Assert.Equal("app", state.Containers[originalId].Name);
            Assert.True(state.Containers[originalId].Running);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HEALTHCHECK_TIMEOUT_SECONDS", previous);
        }
    }
}
