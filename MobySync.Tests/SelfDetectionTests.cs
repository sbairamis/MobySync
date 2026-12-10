using Docker.DotNet.Models;
using Microsoft.Extensions.Logging.Abstractions;
using MobySync.Helpers;

namespace MobySync.Tests;

/// <summary>
/// MobySync must recognize its own container whatever its hostname is ("hostname:" or "network_mode: host"); otherwise
/// it updates itself as an ordinary container and stops itself in the middle of the swap.
/// </summary>
[Collection("SequentialEnvTests")]
public class SelfDetectionTests
{
    private const string SelfId = "66697f69c573a3203e17b24b4a969b8652cfab800626ce2e12f0da706858f706";

    [Fact]
    public void ParseContainerId_DockerMounts_ReturnsTheId()
    {
        string[] mountInfo =
        [
            "1065 980 0:52 / / rw,relatime master:520 - overlay overlay rw,lowerdir=/var/lib/docker/overlay2/l/ABC",
            $"1074 1065 259:2 /var/lib/docker/containers/{SelfId}/hostname /etc/hostname rw,relatime - ext4 /dev/nvme0n1p2 rw",
            $"1075 1065 259:2 /var/lib/docker/containers/{SelfId}/hosts /etc/hosts rw,relatime - ext4 /dev/nvme0n1p2 rw"
        ];

        Assert.Equal(SelfId, SelfContainer.ParseContainerId(mountInfo));
    }

    [Fact]
    public void ParseContainerId_DockerDataOnItsOwnFilesystem_ReturnsTheId()
    {
        string[] mountInfo = [$"712 700 8:17 /containers/{SelfId}/resolv.conf /etc/resolv.conf rw,relatime - ext4 /dev/sdb1 rw"];

        Assert.Equal(SelfId, SelfContainer.ParseContainerId(mountInfo));
    }

    [Fact]
    public void ParseContainerId_Podman_ReturnsTheId()
    {
        string[] mountInfo =
        [
            $"812 800 0:40 /containers/storage/overlay-containers/{SelfId}/userdata/hostname /etc/hostname rw - tmpfs tmpfs rw"
        ];

        Assert.Equal(SelfId, SelfContainer.ParseContainerId(mountInfo));
    }

    [Fact]
    public void ParseContainerId_NotInAContainerOrHostFilesBindMounted_ReturnsNull()
    {
        string[] mountInfo =
        [
            "25 1 259:2 / / rw,relatime shared:1 - ext4 /dev/nvme0n1p2 rw",
            "1074 1065 259:2 /etc/hosts /etc/hosts ro,relatime - ext4 /dev/nvme0n1p2 rw"
        ];

        Assert.Null(SelfContainer.ParseContainerId(mountInfo));
    }

    private static SimulatedDockerState StateWithSelfAndWeb()
    {
        var state = new SimulatedDockerState();
        state.Containers[SelfId] = new SimulatedContainer
        {
            Id = SelfId,
            Name = "mobysync",
            Image = "ghcr.io/sbairamis/mobysync:latest",
            ImageId = "sha256:self-old",
            Running = true,
            Hostname = "mobysync-host",
            HostConfig = new HostConfig { Binds = ["/var/run/docker.sock:/var/run/docker.sock"] }
        };
        state.Containers["web-id"] = new SimulatedContainer
        {
            Id = "web-id", Name = "web", Image = "nginx:latest", ImageId = "sha256:nginx-old", Running = true, Hostname = "web-id"
        };
        state.ImageDigests["sha256:self-old"] = ["ghcr.io/sbairamis/mobysync@sha256:old"];
        state.ImageDigests["sha256:nginx-old"] = ["nginx@sha256:old"];
        return state;
    }

    private static FakeRegistryHelper RegistryWithUpdates() => new(new Dictionary<string, string?>
    {
        ["ghcr.io/sbairamis/mobysync:latest"] = "sha256:self-new",
        ["nginx:latest"] = "sha256:nginx-new"
    });

    private static DockerHelper CreateHelper(SimulatedDockerState state, FakeRegistryHelper registry) =>
        new(NullLogger<DockerHelper>.Instance, new FakeCredentialsHelper(), registry, state.CreateClient(),
            stabilityWindow: TimeSpan.FromMilliseconds(5),
            selfHostname: "mobysync-host",
            healthCheckTimeout: TimeSpan.FromSeconds(1),
            pollInterval: TimeSpan.FromMilliseconds(2),
            selfContainerId: SelfId);

    [Fact]
    public async Task UpdateCycle_WithCustomHostname_LeavesMobySyncOutOfTheRegularBatch()
    {
        Environment.SetEnvironmentVariable("EXCLUDED_CONTAINERS", "");
        Environment.SetEnvironmentVariable("IMAGE_TAG_OVERRIDES", "");

        var state = StateWithSelfAndWeb();

        var summary = await CreateHelper(state, RegistryWithUpdates()).CheckForImageUpdates();

        Assert.Equal("web", Assert.Single(summary.Successes).ContainerName);
        Assert.True(state.Containers[SelfId].Running);
        Assert.Equal("mobysync", state.Containers[SelfId].Name);
        // Nothing touched MobySync's container or image ("web-mobysync-backup" is web's own backup)
        Assert.DoesNotContain(state.OperationLog, op =>
            op.Replace(ContainerSwapper.BackupSuffix, "", StringComparison.Ordinal).Contains("mobysync", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SelfUpdate_WithCustomHostname_SpawnsTheUpdater()
    {
        Environment.SetEnvironmentVariable("SELF_UPDATE", "true");
        Environment.SetEnvironmentVariable("EXCLUDED_CONTAINERS", "");

        try
        {
            var state = StateWithSelfAndWeb();

            var failure = await CreateHelper(state, RegistryWithUpdates()).CheckAndTriggerSelfUpdate();

            Assert.Null(failure);
            var updater = Assert.Single(state.Containers.Values, c => c.Name == DockerHelper.SelfUpdaterContainerName);
            Assert.Contains($"MOBYSYNC_SELF_UPDATE_TARGET={SelfId}", updater.Env);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SELF_UPDATE", null);
        }
    }
}
