using Docker.DotNet;
using MobySync.Models;

namespace MobySync.Helpers;

/// <summary>
/// Reads the version an image declares in the standard OCI label, so notifications can show what an update changed
/// instead of only the tag it follows.
/// </summary>
public static class ImageVersion
{
    public const string VersionLabel = "org.opencontainers.image.version";

    public static string? FromLabels(IDictionary<string, string>? labels) =>
        labels is not null && labels.TryGetValue(VersionLabel, out var version) && !string.IsNullOrWhiteSpace(version)
            ? version.Trim()
            : null;

    /// <summary>The version of an image, by ID or reference; null when it declares none or cannot be inspected.</summary>
    public static async Task<string?> ReadAsync(IDockerClient dockerClient, string imageIdOrReference, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(imageIdOrReference))
            return null;

        try
        {
            var image = await dockerClient.Images.InspectImageAsync(imageIdOrReference);
            return FromLabels(image.Config?.Labels);
        }
        catch (Exception ex)
        {
            // The version is informational only: never let reading it affect an update
            logger.LogDebug(ex, "Could not read the version of image {Image}", imageIdOrReference);
            return null;
        }
    }

    /// <summary>
    /// Describes an update for a notification: "1.2.0 → 1.3.0" when both versions are known, the new version alone
    /// when only it is, and null when the new image declares no version.
    /// </summary>
    public static string? DescribeChange(ContainerUpdateResult result)
    {
        if (result.NewVersion is null)
            return null;

        if (result.OldVersion is null)
            return result.NewVersion;

        return result.OldVersion == result.NewVersion
            ? $"{result.NewVersion} (rebuilt)"
            : $"{result.OldVersion} → {result.NewVersion}";
    }
}
