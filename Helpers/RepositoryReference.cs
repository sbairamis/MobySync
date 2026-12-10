namespace MobySync.Helpers;

/// <summary>
/// An image repository name (without tag or digest) split into its registry and repository path, normalized
/// the way Docker does it: "nginx", "library/nginx", "docker.io/nginx" and "index.docker.io/library/nginx" all
/// refer to Docker Hub repository "library/nginx".
/// </summary>
public readonly record struct RepositoryReference(string Registry, string Path)
{
    public const string DockerHubRegistry = "docker.io";

    /// <summary>The host serving Docker Hub's registry API; "docker.io" itself only redirects to the website.</summary>
    public const string DockerHubApiHost = "registry-1.docker.io";

    private static readonly HashSet<string> DockerHubAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        DockerHubRegistry,
        "index.docker.io",
        DockerHubApiHost
    };

    public bool IsDockerHub => Registry == DockerHubRegistry;

    /// <summary>The host to send registry V2 API requests to.</summary>
    public string ApiHost => IsDockerHub ? DockerHubApiHost : Registry;

    public static RepositoryReference Parse(string repositoryName)
    {
        var slashIndex = repositoryName.IndexOf('/');
        var firstComponent = slashIndex < 0 ? null : repositoryName[..slashIndex];

        // Same rule as Docker: the first component is a registry only if it looks like a host
        var hasRegistry = firstComponent is not null
            && (firstComponent.Contains('.')
                || firstComponent.Contains(':')
                || firstComponent == "localhost"
                || firstComponent.Any(char.IsUpper));

        var registry = hasRegistry ? firstComponent! : DockerHubRegistry;
        var path = hasRegistry ? repositoryName[(slashIndex + 1)..] : repositoryName;

        if (!DockerHubAliases.Contains(registry))
            return new RepositoryReference(registry, path);

        // Official Docker Hub images live under "library/"
        return new RepositoryReference(DockerHubRegistry, path.Contains('/') ? path : $"library/{path}");
    }
}
