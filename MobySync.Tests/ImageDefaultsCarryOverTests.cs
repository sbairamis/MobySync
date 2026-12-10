using Docker.DotNet.Models;
using Microsoft.Extensions.Logging.Abstractions;
using MobySync.Helpers;

namespace MobySync.Tests;

/// <summary>
/// A container's inspected config is its old image's defaults merged with what the user set. Copying all of it onto
/// the new image pins the old image's entrypoint, env and healthcheck, which breaks images that change them between
/// versions.
/// </summary>
[Collection("SequentialEnvTests")]
public class ImageDefaultsCarryOverTests
{
    private const string OldImageId = "sha256:app-old";

    private static readonly DockerOCIImageConfig OldImage = new()
    {
        Entrypoint = ["dotnet", "MobySync.dll"],
        Cmd = ["serve"],
        WorkingDir = "/app",
        User = "app",
        StopSignal = "SIGINT",
        Env = ["PATH=/usr/local/bin:/usr/bin", "DOTNET_VERSION=10.0.0", "ASPNETCORE_HTTP_PORTS=8080"],
        Labels = new Dictionary<string, string> { ["org.opencontainers.image.version"] = "2.0.0" },
        Healthcheck = new HealthcheckConfig
        {
            Test = ["CMD", "wget", "--spider", "http://127.0.0.1:5080/health"],
            Interval = TimeSpan.FromSeconds(30),
            Timeout = TimeSpan.FromSeconds(10),
            Retries = 3
        }
    };

    private static SimulatedContainer ContainerOnOldImage() => new()
    {
        Id = "app-id",
        Name = "app",
        Image = "ghcr.io/example/app:latest",
        ImageId = OldImageId,
        Running = true,
        Entrypoint = OldImage.Entrypoint,
        Cmd = OldImage.Cmd,
        WorkingDir = OldImage.WorkingDir,
        User = OldImage.User,
        StopSignal = OldImage.StopSignal,
        Healthcheck = OldImage.Healthcheck,
        Env = [..OldImage.Env!, "API_KEY=secret", "TZ=Europe/Athens"],
        Labels = new Dictionary<string, string>(OldImage.Labels!) { ["com.docker.compose.project"] = "stack" }
    };

    private static async Task<CreateContainerParameters> UpdateAndCaptureCreate(SimulatedDockerState state)
    {
        state.ImageDigests[OldImageId] = ["ghcr.io/example/app@sha256:old"];
        // Containers left with part of a healthcheck report healthy once started
        state.OnInspectContainer = c => { if (c.Healthcheck is not null && c.Id != "app-id") c.HealthStatus = "healthy"; };

        var registry = new FakeRegistryHelper(new Dictionary<string, string?> { ["ghcr.io/example/app:latest"] = "sha256:new" });
        var helper = new DockerHelper(
            NullLogger<DockerHelper>.Instance, new FakeCredentialsHelper(), registry, state.CreateClient(),
            stabilityWindow: TimeSpan.FromMilliseconds(5), selfHostname: "not-a-container-id",
            healthCheckTimeout: TimeSpan.FromSeconds(2), pollInterval: TimeSpan.FromMilliseconds(2));

        string?[] keys = ["EXCLUDED_CONTAINERS", "IMAGE_TAG_OVERRIDES", "PRUNE_IMAGES"];
        var saved = keys.Select(Environment.GetEnvironmentVariable).ToArray();
        try
        {
            foreach (var key in keys) Environment.SetEnvironmentVariable(key!, null);
            var summary = await helper.CheckForImageUpdates();
            Assert.Equal("app", Assert.Single(summary.Successes).ContainerName);
        }
        finally
        {
            for (var i = 0; i < keys.Length; i++) Environment.SetEnvironmentVariable(keys[i]!, saved[i]);
        }

        return Assert.Single(state.CreatedContainers, p => p.Name == "app");
    }

    [Fact]
    public async Task Update_LeavesOldImageDefaultsOutSoTheNewImageDefaultsApply()
    {
        var state = new SimulatedDockerState();
        state.Containers["app-id"] = ContainerOnOldImage();
        state.ImageConfigs[OldImageId] = OldImage;

        var created = await UpdateAndCaptureCreate(state);

        Assert.Empty(created.Entrypoint ?? []);
        Assert.Empty(created.Cmd ?? []);
        Assert.True(string.IsNullOrEmpty(created.WorkingDir));
        Assert.True(string.IsNullOrEmpty(created.User));
        Assert.True(string.IsNullOrEmpty(created.StopSignal));
        Assert.Null(created.Healthcheck);
        Assert.Equal(["API_KEY=secret", "TZ=Europe/Athens"], created.Env);
        Assert.Equal(new Dictionary<string, string> { ["com.docker.compose.project"] = "stack" }, created.Labels);
        Assert.Equal("ghcr.io/example/app:latest", created.Image);
    }

    [Fact]
    public async Task Update_KeepsEverythingTheUserSetThemselves()
    {
        var container = ContainerOnOldImage();
        container.Entrypoint = ["/custom-entrypoint.sh"];
        container.Cmd = OldImage.Cmd;              // kept: with a custom entrypoint Docker would not fill CMD back in
        container.WorkingDir = "/data";
        container.Env = ["PATH=/usr/local/bin:/usr/bin", "DOTNET_VERSION=9.0.0", "API_KEY=secret"];
        container.Healthcheck = new HealthcheckConfig
        {
            Test = OldImage.Healthcheck!.Test,      // from the image: dropped so the new image's test applies
            Interval = TimeSpan.FromSeconds(5),     // user override: kept
            Timeout = OldImage.Healthcheck.Timeout,
            Retries = 10
        };

        var state = new SimulatedDockerState();
        state.Containers["app-id"] = container;
        state.ImageConfigs[OldImageId] = OldImage;

        var created = await UpdateAndCaptureCreate(state);

        Assert.Equal(["/custom-entrypoint.sh"], created.Entrypoint);
        Assert.Equal(["serve"], created.Cmd);
        Assert.Equal("/data", created.WorkingDir);
        Assert.Equal(["DOTNET_VERSION=9.0.0", "API_KEY=secret"], created.Env);
        Assert.NotNull(created.Healthcheck);
        Assert.Empty(created.Healthcheck.Test ?? []);
        Assert.Equal(TimeSpan.FromSeconds(5), created.Healthcheck.Interval);
        Assert.Null(created.Healthcheck.Timeout);
        Assert.Equal(10, created.Healthcheck.Retries);
    }

    [Fact]
    public async Task Update_WhenTheOldImageConfigIsUnavailable_CopiesTheContainerConfigAsBefore()
    {
        var state = new SimulatedDockerState();
        state.Containers["app-id"] = ContainerOnOldImage();

        var created = await UpdateAndCaptureCreate(state);

        Assert.Equal(["dotnet", "MobySync.dll"], created.Entrypoint);
        Assert.Equal("/app", created.WorkingDir);
        Assert.Contains("DOTNET_VERSION=10.0.0", created.Env ?? []);
        Assert.NotNull(created.Healthcheck);
    }
}
