using Docker.DotNet.Models;

namespace MobySync.Helpers;

/// <summary>
/// Anonymous volumes (an image's VOLUME, "-v /data", or a compose volume without a name) are recorded in a container's
/// config by path only, so Docker gives every container created from that config new, empty volumes. Recreating a
/// container as-is would start it without its data and leave the data in volumes nothing mounts any more. Like
/// "docker compose up", the replacement mounts the old container's anonymous volumes again, by name.
/// </summary>
public static class AnonymousVolumes
{
    /// <summary>
    /// Adds a mount to <paramref name="hostConfig"/> for every anonymous volume in <paramref name="currentMounts"/>,
    /// the mounts of the container being replaced. Returns the paths that were kept.
    /// </summary>
    public static IReadOnlyList<string> Preserve(HostConfig hostConfig, IEnumerable<MountPoint>? currentMounts)
    {
        // Volumes from other containers come back through VolumesFrom; mounting them by name as well would collide
        if (currentMounts is null || hostConfig.VolumesFrom is { Count: > 0 })
            return [];

        var explicitTargets = ExplicitTargets(hostConfig);
        var mounts = hostConfig.Mounts?.ToList() ?? [];
        var preserved = new List<string>();

        foreach (var current in currentMounts)
        {
            if (!string.Equals(current.Type, "volume", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrEmpty(current.Name)
                || string.IsNullOrEmpty(current.Destination)
                || explicitTargets.Contains(NormalizePath(current.Destination)))
            {
                continue;
            }

            // A compose volume without a name is a mount with no source: keep its options and give it the volume
            var declared = mounts.FindIndex(m => IsAnonymousVolumeMount(m) && SamePath(m.Target, current.Destination));

            if (declared >= 0)
            {
                var mount = mounts[declared];
                mounts[declared] = new Mount
                {
                    Type = mount.Type,
                    Source = current.Name,
                    Target = mount.Target,
                    ReadOnly = mount.ReadOnly,
                    Consistency = mount.Consistency,
                    VolumeOptions = mount.VolumeOptions
                };
            }
            else
            {
                mounts.Add(new Mount
                {
                    Type = "volume",
                    Source = current.Name,
                    Target = current.Destination,
                    ReadOnly = !current.RW
                });
            }

            preserved.Add(current.Destination);
        }

        if (preserved.Count > 0)
            hostConfig.Mounts = mounts;

        return preserved;
    }

    // Paths the container's own configuration already mounts something specific at: bind mounts, named volumes, tmpfs
    private static HashSet<string> ExplicitTargets(HostConfig hostConfig)
    {
        var targets = new HashSet<string>(StringComparer.Ordinal);

        foreach (var bind in hostConfig.Binds ?? [])
        {
            // "source:target[:options]"
            var parts = bind.Split(':');
            if (parts.Length >= 2)
                targets.Add(NormalizePath(parts[1]));
        }

        foreach (var mount in hostConfig.Mounts ?? [])
        {
            if (!IsAnonymousVolumeMount(mount) && !string.IsNullOrEmpty(mount.Target))
                targets.Add(NormalizePath(mount.Target));
        }

        foreach (var tmpfsPath in hostConfig.Tmpfs?.Keys ?? [])
            targets.Add(NormalizePath(tmpfsPath));

        return targets;
    }

    private static bool IsAnonymousVolumeMount(Mount mount) =>
        string.Equals(mount.Type, "volume", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(mount.Source);

    private static bool SamePath(string? a, string? b) => NormalizePath(a) == NormalizePath(b);

    private static string NormalizePath(string? path)
    {
        var trimmed = (path ?? string.Empty).TrimEnd('/');
        return trimmed.Length == 0 ? "/" : trimmed;
    }
}
