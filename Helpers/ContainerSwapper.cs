using System.Diagnostics;
using Docker.DotNet;
using Docker.DotNet.Models;
using MobySync.Models;

namespace MobySync.Helpers;

public class ContainerSwapper(
    IDockerClient dockerClient,
    ContainerHealthVerifier healthVerifier,
    ILogger logger)
{
    /// <summary>
    /// Suffix for the containers MobySync renames during a swap. It is namespaced so that only containers
    /// MobySync created are ever recovered, removed, or treated as a backup: users commonly run their own
    /// "&lt;name&gt;-backup" containers (backup sidecars, one-shot backup jobs).
    /// </summary>
    public const string BackupSuffix = "-mobysync-backup";

    public static string GetBackupName(string originalName) => originalName + BackupSuffix;

    public static bool IsBackupName(string? containerName) =>
        TryGetOriginalName(containerName, out _);

    public static bool TryGetOriginalName(string? backupName, out string originalName)
    {
        originalName = string.Empty;

        if (string.IsNullOrWhiteSpace(backupName)
            || !backupName.EndsWith(BackupSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        originalName = backupName[..^BackupSuffix.Length];
        return !string.IsNullOrWhiteSpace(originalName);
    }

    /// <param name="containersForReplace">The group's containers to replace, dependencies first.</param>
    /// <param name="resolveTargetTag">Resolves the tag each container is updated to.</param>
    /// <param name="summary">Receives the outcome.</param>
    /// <param name="reattachOnly">
    /// IDs of containers that only follow the network stack of a container replaced before them: they are recreated
    /// on their current image, against the replacement, and not reported as updated.
    /// </param>
    public async Task ReplaceContainerGroupAsync(
        IList<ContainerListResponse> containersForReplace,
        Func<ContainerListResponse, string, string> resolveTargetTag,
        UpdateSummary summary,
        IReadOnlySet<string>? reattachOnly = null)
    {
        // Rollbacks are executed in the opposite direction
        var transactionLog = new Stack<ContainerCheckpoint>();
        var groupSuccesses = new List<ContainerUpdateResult>();
        var replacedIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var containerForUpdate in containersForReplace)
        {
            ContainerInspectResponse? containerConfiguration = null;
            var baseImageName = ImageTagResolver.FetchBaseImageName(containerForUpdate.Image);
            var targetTag = resolveTargetTag(containerForUpdate, baseImageName);
            var newContainerId = string.Empty;
            var originalName = containerForUpdate.Names.First().Replace("/", "");
            var backupName = GetBackupName(originalName);
            var isReattach = reattachOnly?.Contains(containerForUpdate.ID) == true;

            try
            {
                containerConfiguration = await dockerClient.Containers.InspectContainerAsync(containerForUpdate.ID);

                // A container that only follows its network owner keeps the image reference it was created from
                var image = isReattach && !string.IsNullOrWhiteSpace(containerConfiguration.Config?.Image)
                    ? containerConfiguration.Config.Image
                    : $"{baseImageName}:{targetTag}";

                await SwapSingleContainerAsync(
                    containerConfiguration,
                    originalName,
                    backupName,
                    image,
                    replacedIds,
                    id => newContainerId = id);

                transactionLog.Push(new ContainerCheckpoint
                {
                    OldId = containerConfiguration.ID,
                    NewId = newContainerId,
                    OriginalName = originalName,
                    BackupName = backupName,
                    OriginalNetworks = containerConfiguration.NetworkSettings?.Networks
                });

                replacedIds[containerConfiguration.ID] = newContainerId;

                if (isReattach)
                {
                    logger.LogInformation("Recreated {Container} on the network stack of its replaced owner", originalName);
                    continue;
                }

                groupSuccesses.Add(new ContainerUpdateResult
                {
                    ContainerName = originalName,
                    ImageName = baseImageName,
                    NewTag = targetTag,
                    OldVersion = await ImageVersion.ReadAsync(dockerClient, containerConfiguration.Image, logger),
                    NewVersion = await ImageVersion.ReadAsync(dockerClient, image, logger),
                    Success = true
                });

                logger.LogInformation("Successfully updated {Container} to {Tag}", originalName, targetTag);
            }
            catch (Exception ex)
            {
                logger.LogCritical(ex, "An unexpected error occurred while trying to replace container {Container}. " +
                                       "Reverting changes of previously updated containers", originalName);

                foreach (var previousSuccess in groupSuccesses)
                {
                    summary.Rollbacks.Add(new ContainerUpdateResult
                    {
                        ContainerName = previousSuccess.ContainerName,
                        ImageName = previousSuccess.ImageName,
                        NewTag = previousSuccess.NewTag,
                        ErrorMessage = $"Rolled back because dependent container '{originalName}' failed to update",
                        Success = false
                    });
                }

                summary.Rollbacks.Add(new ContainerUpdateResult
                {
                    ContainerName = originalName,
                    ImageName = baseImageName,
                    ErrorMessage = ex.Message,
                    Success = false
                });

                if (containerConfiguration is not null)
                {
                    transactionLog.Push(new ContainerCheckpoint
                    {
                        OldId = containerConfiguration.ID,
                        NewId = newContainerId,
                        OriginalName = originalName,
                        BackupName = backupName,
                        OriginalNetworks = containerConfiguration.NetworkSettings?.Networks
                    });
                }

                await AttemptRollback(transactionLog);
                return;
            }
        }

        summary.Successes.AddRange(groupSuccesses);

        foreach (var checkpoint in transactionLog)
        {
            try
            {
                await dockerClient.Containers.RemoveContainerAsync(checkpoint.OldId, new ContainerRemoveParameters { Force = true });
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to remove backup container {BackupName}, manual intervention is needed", checkpoint.BackupName);
            }
        }
    }

    public async Task<UpdateSummary> ExecuteSelfUpdateSwapAsync(
        string targetContainerId,
        string? targetImageOverride,
        bool pruneImages)
    {
        var summary = new UpdateSummary();
        var stopwatch = Stopwatch.StartNew();
        var transactionLog = new Stack<ContainerCheckpoint>();

        ContainerInspectResponse containerConfiguration;
        try
        {
            containerConfiguration = await dockerClient.Containers.InspectContainerAsync(targetContainerId);
        }
        catch (Exception ex)
        {
            logger.LogCritical(ex, "Failed to inspect target container {ContainerId} for self-update", targetContainerId);
            summary.FailedPulls.Add(new ContainerUpdateResult
            {
                ContainerName = targetContainerId,
                ImageName = targetImageOverride ?? "mobysync",
                ErrorMessage = $"Inspect target failed: {ex.Message}",
                Success = false
            });
            summary.TotalDuration = stopwatch.Elapsed;
            return summary;
        }

        var originalName = containerConfiguration.Name.TrimStart('/');
        var backupName = GetBackupName(originalName);
        var fullImage = !string.IsNullOrWhiteSpace(targetImageOverride)
            ? targetImageOverride
            : (containerConfiguration.Config?.Image ?? "mobysync:latest");

        var baseImageName = ImageTagResolver.FetchBaseImageName(fullImage);
        var targetTag = ImageTagResolver.ExtractTagFromImage(fullImage) ?? "latest";
        var newContainerId = string.Empty;

        try
        {
            await SwapSingleContainerAsync(
                containerConfiguration,
                originalName,
                backupName,
                $"{baseImageName}:{targetTag}",
                new Dictionary<string, string>(),
                id => newContainerId = id);

            // Read before the old container is removed and its image pruned
            var oldVersion = await ImageVersion.ReadAsync(dockerClient, containerConfiguration.Image, logger);
            var newVersion = await ImageVersion.ReadAsync(dockerClient, $"{baseImageName}:{targetTag}", logger);

            try
            {
                await dockerClient.Containers.RemoveContainerAsync(containerConfiguration.ID, new ContainerRemoveParameters { Force = true });
            }
            catch (Exception removeEx)
            {
                logger.LogWarning(removeEx, "Failed to remove backup container {BackupName}, manual intervention is needed", backupName);
            }

            if (pruneImages)
            {
                try
                {
                    await dockerClient.Images.PruneImagesAsync(new ImagesPruneParameters());
                }
                catch (Exception pruneEx)
                {
                    logger.LogWarning(pruneEx, "Failed to prune dangling images after self-update of {Container}", originalName);
                }
            }

            summary.Successes.Add(new ContainerUpdateResult
            {
                ContainerName = originalName,
                ImageName = baseImageName,
                NewTag = targetTag,
                OldVersion = oldVersion,
                NewVersion = newVersion,
                Success = true
            });

            logger.LogInformation("Successfully self-updated {Container} to {Tag}", originalName, targetTag);
        }
        catch (Exception ex)
        {
            logger.LogCritical(ex, "Self-update failed while replacing {Container}. Rolling back to previous container.", originalName);

            summary.Rollbacks.Add(new ContainerUpdateResult
            {
                ContainerName = originalName,
                ImageName = baseImageName,
                ErrorMessage = ex.Message,
                Success = false
            });

            transactionLog.Push(new ContainerCheckpoint
            {
                OldId = containerConfiguration.ID,
                NewId = newContainerId,
                OriginalName = originalName,
                BackupName = backupName,
                OriginalNetworks = containerConfiguration.NetworkSettings?.Networks
            });

            await AttemptRollback(transactionLog);
        }
        finally
        {
            summary.TotalDuration = stopwatch.Elapsed;
        }

        return summary;
    }

    public async Task<bool> RecoverOrphanedBackupsAsync(
        IList<ContainerListResponse> allContainers,
        IReadOnlySet<string> excludedContainers)
    {
        var recoveredAny = false;

        foreach (var backup in allContainers)
        {
            var backupName = backup.Names.FirstOrDefault()?.TrimStart('/');

            // Only containers carrying MobySync's own suffix are backups; anything else belongs to the user
            if (!TryGetOriginalName(backupName, out var originalName)
                || excludedContainers.Contains(backupName!)
                || excludedContainers.Contains(originalName))
            {
                continue;
            }

            var primaryContainer = allContainers.FirstOrDefault(other =>
                other.ID != backup.ID &&
                other.Names.Any(n => string.Equals(n.TrimStart('/'), originalName, StringComparison.OrdinalIgnoreCase)));

            var backupRunning = IsRunning(backup);

            if (primaryContainer is not null && IsRunning(primaryContainer))
            {
                // The replacement is serving; a stopped backup is cleaned up by the next swap of this container.
                // A running one (e.g. restarted by a restart policy after a daemon restart) is ambiguous: leave it.
                if (backupRunning)
                {
                    logger.LogWarning(
                        "Backup container {BackupName} is running alongside {OriginalName}. Leaving both untouched; " +
                        "remove the backup manually once the primary is confirmed healthy",
                        backupName, originalName);
                }

                continue;
            }

            try
            {
                logger.LogWarning("Recovering orphaned backup container {BackupName} back to {OriginalName}",
                    backupName, originalName);

                // A non-running primary is the unverified replacement from the interrupted swap
                if (primaryContainer is not null)
                {
                    await dockerClient.Containers.RemoveContainerAsync(
                        primaryContainer.ID,
                        new ContainerRemoveParameters { Force = true });
                }

                await dockerClient.Containers.RenameContainerAsync(
                    backup.ID,
                    new ContainerRenameParameters { NewName = originalName },
                    CancellationToken.None);

                // Interrupted between rename and stop: it never went down, so only the name needed restoring
                if (!backupRunning)
                {
                    await dockerClient.Containers.StartContainerAsync(backup.ID, new ContainerStartParameters());
                }

                recoveredAny = true;
            }
            catch (Exception ex)
            {
                logger.LogCritical(ex, "Failed to recover orphaned backup container {BackupName} as {OriginalName}",
                    backupName, originalName);
            }
        }

        return recoveredAny;
    }

    private static bool IsRunning(ContainerListResponse container) =>
        string.Equals(container.State, "running", StringComparison.OrdinalIgnoreCase);

    private async Task SwapSingleContainerAsync(
        ContainerInspectResponse containerConfiguration,
        string originalName,
        string backupName,
        string image,
        IReadOnlyDictionary<string, string> replacedIds,
        Action<string> onCreated)
    {
        // Clean up any leftover backup container from a previous interrupted run
        var allContainers = await dockerClient.Containers.ListContainersAsync(new ContainersListParameters { All = true });
        var staleBackup = allContainers.FirstOrDefault(c =>
            c.ID != containerConfiguration.ID &&
            c.Names.Any(n => string.Equals(n.TrimStart('/'), backupName, StringComparison.OrdinalIgnoreCase)));

        if (staleBackup is not null)
        {
            if (string.Equals(staleBackup.State, "running", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Cannot replace container '{originalName}' because backup container '{backupName}' is currently running");
            }

            await dockerClient.Containers.RemoveContainerAsync(staleBackup.ID, new ContainerRemoveParameters { Force = true });
        }

        // Clear Docker-generated short-ID hostname so the new container gets its own short ID as hostname
        if (containerConfiguration.Config is not null
            && !string.IsNullOrEmpty(containerConfiguration.Config.Hostname)
            && containerConfiguration.ID.StartsWith(containerConfiguration.Config.Hostname, StringComparison.OrdinalIgnoreCase))
        {
            containerConfiguration.Config.Hostname = string.Empty;
        }

        var (primaryNetworkingConfig, secondaryNetworks) = SplitPrimaryAndSecondaryNetworks(containerConfiguration);

        var createParams = containerConfiguration.Config is not null
            ? new CreateContainerParameters(containerConfiguration.Config)
            : new CreateContainerParameters();

        if (containerConfiguration.Config is not null)
            await RemoveOldImageDefaultsAsync(createParams, containerConfiguration, originalName);

        createParams.Image = image;
        createParams.HostConfig = containerConfiguration.HostConfig;
        createParams.NetworkingConfig = primaryNetworkingConfig;
        createParams.Name = originalName;

        if (createParams.HostConfig is not null)
        {
            var keptVolumes = AnonymousVolumes.Preserve(createParams.HostConfig, containerConfiguration.Mounts);

            if (keptVolumes.Count > 0)
                logger.LogInformation("Keeping the anonymous volumes of {Container} at {Paths}", originalName, string.Join(", ", keptVolumes));
        }

        if (SharedNetwork.OwnerReference(createParams.HostConfig?.NetworkMode) is { } networkOwner)
        {
            // The owner was replaced earlier in this group: join the replacement, not the stopped original
            var replacedOwner = replacedIds.FirstOrDefault(r => SharedNetwork.Refers(networkOwner, r.Key));
            if (replacedOwner.Value is not null)
                createParams.HostConfig!.NetworkMode = SharedNetwork.NetworkModeFor(replacedOwner.Value);

            SharedNetwork.ClearSettingsOwnedByTheNetwork(createParams);
        }

        // Rename and stop the old container to avoid name/port conflicts
        await dockerClient.Containers.RenameContainerAsync(
            containerConfiguration.ID,
            new ContainerRenameParameters { NewName = backupName },
            CancellationToken.None);

        await dockerClient.Containers.StopContainerAsync(containerConfiguration.ID, new ContainerStopParameters());

        var createdContainer = await dockerClient.Containers.CreateContainerAsync(createParams);
        onCreated(createdContainer.ID);

        await AttachSecondaryNetworksAsync(createdContainer.ID, originalName, secondaryNetworks);

        var successfulContainerStart = await dockerClient.Containers.StartContainerAsync(createdContainer.ID, new ContainerStartParameters());
        if (!successfulContainerStart)
            throw new InvalidOperationException($"Failed to start container {originalName}");

        await healthVerifier.VerifyContainerStartupAsync(createdContainer.ID, originalName);
    }

    private async Task RemoveOldImageDefaultsAsync(CreateContainerParameters createParams, ContainerInspectResponse container, string containerName)
    {
        if (string.IsNullOrEmpty(container.Image))
            return;

        try
        {
            var oldImage = await dockerClient.Images.InspectImageAsync(container.Image);

            if (oldImage.Config is null)
            {
                logger.LogDebug("Previous image of {Container} reported no config; carrying its full configuration over", containerName);
                return;
            }

            ImageDefaults.RemoveInherited(createParams, oldImage.Config);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not inspect the previous image of {Container}; carrying its full configuration over to the new image", containerName);
        }
    }

    public async Task AttemptRollback(Stack<ContainerCheckpoint> transactionLog)
    {
        // Undo the swaps newest first, then start the originals oldest first: a container that shares another's
        // network stack (or depends on it) can only start once that container is running again
        var toStart = new List<(ContainerCheckpoint Checkpoint, ContainerInspectResponse Inspect)>();

        foreach (var checkpoint in transactionLog)
        {
            logger.LogInformation("Starting rollback process for container: {Container}", checkpoint.OriginalName);

            try
            {
                if (!string.IsNullOrEmpty(checkpoint.NewId))
                {
                    try
                    {
                        logger.LogInformation("Removing failed container instance");
                        await dockerClient.Containers.RemoveContainerAsync(checkpoint.NewId, new ContainerRemoveParameters { Force = true });
                    }
                    catch (Exception removeEx)
                    {
                        logger.LogWarning(removeEx, "Failed to remove failed container {ContainerId} during rollback of {Container}", checkpoint.NewId, checkpoint.OriginalName);
                    }
                }

                var oldContainerInspect = await dockerClient.Containers.InspectContainerAsync(checkpoint.OldId);

                // Only rename it back if it currently holds the backup name
                if (oldContainerInspect.Name.Replace("/", "") == checkpoint.BackupName)
                {
                    try
                    {
                        logger.LogInformation("Restoring original name...");
                        await dockerClient.Containers.RenameContainerAsync(checkpoint.OldId, new ContainerRenameParameters { NewName = checkpoint.OriginalName }, CancellationToken.None);
                    }
                    catch (Exception renameEx)
                    {
                        logger.LogError(renameEx, "Failed to rename backup container {BackupName} back to {OriginalName}; starting backup container directly", checkpoint.BackupName, checkpoint.OriginalName);
                    }
                }

                if (checkpoint.OriginalNetworks is not null && checkpoint.OriginalNetworks.Count > 1)
                {
                    try
                    {
                        var currentNetworks = oldContainerInspect.NetworkSettings?.Networks;
                        foreach (var (networkName, endpoint) in checkpoint.OriginalNetworks)
                        {
                            if (currentNetworks is null || !currentNetworks.ContainsKey(networkName))
                            {
                                var networkTarget = !string.IsNullOrWhiteSpace(endpoint.NetworkID)
                                    ? endpoint.NetworkID
                                    : networkName;

                                await dockerClient.Networks.ConnectNetworkAsync(networkTarget, new NetworkConnectParameters
                                {
                                    Container = checkpoint.OldId,
                                    EndpointConfig = SanitizeEndpointSettings(endpoint, checkpoint.OldId)
                                });
                            }
                        }
                    }
                    catch (Exception netEx)
                    {
                        logger.LogWarning(netEx, "Failed to restore all secondary networks for {Container} during rollback", checkpoint.OriginalName);
                    }
                }

                toStart.Add((checkpoint, oldContainerInspect));
            }
            catch (Exception ex)
            {
                logger.LogCritical(ex, "An unexpected error occurred while trying to rollback container: {Container}. " +
                                       "Manual intervention is needed. Backup container is {BackupName}", checkpoint.OriginalName, checkpoint.BackupName);
            }
        }

        toStart.Reverse();

        foreach (var (checkpoint, oldContainerInspect) in toStart)
        {
            if (oldContainerInspect.State?.Running == true)
                continue;

            try
            {
                await dockerClient.Containers.StartContainerAsync(checkpoint.OldId, new ContainerStartParameters());
            }
            catch (Exception ex)
            {
                logger.LogCritical(ex, "An unexpected error occurred while trying to rollback container: {Container}. " +
                                       "Manual intervention is needed. Backup container is {BackupName}", checkpoint.OriginalName, checkpoint.BackupName);
            }
        }
    }

    private async Task AttachSecondaryNetworksAsync(
        string containerId,
        string containerName,
        IReadOnlyList<(string NetworkName, EndpointSettings Endpoint)> secondaryNetworks)
    {
        foreach (var (networkName, endpoint) in secondaryNetworks)
        {
            var networkTarget = !string.IsNullOrWhiteSpace(endpoint.NetworkID)
                ? endpoint.NetworkID
                : networkName;

            logger.LogInformation("Connecting container {Container} to additional network {Network}", containerName, networkName);

            await dockerClient.Networks.ConnectNetworkAsync(networkTarget, new NetworkConnectParameters
            {
                Container = containerId,
                EndpointConfig = endpoint
            });
        }
    }

    public static (NetworkingConfig PrimaryNetworkingConfig, List<(string NetworkName, EndpointSettings Endpoint)> SecondaryNetworks)
        SplitPrimaryAndSecondaryNetworks(ContainerInspectResponse containerConfiguration)
    {
        var allNetworks = containerConfiguration.NetworkSettings?.Networks;
        if (allNetworks is null || allNetworks.Count == 0)
        {
            return (new NetworkingConfig(), []);
        }

        var networkMode = containerConfiguration.HostConfig?.NetworkMode;
        var primaryNetworkName = !string.IsNullOrWhiteSpace(networkMode) && allNetworks.ContainsKey(networkMode)
            ? networkMode
            : allNetworks.Keys.First();

        var primaryEndpoint = SanitizeEndpointSettings(allNetworks[primaryNetworkName], containerConfiguration.ID);
        var primaryNetworkingConfig = new NetworkingConfig
        {
            EndpointsConfig = new Dictionary<string, EndpointSettings>
            {
                [primaryNetworkName] = primaryEndpoint
            }
        };

        var secondaryNetworks = allNetworks
            .Where(kvp => !string.Equals(kvp.Key, primaryNetworkName, StringComparison.Ordinal))
            .Select(kvp => (NetworkName: kvp.Key, Endpoint: SanitizeEndpointSettings(kvp.Value, containerConfiguration.ID)))
            .ToList();

        return (primaryNetworkingConfig, secondaryNetworks);
    }

    public static EndpointSettings SanitizeEndpointSettings(EndpointSettings source, string oldContainerId)
    {
        var oldShortId = !string.IsNullOrEmpty(oldContainerId) && oldContainerId.Length >= 12
            ? oldContainerId[..12]
            : oldContainerId;

        var sanitizedAliases = source.Aliases?
            .Where(a => !string.Equals(a, oldShortId, StringComparison.OrdinalIgnoreCase))
            .ToList() ?? [];

        return new EndpointSettings
        {
            IPAMConfig = source.IPAMConfig,
            Links = source.Links,
            Aliases = sanitizedAliases,
            NetworkID = source.NetworkID,
            DriverOpts = source.DriverOpts
        };
    }
}
