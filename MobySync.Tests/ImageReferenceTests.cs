using Docker.DotNet.Models;
using Microsoft.Extensions.Logging.Abstractions;
using MobySync.Helpers;

namespace MobySync.Tests;

/// <summary>
/// Once a container's tag points to a different image (after a rollback onto the previous version, or a pull outside
/// MobySync), Docker lists the container's image as its image ID. Updates must still follow the tag it was created from.
/// </summary>
[Collection("SequentialEnvTests")]
public class ImageReferenceTests
{
    private const string SelfId = "a1b2c3d4e5f6111122223333";
    private const string SelfHostname = "a1b2c3d4e5f6";

    private static DockerHelper CreateHelper(SimulatedDockerState state, FakeRegistryHelper registry) =>
        new(NullLogger<DockerHelper>.Instance, new FakeCredentialsHelper(), registry, state.CreateClient(),
            stabilityWindow: TimeSpan.FromMilliseconds(5), selfHostname: SelfHostname,
            healthCheckTimeout: TimeSpan.FromSeconds(1), pollInterval: TimeSpan.FromMilliseconds(2));

    /// <summary>
    /// "web" was rolled back: it runs the old image while nginx:latest already points to the pulled newer one.
    /// </summary>
    private static SimulatedDockerState RolledBackWeb()
    {
        var state = new SimulatedDockerState();
        state.Containers["web-id"] = new SimulatedContainer
        {
            Id = "web-id",
            Name = "web",
            Image = "nginx:latest",
            ImageId = "sha256:nginx-old",
            Running = true,
            Hostname = "web-id"
        };
        state.ImageDigests["sha256:nginx-old"] = ["nginx@sha256:old"];
        state.LocalTags["nginx:latest"] = "sha256:nginx-pulled";
        return state;
    }

    [Fact]
    public async Task UpdateCycle_ContainerListedByImageId_FollowsTheTagItWasCreatedFrom()
    {
        Environment.SetEnvironmentVariable("EXCLUDED_CONTAINERS", "");
        Environment.SetEnvironmentVariable("IMAGE_TAG_OVERRIDES", "");

        var state = RolledBackWeb();
        var registry = new FakeRegistryHelper(new Dictionary<string, string?> { ["nginx:latest"] = "sha256:newest" });

        var summary = await CreateHelper(state, registry).CheckForImageUpdates();

        Assert.Empty(summary.FailedPulls);
        Assert.Equal("web", Assert.Single(summary.Successes).ContainerName);
        Assert.Equal(("nginx", "latest"), Assert.Single(state.PulledImages));
        Assert.Equal("nginx:latest", Assert.Single(state.Containers.Values).Image);
    }

    [Fact]
    public async Task DryRunCheck_ContainerListedByImageId_ReportsTheUpdateForItsTag()
    {
        Environment.SetEnvironmentVariable("EXCLUDED_CONTAINERS", "");
        Environment.SetEnvironmentVariable("IMAGE_TAG_OVERRIDES", "");

        var registry = new FakeRegistryHelper(new Dictionary<string, string?> { ["nginx:latest"] = "sha256:newest" });

        var check = await CreateHelper(RolledBackWeb(), registry).CheckForAvailableUpdates();

        Assert.Empty(check.Errors);
        var available = Assert.Single(check.UpdatesAvailable);
        Assert.Equal("nginx", available.ImageName);
        Assert.Equal("latest", available.TargetTag);
    }

    [Fact]
    public async Task UpdateCycle_ContainerCreatedFromAnImageId_IsSkippedWithoutFailingItsGroup()
    {
        Environment.SetEnvironmentVariable("EXCLUDED_CONTAINERS", "");
        Environment.SetEnvironmentVariable("IMAGE_TAG_OVERRIDES", "");

        var state = new SimulatedDockerState();
        state.Containers["db-id"] = new SimulatedContainer
        {
            Id = "db-id", Name = "db", Image = "postgres:latest", ImageId = "sha256:pg-old", Running = true, Hostname = "db-id"
        };
        state.Containers["job-id"] = new SimulatedContainer
        {
            Id = "job-id", Name = "job", Image = "sha256:handmade", ImageId = "sha256:handmade", Running = true, Hostname = "job-id",
            Labels = new Dictionary<string, string> { ["com.mobysync.depends-on"] = "db" }
        };
        state.ImageDigests["sha256:pg-old"] = ["postgres@sha256:old"];
        state.ImageDigests["sha256:handmade"] = ["myorg/job@sha256:handmade"];

        var registry = new FakeRegistryHelper(new Dictionary<string, string?> { ["postgres:latest"] = "sha256:newest" });

        var summary = await CreateHelper(state, registry).CheckForImageUpdates();

        Assert.Empty(summary.FailedPulls);
        Assert.Equal("db", Assert.Single(summary.Successes).ContainerName);
        var skipped = Assert.Single(summary.Skipped);
        Assert.Equal("job", skipped.ContainerName);
        Assert.Contains("image ID", skipped.ErrorMessage);
    }

    [Fact]
    public async Task SelfUpdate_SelfListedByImageId_FollowsItsTag()
    {
        Environment.SetEnvironmentVariable("SELF_UPDATE", "true");
        Environment.SetEnvironmentVariable("EXCLUDED_CONTAINERS", "");

        try
        {
            var state = new SimulatedDockerState();
            state.Containers[SelfId] = new SimulatedContainer
            {
                Id = SelfId,
                Name = "mobysync",
                Image = "ghcr.io/sbairamis/mobysync:latest",
                ImageId = "sha256:self-old",
                Running = true,
                Hostname = SelfHostname,
                HostConfig = new HostConfig { Binds = ["/var/run/docker.sock:/var/run/docker.sock"] }
            };
            state.ImageDigests["sha256:self-old"] = ["ghcr.io/sbairamis/mobysync@sha256:old"];
            state.LocalTags["ghcr.io/sbairamis/mobysync:latest"] = "sha256:self-pulled";

            var registry = new FakeRegistryHelper(new Dictionary<string, string?>
            {
                ["ghcr.io/sbairamis/mobysync:latest"] = "sha256:newest"
            });

            var failure = await CreateHelper(state, registry).CheckAndTriggerSelfUpdate();

            Assert.Null(failure);
            var updater = Assert.Single(state.Containers.Values, c => c.Name == DockerHelper.SelfUpdaterContainerName);
            Assert.Equal("ghcr.io/sbairamis/mobysync:latest", updater.Image);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SELF_UPDATE", null);
        }
    }
}
