using Docker.DotNet.Models;
using Microsoft.Extensions.Logging.Abstractions;
using MobySync.Helpers;
using MobySync.Models;

namespace MobySync.Tests;

/// <summary>
/// A recreated container must mount the same anonymous volumes as the container it replaces; Docker would otherwise
/// give it new, empty ones.
/// </summary>
[Collection("SequentialEnvTests")]
public class AnonymousVolumesTests
{
    private const string DataVolume = "3f1c9e0a7b5d4c2e8f6a1b0c9d8e7f6a5b4c3d2e1f0a9b8c7d6e5f4a3b2c1d0e";
    private const string CacheVolume = "9a8b7c6d5e4f3a2b1c0d9e8f7a6b5c4d3e2f1a0b9c8d7e6f5a4b3c2d1e0f9a8b";

    private static MountPoint Volume(string name, string destination, bool rw = true) =>
        new() { Type = "volume", Name = name, Source = $"/var/lib/docker/volumes/{name}/_data", Destination = destination, RW = rw };

    [Fact]
    public void Preserve_ImageVolume_IsMountedAgainByName()
    {
        var hostConfig = new HostConfig();

        var kept = AnonymousVolumes.Preserve(hostConfig, [Volume(DataVolume, "/var/lib/postgresql/data")]);

        Assert.Equal(["/var/lib/postgresql/data"], kept);
        var mount = Assert.Single(hostConfig.Mounts);
        Assert.Equal("volume", mount.Type);
        Assert.Equal(DataVolume, mount.Source);
        Assert.Equal("/var/lib/postgresql/data", mount.Target);
        Assert.False(mount.ReadOnly);
    }

    [Fact]
    public void Preserve_ComposeVolumeWithoutName_GetsTheVolumeAndKeepsItsOptions()
    {
        var hostConfig = new HostConfig
        {
            Mounts = [new Mount { Type = "volume", Target = "/data", ReadOnly = true, VolumeOptions = new VolumeOptions { NoCopy = true } }]
        };

        AnonymousVolumes.Preserve(hostConfig, [Volume(DataVolume, "/data", rw: false)]);

        var mount = Assert.Single(hostConfig.Mounts);
        Assert.Equal(DataVolume, mount.Source);
        Assert.Equal("/data", mount.Target);
        Assert.True(mount.ReadOnly);
        Assert.True(mount.VolumeOptions.NoCopy);
    }

    [Fact]
    public void Preserve_ReadOnlyVolume_StaysReadOnly()
    {
        var hostConfig = new HostConfig();

        AnonymousVolumes.Preserve(hostConfig, [Volume(DataVolume, "/seed", rw: false)]);

        Assert.True(Assert.Single(hostConfig.Mounts).ReadOnly);
    }

    [Fact]
    public void Preserve_LeavesNamedVolumesBindMountsAndTmpfsAlone()
    {
        var hostConfig = new HostConfig
        {
            Binds = ["pgdata:/var/lib/postgresql/data", "/srv/conf:/etc/app:ro"],
            Mounts = [new Mount { Type = "volume", Source = "stack_cache", Target = "/cache" }],
            Tmpfs = new Dictionary<string, string> { ["/run"] = "" }
        };

        var kept = AnonymousVolumes.Preserve(hostConfig,
        [
            Volume("pgdata", "/var/lib/postgresql/data"),
            new MountPoint { Type = "bind", Source = "/srv/conf", Destination = "/etc/app", RW = false },
            Volume("stack_cache", "/cache"),
            Volume(DataVolume, "/run")
        ]);

        Assert.Empty(kept);
        Assert.Equal("stack_cache", Assert.Single(hostConfig.Mounts).Source);
    }

    [Fact]
    public void Preserve_KeepsAnonymousVolumesNextToExplicitMounts()
    {
        var hostConfig = new HostConfig { Binds = ["/srv/conf:/etc/app"] };

        var kept = AnonymousVolumes.Preserve(hostConfig,
        [
            new MountPoint { Type = "bind", Source = "/srv/conf", Destination = "/etc/app", RW = true },
            Volume(DataVolume, "/data/"),
            Volume(CacheVolume, "/cache")
        ]);

        Assert.Equal(["/data/", "/cache"], kept);
        Assert.Equal([DataVolume, CacheVolume], hostConfig.Mounts.Select(m => m.Source));
        Assert.Equal(["/srv/conf:/etc/app"], hostConfig.Binds);
    }

    [Fact]
    public void Preserve_WithVolumesFrom_ChangesNothing()
    {
        var hostConfig = new HostConfig { VolumesFrom = ["data-container"] };

        var kept = AnonymousVolumes.Preserve(hostConfig, [Volume(DataVolume, "/data")]);

        Assert.Empty(kept);
        Assert.Null(hostConfig.Mounts);
    }

    [Fact]
    public async Task ReplaceContainerGroup_NewContainerMountsTheOldAnonymousVolumes()
    {
        const string oldId = "db-1111222233334444";
        var state = new SimulatedDockerState();
        state.Containers[oldId] = new SimulatedContainer
        {
            Id = oldId,
            Name = "db",
            Image = "postgres:latest",
            Running = true,
            Hostname = oldId[..12],
            HostConfig = new HostConfig { Binds = ["/srv/db-conf:/etc/postgresql"] },
            Mounts =
            [
                new MountPoint { Type = "bind", Source = "/srv/db-conf", Destination = "/etc/postgresql", RW = true },
                Volume(DataVolume, "/var/lib/postgresql/data")
            ]
        };

        var client = state.CreateClient();
        var verifier = new ContainerHealthVerifier(client, NullLogger.Instance,
            TimeSpan.FromMilliseconds(5), TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(2));
        var swapper = new ContainerSwapper(client, verifier, NullLogger.Instance);
        var summary = new UpdateSummary();

        await swapper.ReplaceContainerGroupAsync(
            [new ContainerListResponse { ID = oldId, Names = ["/db"], Image = "postgres:latest" }],
            (_, _) => "latest",
            summary);

        Assert.Equal("db", Assert.Single(summary.Successes).ContainerName);
        var replacement = Assert.Single(state.Containers.Values);
        Assert.NotEqual(oldId, replacement.Id);
        var dataMount = Assert.Single(replacement.HostConfig.Mounts);
        Assert.Equal(DataVolume, dataMount.Source);
        Assert.Equal("/var/lib/postgresql/data", dataMount.Target);
        Assert.Equal(["/srv/db-conf:/etc/postgresql"], replacement.HostConfig.Binds);
    }
}
