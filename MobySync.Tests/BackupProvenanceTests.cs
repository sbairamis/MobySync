using Microsoft.Extensions.Logging.Abstractions;
using MobySync.Helpers;

namespace MobySync.Tests;

/// <summary>
/// MobySync must only ever touch backup containers it created itself. Users commonly run their own
/// containers named "<something>-backup" (cron backup sidecars, one-shot restic/borg jobs), and those
/// must never be renamed, started, removed, or allowed to block an update.
/// </summary>
[Collection("SequentialEnvTests")]
public class BackupProvenanceTests
{
    private const string BackupSuffix = "-mobysync-backup";

    private static DockerHelper CreateHelper(SimulatedDockerState state, FakeRegistryHelper registry) =>
        new(
            NullLogger<DockerHelper>.Instance,
            new FakeCredentialsHelper(),
            registry,
            state.CreateClient(),
            stabilityWindow: TimeSpan.FromMilliseconds(5),
            selfHostname: "not-a-container-id",
            healthCheckTimeout: TimeSpan.FromSeconds(1),
            pollInterval: TimeSpan.FromMilliseconds(2));

    private static async Task<T> WithCleanEnv<T>(Func<Task<T>> action)
    {
        string[] keys = ["EXCLUDED_CONTAINERS", "IMAGE_TAG_OVERRIDES", "PRUNE_IMAGES"];
        var previous = keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);

        foreach (var key in keys)
            Environment.SetEnvironmentVariable(key, "");

        try
        {
            return await action();
        }
        finally
        {
            foreach (var (key, value) in previous)
                Environment.SetEnvironmentVariable(key, value);
        }
    }

    private static SimulatedContainer Container(string id, string name, string image, string imageId, bool running) => new()
    {
        Id = id,
        Name = name,
        Image = image,
        ImageId = imageId,
        Running = running
    };

    [Fact]
    public async Task CheckForImageUpdates_WhenUserOwnedStoppedContainerEndsWithBackup_DoesNotRenameOrStartIt()
    {
        var state = new SimulatedDockerState();

        // A one-shot job container started by host cron (`docker start restic-backup`), exited between runs
        state.Containers["restic-job-id"] = Container("restic-job-id", "restic-backup", "restic/restic:latest", "sha256:restic", running: false);
        state.Containers["web-id"] = Container("web-id", "web", "nginx:latest", "sha256:nginx", running: true);
        state.ImageDigests["sha256:nginx"] = ["nginx@sha256:current"];

        var registry = new FakeRegistryHelper(new Dictionary<string, string?> { ["nginx:latest"] = "sha256:current" });

        await WithCleanEnv(() => CreateHelper(state, registry).CheckForImageUpdates());

        var job = state.Containers["restic-job-id"];
        Assert.Equal("restic-backup", job.Name);
        Assert.False(job.Running);
        Assert.Empty(state.OperationLog);
    }

    [Fact]
    public async Task CheckForImageUpdates_WhenUserOwnedBackupNamedContainerAndStoppedNamesakeExist_RemovesNeither()
    {
        var state = new SimulatedDockerState();

        // The user deliberately stopped "db"; "db-backup" is their own dump job, also stopped
        state.Containers["db-id"] = Container("db-id", "db", "postgres:latest", "sha256:pg", running: false);
        state.Containers["db-dump-id"] = Container("db-dump-id", "db-backup", "postgres:latest", "sha256:pg", running: false);

        await WithCleanEnv(() => CreateHelper(state, new FakeRegistryHelper([])).CheckForImageUpdates());

        Assert.Equal("db", state.Containers["db-id"].Name);
        Assert.False(state.Containers["db-id"].Running);
        Assert.Equal("db-backup", state.Containers["db-dump-id"].Name);
        Assert.False(state.Containers["db-dump-id"].Running);
        Assert.Empty(state.OperationLog);
    }

    [Fact]
    public async Task CheckForImageUpdates_WhenUserOwnedBackupSidecarIsRunning_StillUpdatesItsNamesake()
    {
        var state = new SimulatedDockerState();

        state.Containers["db-id"] = Container("db-id", "db", "postgres:latest", "sha256:pg-old", running: true);
        state.ImageDigests["sha256:pg-old"] = ["postgres@sha256:old"];

        // A long-running cron backup sidecar, e.g. prodrigestivill/postgres-backup-local
        state.Containers["sidecar-id"] = Container("sidecar-id", "db-backup", "prodrigestivill/postgres-backup-local:latest", "sha256:sidecar", running: true);
        state.ImageDigests["sha256:sidecar"] = ["prodrigestivill/postgres-backup-local@sha256:current"];

        var registry = new FakeRegistryHelper(new Dictionary<string, string?>
        {
            ["postgres:latest"] = "sha256:new",
            ["prodrigestivill/postgres-backup-local:latest"] = "sha256:current"
        });

        var summary = await WithCleanEnv(() => CreateHelper(state, registry).CheckForImageUpdates());

        var updated = Assert.Single(summary.Successes);
        Assert.Equal("db", updated.ContainerName);
        Assert.Empty(summary.Rollbacks);
        Assert.Contains("db-backup", summary.UpToDate);

        Assert.Equal("db-backup", state.Containers["sidecar-id"].Name);
        Assert.True(state.Containers["sidecar-id"].Running);
        Assert.Contains($"rename:db->db{BackupSuffix}", state.OperationLog);
    }

    [Fact]
    public async Task CheckForImageUpdates_WhenUserOwnedBackupNamedContainerIsStopped_DoesNotRemoveItWhileUpdatingNamesake()
    {
        var state = new SimulatedDockerState();

        state.Containers["db-id"] = Container("db-id", "db", "postgres:latest", "sha256:pg-old", running: true);
        state.ImageDigests["sha256:pg-old"] = ["postgres@sha256:old"];
        state.Containers["db-dump-id"] = Container("db-dump-id", "db-backup", "postgres:latest", "sha256:pg-old", running: false);

        var registry = new FakeRegistryHelper(new Dictionary<string, string?> { ["postgres:latest"] = "sha256:new" });

        var summary = await WithCleanEnv(() => CreateHelper(state, registry).CheckForImageUpdates());

        Assert.Equal("db", Assert.Single(summary.Successes).ContainerName);
        Assert.True(state.Containers.ContainsKey("db-dump-id"));
        Assert.Equal("db-backup", state.Containers["db-dump-id"].Name);
        Assert.DoesNotContain("remove:db-backup", state.OperationLog);
    }

    [Fact]
    public async Task CheckForImageUpdates_WhenMobySyncBackupIsRunningWithNoPrimary_RenamesItBackWithoutRestarting()
    {
        var state = new SimulatedDockerState();

        // Interrupted after the rename but before the stop: the backup is still serving traffic under its backup name
        state.Containers["redis-id"] = Container("redis-id", $"redis{BackupSuffix}", "redis:latest", "sha256:redis", running: true);
        state.ImageDigests["sha256:redis"] = ["redis@sha256:current"];

        var registry = new FakeRegistryHelper(new Dictionary<string, string?> { ["redis:latest"] = "sha256:current" });

        var summary = await WithCleanEnv(() => CreateHelper(state, registry).CheckForImageUpdates());

        Assert.Equal("redis", state.Containers["redis-id"].Name);
        Assert.True(state.Containers["redis-id"].Running);
        Assert.Equal([$"rename:redis{BackupSuffix}->redis"], state.OperationLog);
        Assert.Contains("redis", summary.UpToDate);
    }

    [Fact]
    public async Task CheckForImageUpdates_WhenMobySyncBackupIsRunningAlongsidePrimary_NeverTreatsItAsAWorkload()
    {
        var state = new SimulatedDockerState();

        state.Containers["redis-id"] = Container("redis-id", "redis", "redis:latest", "sha256:redis-new", running: true);
        state.ImageDigests["sha256:redis-new"] = ["redis@sha256:current"];

        // e.g. a restart policy of "always" brought a leftover backup back up after a daemon restart
        state.Containers["redis-old-id"] = Container("redis-old-id", $"redis{BackupSuffix}", "redis:latest", "sha256:redis-old", running: true);
        state.ImageDigests["sha256:redis-old"] = ["redis@sha256:old"];

        var registry = new FakeRegistryHelper(new Dictionary<string, string?> { ["redis:latest"] = "sha256:current" });
        var helper = CreateHelper(state, registry);

        var summary = await WithCleanEnv(() => helper.CheckForImageUpdates());
        var targetable = await WithCleanEnv(() => helper.IsMonitoredContainerRunning($"redis{BackupSuffix}"));

        Assert.False(targetable);
        Assert.Equal(["redis"], summary.UpToDate);
        Assert.Empty(summary.Successes);
        Assert.Empty(state.PulledImages);
        Assert.Empty(state.OperationLog);
        Assert.True(state.Containers["redis-old-id"].Running);
    }
}
