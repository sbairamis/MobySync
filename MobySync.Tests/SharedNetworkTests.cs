using Docker.DotNet.Models;
using Microsoft.Extensions.Logging.Abstractions;
using MobySync.Helpers;

namespace MobySync.Tests;

/// <summary>
/// Containers that use another container's network stack ("network_mode: service:vpn") are bound to that container's
/// ID. Replacing the owner must bring them along, and updating them must not trip over the settings Docker fills in.
/// </summary>
[Collection("SequentialEnvTests")]
public class SharedNetworkTests
{
    private const string VpnId = "a0a1a2a3a4a5000011112222";
    private const string AppId = "b0b1b2b3b4b5000011112222";

    private static SimulatedDockerState VpnWithApp()
    {
        var state = new SimulatedDockerState();
        state.Containers[VpnId] = new SimulatedContainer
        {
            Id = VpnId, Name = "vpn", Image = "qmcgaw/gluetun:latest", ImageId = "sha256:vpn-old", Running = true, Hostname = VpnId[..12]
        };
        state.Containers[AppId] = new SimulatedContainer
        {
            Id = AppId,
            Name = "torrent",
            Image = "linuxserver/qbittorrent:latest",
            ImageId = "sha256:app-old",
            Running = true,
            Hostname = VpnId[..12], // Docker reports the owner's hostname
            HostConfig = new HostConfig { NetworkMode = $"container:{VpnId}" }
        };
        state.ImageDigests["sha256:vpn-old"] = ["qmcgaw/gluetun@sha256:vpn-old"];
        state.ImageDigests["sha256:app-old"] = ["linuxserver/qbittorrent@sha256:app-old"];
        return state;
    }

    private static FakeRegistryHelper Registry(bool vpnUpdated, bool appUpdated) => new(new Dictionary<string, string?>
    {
        ["qmcgaw/gluetun:latest"] = vpnUpdated ? "sha256:vpn-new" : "sha256:vpn-old",
        ["linuxserver/qbittorrent:latest"] = appUpdated ? "sha256:app-new" : "sha256:app-old"
    });

    private static DockerHelper CreateHelper(SimulatedDockerState state, FakeRegistryHelper registry) =>
        new(NullLogger<DockerHelper>.Instance, new FakeCredentialsHelper(), registry, state.CreateClient(),
            stabilityWindow: TimeSpan.FromMilliseconds(5), selfHostname: "not-a-container",
            healthCheckTimeout: TimeSpan.FromSeconds(1), pollInterval: TimeSpan.FromMilliseconds(2));

    private static SimulatedContainer Current(SimulatedDockerState state, string name) =>
        Assert.Single(state.Containers.Values, c => c.Name == name);

    private static void ClearEnv()
    {
        Environment.SetEnvironmentVariable("EXCLUDED_CONTAINERS", "");
        Environment.SetEnvironmentVariable("IMAGE_TAG_OVERRIDES", "");
    }

    [Fact]
    public void Grouping_ContainerOnAnothersNetworkStack_IsGroupedAfterIt()
    {
        var state = VpnWithApp();
        var listed = state.CreateClient().Containers.ListContainersAsync(new ContainersListParameters()).Result;

        var (groups, cyclic) = new DependencyGraphBuilder().GroupDependentContainersSafely(listed);

        Assert.Empty(cyclic);
        var group = Assert.Single(groups.Values);
        Assert.Equal(["/vpn", "/torrent"], group.Select(c => c.Names.First()));
    }

    [Fact]
    public async Task OwnerUpdated_FollowerIsRecreatedOnTheNewOwnersNetworkStack()
    {
        ClearEnv();
        var state = VpnWithApp();

        var summary = await CreateHelper(state, Registry(vpnUpdated: true, appUpdated: false)).CheckForImageUpdates();

        Assert.Empty(summary.Rollbacks);
        Assert.Equal("vpn", Assert.Single(summary.Successes).ContainerName);
        var vpn = Current(state, "vpn");
        var app = Current(state, "torrent");
        Assert.NotEqual(VpnId, vpn.Id);
        Assert.NotEqual(AppId, app.Id);
        Assert.True(app.Running);
        Assert.Equal($"container:{vpn.Id}", app.HostConfig.NetworkMode);
        Assert.Equal("linuxserver/qbittorrent:latest", app.Image);
        Assert.DoesNotContain(state.PulledImages, p => p.FromImage == "linuxserver/qbittorrent");
        Assert.Equal(2, state.Containers.Count);
    }

    [Fact]
    public async Task FollowerUpdated_KeepsItsOwnerAndDropsTheOwnersHostname()
    {
        ClearEnv();
        var state = VpnWithApp();

        var summary = await CreateHelper(state, Registry(vpnUpdated: false, appUpdated: true)).CheckForImageUpdates();

        Assert.Empty(summary.Rollbacks);
        Assert.Equal("torrent", Assert.Single(summary.Successes).ContainerName);
        Assert.Equal(VpnId, Current(state, "vpn").Id);
        Assert.Equal($"container:{VpnId}", Current(state, "torrent").HostConfig.NetworkMode);
        Assert.Equal(string.Empty, Assert.Single(state.CreatedContainers).Hostname);
    }

    [Fact]
    public async Task BothUpdated_FollowerJoinsTheNewOwner()
    {
        ClearEnv();
        var state = VpnWithApp();

        var summary = await CreateHelper(state, Registry(vpnUpdated: true, appUpdated: true)).CheckForImageUpdates();

        Assert.Equal(["vpn", "torrent"], summary.Successes.Select(s => s.ContainerName));
        Assert.Equal($"container:{Current(state, "vpn").Id}", Current(state, "torrent").HostConfig.NetworkMode);
    }

    [Fact]
    public async Task FollowerFailsAfterOwnerWasReplaced_RollsBackAndStartsTheOwnerFirst()
    {
        ClearEnv();
        var state = VpnWithApp();
        state.OnStartContainerCrash = c => c.Name == "torrent" && c.Id != AppId;

        var summary = await CreateHelper(state, Registry(vpnUpdated: true, appUpdated: false)).CheckForImageUpdates();

        Assert.Empty(summary.Successes);
        Assert.Contains(summary.Rollbacks, r => r.ContainerName == "vpn");
        Assert.Equal(VpnId, Current(state, "vpn").Id);
        Assert.Equal(AppId, Current(state, "torrent").Id);
        Assert.True(Current(state, "vpn").Running);
        Assert.True(Current(state, "torrent").Running);
        Assert.True(state.OperationLog.LastIndexOf("start:vpn") < state.OperationLog.LastIndexOf("start:torrent"),
            string.Join(", ", state.OperationLog));
    }

    [Fact]
    public async Task TargetedOwnerUpdateWithoutDependencies_StillBringsItsFollowers()
    {
        ClearEnv();
        var state = VpnWithApp();

        var summary = await CreateHelper(state, Registry(vpnUpdated: true, appUpdated: true))
            .CheckForImageUpdatesForContainer("vpn", includeDependencies: false);

        Assert.Equal("vpn", Assert.Single(summary.Successes).ContainerName);
        Assert.Equal($"container:{Current(state, "vpn").Id}", Current(state, "torrent").HostConfig.NetworkMode);
        Assert.DoesNotContain(state.PulledImages, p => p.FromImage == "linuxserver/qbittorrent");
    }
}
