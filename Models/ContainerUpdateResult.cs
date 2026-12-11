namespace MobySync.Models;

public class ContainerUpdateResult
{
    public string ContainerName { get; set; } = string.Empty;
    public string ImageName { get; set; } = string.Empty;
    public string OldTag { get; set; } = string.Empty;
    public string NewTag { get; set; } = string.Empty;

    /// <summary>The previous image's version, from its org.opencontainers.image.version label, when it has one.</summary>
    public string? OldVersion { get; set; }

    /// <summary>The new image's version, from its org.opencontainers.image.version label, when it has one.</summary>
    public string? NewVersion { get; set; }

    public string? ErrorMessage { get; set; }
    public bool Success { get; set; }
}
