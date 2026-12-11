using Docker.DotNet.Models;

namespace MobySync.Helpers;

/// <summary>
/// Finds the containers a container depends on, from three sources: the com.mobysync.depends-on label (container
/// names), the depends_on Docker Compose records on each container (service names within the same project), and
/// sharing another container's network stack.
/// </summary>
public static class ContainerDependencies
{
    public const string DependsOnLabel = "com.mobysync.depends-on";
    public const string ComposeDependsOnLabel = "com.docker.compose.depends_on";
    public const string ComposeProjectLabel = "com.docker.compose.project";
    public const string ComposeServiceLabel = "com.docker.compose.service";

    public static IEnumerable<ContainerListResponse> Of(ContainerListResponse container, IList<ContainerListResponse> candidates)
    {
        var dependencies = new List<ContainerListResponse>();

        foreach (var name in SplitList(Label(container, DependsOnLabel)))
        {
            var dependency = candidates.FirstOrDefault(c => c.Names.First().Replace("/", "") == name);
            if (dependency is not null)
                dependencies.Add(dependency);
        }

        dependencies.AddRange(ComposeDependencies(container, candidates));

        if (SharedNetwork.FindOwner(container, candidates) is { } networkOwner)
            dependencies.Add(networkOwner);

        return dependencies.Distinct();
    }

    /// <summary>
    /// Compose writes depends_on as "service:condition:restart" entries, comma-separated (older releases wrote only
    /// "service"). A service can run as several containers, and each of them is a dependency.
    /// </summary>
    private static IEnumerable<ContainerListResponse> ComposeDependencies(ContainerListResponse container, IList<ContainerListResponse> candidates)
    {
        var project = Label(container, ComposeProjectLabel);
        if (string.IsNullOrEmpty(project))
            return [];

        var services = SplitList(Label(container, ComposeDependsOnLabel))
            .Select(entry => entry.Split(':')[0].Trim())
            .Where(service => service.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

        if (services.Count == 0)
            return [];

        return candidates.Where(candidate =>
            !ReferenceEquals(candidate, container)
            && Label(candidate, ComposeProjectLabel) == project
            && Label(candidate, ComposeServiceLabel) is { } service
            && services.Contains(service));
    }

    private static string? Label(ContainerListResponse container, string key) =>
        container.Labels is not null && container.Labels.TryGetValue(key, out var value) ? value : null;

    private static IEnumerable<string> SplitList(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
