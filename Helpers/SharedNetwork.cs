using Docker.DotNet.Models;

namespace MobySync.Helpers;

/// <summary>
/// Containers that share another container's network stack ("network_mode: container:vpn", or compose's
/// "network_mode: service:vpn") are bound to that container by ID: Docker records "container:&lt;full id&gt;" even when a
/// name was given. Replacing the owner leaves them with no network until they are recreated against the new owner.
/// </summary>
public static class SharedNetwork
{
    private const string Prefix = "container:";

    /// <summary>
    /// The container ID or name a "container:..." network mode points to, or null for any other mode.
    /// </summary>
    public static string? OwnerReference(string? networkMode) =>
        networkMode is not null && networkMode.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) && networkMode.Length > Prefix.Length
            ? networkMode[Prefix.Length..]
            : null;

    public static string NetworkModeFor(string ownerId) => Prefix + ownerId;

    /// <summary>
    /// The container among <paramref name="candidates"/> whose network stack <paramref name="container"/> uses, if any.
    /// </summary>
    public static ContainerListResponse? FindOwner(ContainerListResponse container, IEnumerable<ContainerListResponse> candidates)
    {
        var owner = OwnerReference(container.HostConfig?.NetworkMode);
        if (owner is null)
            return null;

        return candidates.FirstOrDefault(c => c.ID != container.ID && Refers(owner, c.ID, c.Names));
    }

    /// <summary>
    /// True when <paramref name="reference"/> (an ID, ID prefix or name) refers to the given container.
    /// </summary>
    public static bool Refers(string reference, string containerId, IEnumerable<string>? names = null) =>
        string.Equals(reference, containerId, StringComparison.OrdinalIgnoreCase)
        || (reference.Length >= 12 && containerId.StartsWith(reference, StringComparison.OrdinalIgnoreCase))
        || (names ?? []).Any(n => string.Equals(n.TrimStart('/'), reference, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Clears the settings Docker refuses for a container that uses another container's network stack. Docker fills
    /// some of them in itself (the hostname is the owner's, exposed ports come from the image), so a configuration
    /// read back with inspect cannot be used as-is to create such a container.
    /// </summary>
    public static void ClearSettingsOwnedByTheNetwork(CreateContainerParameters create)
    {
        create.Hostname = string.Empty;
        create.Domainname = string.Empty;
        create.ExposedPorts = null;
    }
}
