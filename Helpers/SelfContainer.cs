using System.Text.RegularExpressions;

namespace MobySync.Helpers;

/// <summary>
/// Finds the ID of the container MobySync runs in. Docker mounts /etc/hostname, /etc/hosts and /etc/resolv.conf into
/// every container from that container's own directory, so the full ID appears in /proc/self/mountinfo whatever the
/// hostname is: a "hostname:" setting or "network_mode: host" changes the hostname, never these mounts.
/// </summary>
public static partial class SelfContainer
{
    private const string MountInfoPath = "/proc/self/mountinfo";

    // ".../containers/<id>/hostname /etc/hostname ..." (Docker) or ".../overlay-containers/<id>/userdata/hostname ..." (Podman)
    [GeneratedRegex(@"/([0-9a-f]{64})/(?:userdata/)?(?:hostname|hosts|resolv\.conf) /etc/(?:hostname|hosts|resolv\.conf) ")]
    private static partial Regex ContainerFileMount();

    /// <summary>
    /// The container ID found in /proc/self/mountinfo, or null when not running in a container (or it cannot be read).
    /// </summary>
    public static string? ReadContainerId()
    {
        try
        {
            return File.Exists(MountInfoPath) ? ParseContainerId(File.ReadLines(MountInfoPath)) : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static string? ParseContainerId(IEnumerable<string> mountInfoLines)
    {
        foreach (var line in mountInfoLines)
        {
            var match = ContainerFileMount().Match(line);
            if (match.Success)
                return match.Groups[1].Value;
        }

        return null;
    }
}
