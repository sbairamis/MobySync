using System.Reflection;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Logging.Abstractions;
using MobySync.Helpers;
using MobySync.Interfaces;
using MobySync.Models;

namespace MobySync.Tests;

public class SimulatedContainer
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Image { get; set; } = string.Empty;
    public string ImageId { get; set; } = string.Empty;
    public bool Running { get; set; } = true;
    public bool Restarting { get; set; }
    public bool OOMKilled { get; set; }
    public bool Dead { get; set; }
    public long ExitCode { get; set; }
    public long Pid { get; set; } = 1000;
    public long RestartCount { get; set; }
    public string StartedAt { get; set; } = "2026-11-09T19:00:00.000000000Z";
    public string? HealthStatus { get; set; }
    public string? HealthLogOutput { get; set; }
    public int InspectCount { get; set; }
    public IDictionary<string, string> Labels { get; set; } = new Dictionary<string, string>();
    public IList<string> Env { get; set; } = new List<string>();
    public string Hostname { get; set; } = string.Empty;
    public HealthcheckConfig? Healthcheck { get; set; }
    public IList<string>? Entrypoint { get; set; }
    public IList<string>? Cmd { get; set; }
    public string? WorkingDir { get; set; }
    public string? User { get; set; }
    public string? StopSignal { get; set; }
    public HostConfig HostConfig { get; set; } = new();
    public IList<MountPoint> Mounts { get; set; } = new List<MountPoint>();
    public IDictionary<string, EndpointSettings> Networks { get; set; } = new Dictionary<string, EndpointSettings>();
}

public class SimulatedDockerState
{
    public Dictionary<string, SimulatedContainer> Containers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<string>> ImageDigests { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The configuration each image ID was built with (its ENTRYPOINT, ENV, HEALTHCHECK...), as image inspect returns it.
    /// </summary>
    public Dictionary<string, DockerOCIImageConfig> ImageConfigs { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Every create request, in order, exactly as MobySync sent it.
    /// </summary>
    public List<CreateContainerParameters> CreatedContainers { get; } = [];

    /// <summary>
    /// The image ID each local reference (e.g. "nginx:latest") points to. Like Docker, a container whose reference now
    /// points to a different image is listed by its image ID instead of the reference.
    /// </summary>
    public Dictionary<string, string> LocalTags { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<(string FromImage, string Tag)> PulledImages { get; } = [];
    public List<(string NetworkIdOrName, string ContainerId, EndpointSettings? Endpoint)> ConnectedNetworks { get; } = [];
    public List<string> OperationLog { get; } = [];
    public bool PruneCalled { get; set; }

    /// <summary>The daemon's registry settings, as GetSystemInfoAsync reports them.</summary>
    public ServiceConfig? RegistryConfig { get; set; }

    /// <summary>
    /// Optional hook to simulate a newly created container crashing after StartContainerAsync.
    /// </summary>
    public Func<SimulatedContainer, bool>? OnStartContainerCrash { get; set; }

    /// <summary>
    /// Optional hook invoked each time a container is inspected (useful for simulating health transitions or crash loops).
    /// </summary>
    public Action<SimulatedContainer>? OnInspectContainer { get; set; }

    /// <summary>
    /// Optional hook to throw during image pull.
    /// </summary>
    public Action<ImagesCreateParameters>? OnPullImage { get; set; }

    /// <summary>
    /// Optional hook to inspect AuthConfig or throw during image pull.
    /// </summary>
    public Action<ImagesCreateParameters, AuthConfig?>? OnPullImageWithAuth { get; set; }

    /// <summary>
    /// Optional hook to report JSON stream progress messages during image pull.
    /// </summary>
    public Action<ImagesCreateParameters, IProgress<JSONMessage>?>? OnPullImageProgress { get; set; }

    /// <summary>
    /// Optional hook invoked before renaming a container (currentName, newName).
    /// </summary>
    public Action<string, string>? OnRenameContainer { get; set; }

    /// <summary>
    /// Optional hook invoked during image pruning.
    /// </summary>
    public Action? OnPruneImages { get; set; }

    private int _nextIdCounter = 1;

    public IDockerClient CreateClient()
    {
        var containersProxy = DispatchProxy.Create<IContainerOperations, ContainerOperationsProxy>();
        ((ContainerOperationsProxy)(object)containersProxy).State = this;

        var imagesProxy = DispatchProxy.Create<IImageOperations, ImageOperationsProxy>();
        ((ImageOperationsProxy)(object)imagesProxy).State = this;

        var networksProxy = DispatchProxy.Create<INetworkOperations, NetworkOperationsProxy>();
        ((NetworkOperationsProxy)(object)networksProxy).State = this;

        var systemProxy = DispatchProxy.Create<ISystemOperations, SystemOperationsProxy>();
        ((SystemOperationsProxy)(object)systemProxy).State = this;

        var clientProxy = DispatchProxy.Create<IDockerClient, DockerClientProxy>();
        var clientImpl = (DockerClientProxy)(object)clientProxy;
        clientImpl.Containers = containersProxy;
        clientImpl.Images = imagesProxy;
        clientImpl.Networks = networksProxy;
        clientImpl.System = systemProxy;

        return clientProxy;
    }

    public string NextContainerId() => $"f9e8d7c6b5a4{_nextIdCounter++:D4}00000000";
}

public class DockerClientProxy : DispatchProxy
{
    public IContainerOperations Containers { get; set; } = null!;
    public IImageOperations Images { get; set; } = null!;
    public INetworkOperations Networks { get; set; } = null!;
    public ISystemOperations System { get; set; } = null!;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        return targetMethod?.Name switch
        {
            "get_Containers" => Containers,
            "get_Images" => Images,
            "get_Networks" => Networks,
            "get_System" => System,
            "Dispose" => null,
            _ => throw new NotImplementedException($"IDockerClient.{targetMethod?.Name} is not implemented in proxy.")
        };
    }
}

public class ContainerOperationsProxy : DispatchProxy
{
    public SimulatedDockerState State { get; set; } = null!;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        return targetMethod?.Name switch
        {
            nameof(IContainerOperations.ListContainersAsync) => ListContainersAsync(),
            nameof(IContainerOperations.InspectContainerAsync) => InspectContainerAsync((string)args![0]!),
            nameof(IContainerOperations.RenameContainerAsync) => RenameContainerAsync((string)args![0]!, (ContainerRenameParameters)args[1]!),
            nameof(IContainerOperations.StopContainerAsync) => StopContainerAsync((string)args![0]!),
            nameof(IContainerOperations.CreateContainerAsync) => CreateContainerAsync((CreateContainerParameters)args![0]!),
            nameof(IContainerOperations.StartContainerAsync) => StartContainerAsync((string)args![0]!),
            nameof(IContainerOperations.RemoveContainerAsync) => RemoveContainerAsync((string)args![0]!),
            _ => throw new NotImplementedException($"IContainerOperations.{targetMethod?.Name} is not implemented in proxy.")
        };
    }

    private Task<IList<ContainerListResponse>> ListContainersAsync()
    {
        IList<ContainerListResponse> list = State.Containers.Values.Select(c => new ContainerListResponse
        {
            ID = c.Id,
            Names = [$"/{c.Name.TrimStart('/')}"],
            Image = State.LocalTags.TryGetValue(c.Image, out var tagged) && tagged != c.ImageId ? c.ImageId : c.Image,
            ImageID = c.ImageId,
            State = c.Running ? "running" : "exited",
            Labels = c.Labels,
            HostConfig = new SummaryHostConfig { NetworkMode = c.HostConfig.NetworkMode }
        }).ToList();

        return Task.FromResult(list);
    }

    private Task<ContainerInspectResponse> InspectContainerAsync(string id)
    {
        if (!State.Containers.TryGetValue(id, out var c))
            throw new InvalidOperationException($"Container '{id}' not found.");

        c.InspectCount++;
        State.OnInspectContainer?.Invoke(c);

        Health? health = null;
        if (!string.IsNullOrEmpty(c.HealthStatus))
        {
            health = new Health
            {
                Status = c.HealthStatus,
                Log = string.IsNullOrEmpty(c.HealthLogOutput)
                    ? []
                    : [new HealthcheckResult { Output = c.HealthLogOutput, ExitCode = 1 }]
            };
        }

        return Task.FromResult(new ContainerInspectResponse
        {
            ID = c.Id,
            Name = $"/{c.Name.TrimStart('/')}",
            Image = c.ImageId,
            RestartCount = c.RestartCount,
            Config = new ContainerConfig
            {
                Image = c.Image,
                Env = new List<string>(c.Env),
                Labels = new Dictionary<string, string>(c.Labels),
                Hostname = c.Hostname,
                Healthcheck = c.Healthcheck,
                Entrypoint = c.Entrypoint,
                Cmd = c.Cmd,
                WorkingDir = c.WorkingDir,
                User = c.User,
                StopSignal = c.StopSignal
            },
            // Docker returns a fresh copy on every inspect; changing it must not change the container
            HostConfig = System.Text.Json.JsonSerializer.Deserialize<HostConfig>(System.Text.Json.JsonSerializer.Serialize(c.HostConfig))!,
            Mounts = c.Mounts,
            NetworkSettings = new NetworkSettings
            {
                Networks = c.Networks
            },
            State = new State
            {
                Running = c.Running,
                Restarting = c.Restarting,
                OOMKilled = c.OOMKilled,
                Dead = c.Dead,
                ExitCode = c.ExitCode,
                Pid = c.Pid,
                StartedAt = c.StartedAt,
                Health = health
            }
        });
    }

    private Task RenameContainerAsync(string id, ContainerRenameParameters parameters)
    {
        if (!State.Containers.TryGetValue(id, out var c))
            throw new InvalidOperationException($"Container '{id}' not found for rename.");

        var newName = (parameters.NewName ?? string.Empty).TrimStart('/');
        State.OnRenameContainer?.Invoke(c.Name, newName);
        State.OperationLog.Add($"rename:{c.Name}->{newName}");
        c.Name = newName;
        return Task.CompletedTask;
    }

    private Task<bool> StopContainerAsync(string id)
    {
        if (!State.Containers.TryGetValue(id, out var c))
            throw new InvalidOperationException($"Container '{id}' not found for stop.");

        State.OperationLog.Add($"stop:{c.Name}");
        c.Running = false;
        return Task.FromResult(true);
    }

    private Task<CreateContainerResponse> CreateContainerAsync(CreateContainerParameters parameters)
    {
        var name = (parameters.Name ?? string.Empty).TrimStart('/');
        if (State.Containers.Values.Any(existing => string.Equals(existing.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"Conflict: container name '{name}' is already in use.");
        }

        // Docker's rules for a container that uses another container's network stack
        if (NetworkOwner(parameters.HostConfig?.NetworkMode) is { } ownerRef)
        {
            if (FindContainer(ownerRef) is null)
                throw new InvalidOperationException($"No such container: {ownerRef}");
            if (!string.IsNullOrEmpty(parameters.Hostname))
                throw new InvalidOperationException("conflicting options: hostname and the network mode");
            if (parameters.ExposedPorts is { Count: > 0 })
                throw new InvalidOperationException("conflicting options: port exposing and the container type network mode");
        }

        var newId = State.NextContainerId();
        var hostname = string.IsNullOrEmpty(parameters.Hostname) ? newId[..12] : parameters.Hostname;

        var created = new SimulatedContainer
        {
            Id = newId,
            Name = name,
            Image = parameters.Image,
            ImageId = $"sha256:img-{parameters.Image}",
            Running = false,
            Hostname = hostname,
            Healthcheck = parameters.Healthcheck,
            Entrypoint = parameters.Entrypoint,
            Cmd = parameters.Cmd,
            WorkingDir = parameters.WorkingDir,
            User = parameters.User,
            StopSignal = parameters.StopSignal,
            Env = parameters.Env ?? new List<string>(),
            Labels = parameters.Labels ?? new Dictionary<string, string>(),
            HostConfig = parameters.HostConfig ?? new HostConfig(),
            Networks = parameters.NetworkingConfig?.EndpointsConfig ?? new Dictionary<string, EndpointSettings>()
        };

        State.Containers[newId] = created;
        State.CreatedContainers.Add(parameters);
        State.OperationLog.Add($"create:{name}:{parameters.Image}");

        return Task.FromResult(new CreateContainerResponse { ID = newId });
    }

    private Task<bool> StartContainerAsync(string id)
    {
        if (!State.Containers.TryGetValue(id, out var c))
            throw new InvalidOperationException($"Container '{id}' not found for start.");

        State.OperationLog.Add($"start:{c.Name}");

        if (NetworkOwner(c.HostConfig.NetworkMode) is { } ownerRef && FindContainer(ownerRef) is not { Running: true })
            throw new InvalidOperationException($"cannot join network namespace of a non running container: {ownerRef}");

        if (State.OnStartContainerCrash != null && State.OnStartContainerCrash(c))
        {
            c.Running = false;
            c.ExitCode = 139;
        }
        else
        {
            c.Running = true;
            c.ExitCode = 0;
        }

        return Task.FromResult(true);
    }

    private static string? NetworkOwner(string? networkMode) =>
        networkMode is not null && networkMode.StartsWith("container:", StringComparison.Ordinal) ? networkMode["container:".Length..] : null;

    private SimulatedContainer? FindContainer(string idOrName) =>
        State.Containers.Values.FirstOrDefault(c =>
            c.Id == idOrName || (idOrName.Length >= 12 && c.Id.StartsWith(idOrName, StringComparison.Ordinal)) || c.Name == idOrName);

    private Task RemoveContainerAsync(string id)
    {
        if (State.Containers.TryGetValue(id, out var c))
        {
            State.OperationLog.Add($"remove:{c.Name}");
            State.Containers.Remove(id);
        }

        return Task.CompletedTask;
    }
}

public class ImageOperationsProxy : DispatchProxy
{
    public SimulatedDockerState State { get; set; } = null!;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        return targetMethod?.Name switch
        {
            nameof(IImageOperations.InspectImageAsync) => InspectImageAsync((string)args![0]!),
            nameof(IImageOperations.CreateImageAsync) => CreateImageAsync(
                (ImagesCreateParameters)args![0]!,
                args.Length > 1 ? args[1] as AuthConfig : null,
                args.Length > 2 ? args[2] as IProgress<JSONMessage> : null),
            nameof(IImageOperations.PruneImagesAsync) => PruneImagesAsync(),
            _ => throw new NotImplementedException($"IImageOperations.{targetMethod?.Name} is not implemented in proxy.")
        };
    }

    private Task<ImageInspectResponse> InspectImageAsync(string imageId)
    {
        var digests = State.ImageDigests.TryGetValue(imageId, out var list) ? list : [];
        return Task.FromResult(new ImageInspectResponse
        {
            ID = imageId,
            RepoDigests = digests,
            Config = State.ImageConfigs.GetValueOrDefault(imageId)
        });
    }

    private Task CreateImageAsync(ImagesCreateParameters parameters, AuthConfig? authConfig, IProgress<JSONMessage>? progress)
    {
        State.OnPullImage?.Invoke(parameters);
        State.OnPullImageWithAuth?.Invoke(parameters, authConfig);
        State.OnPullImageProgress?.Invoke(parameters, progress);
        State.PulledImages.Add((parameters.FromImage ?? string.Empty, parameters.Tag ?? string.Empty));
        State.OperationLog.Add($"pull:{parameters.FromImage}:{parameters.Tag}");
        return Task.CompletedTask;
    }

    private Task<ImagesPruneResponse> PruneImagesAsync()
    {
        State.OnPruneImages?.Invoke();
        State.PruneCalled = true;
        State.OperationLog.Add("prune");
        return Task.FromResult(new ImagesPruneResponse());
    }
}

public class NetworkOperationsProxy : DispatchProxy
{
    public SimulatedDockerState State { get; set; } = null!;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        return targetMethod?.Name switch
        {
            nameof(INetworkOperations.ConnectNetworkAsync) => ConnectNetworkAsync((string)args![0]!, (NetworkConnectParameters)args[1]!),
            _ => throw new NotImplementedException($"INetworkOperations.{targetMethod?.Name} is not implemented in proxy.")
        };
    }

    private Task ConnectNetworkAsync(string networkIdOrName, NetworkConnectParameters parameters)
    {
        State.ConnectedNetworks.Add((networkIdOrName, parameters.Container, parameters.EndpointConfig));
        State.OperationLog.Add($"connect-network:{networkIdOrName}:{parameters.Container}");

        if (State.Containers.TryGetValue(parameters.Container, out var container) && parameters.EndpointConfig is not null)
        {
            container.Networks[networkIdOrName] = parameters.EndpointConfig;
        }

        return Task.CompletedTask;
    }
}

public class SystemOperationsProxy : DispatchProxy
{
    public SimulatedDockerState State { get; set; } = null!;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        return targetMethod?.Name switch
        {
            nameof(ISystemOperations.GetSystemInfoAsync) => Task.FromResult(new SystemInfoResponse { RegistryConfig = State.RegistryConfig }),
            _ => throw new NotImplementedException($"ISystemOperations.{targetMethod?.Name} is not implemented in proxy.")
        };
    }
}

public class FakeCredentialsHelper() : CredentialsHelper(NullLogger<CredentialsHelper>.Instance)
{
    public Dictionary<string, AuthConfig> CredentialsByImage { get; } = new(StringComparer.OrdinalIgnoreCase);

    public override Task<AuthConfig> FetchCredentials(string baseImageName) =>
        Task.FromResult(CredentialsByImage.TryGetValue(baseImageName, out var auth) ? auth : new AuthConfig());
}

public class FakeRegistryHelper(Dictionary<string, string?> remoteDigests)
    : RegistryHelper(NullLogger<RegistryHelper>.Instance, null!)
{
    public Func<string, string, AuthConfig, Task<string>>? OnGetManifestDigest { get; set; }

    /// <summary>The insecureRegistry flag each check was made with, by "image:tag".</summary>
    public Dictionary<string, bool> InsecureFlags { get; } = new(StringComparer.OrdinalIgnoreCase);

    public override Task<string> GetManifestDigest(string baseImageName, string tag, AuthConfig credentials,
        bool insecureRegistry = false)
    {
        InsecureFlags[$"{baseImageName}:{tag}"] = insecureRegistry;

        if (OnGetManifestDigest is not null)
        {
            return OnGetManifestDigest(baseImageName, tag, credentials);
        }

        // Like the real helper, never answer without a digest: an unknown image is a registry error
        var key = $"{baseImageName}:{tag}";
        return remoteDigests.GetValueOrDefault(key) is { } digest
            ? Task.FromResult(digest)
            : Task.FromException<string>(new InvalidOperationException($"No remote digest configured for {key}"));
    }
}

public class FakeNotificationHelper : INotificationHelper
{
    public bool IsConfigured => true;
    public string ProviderName => "FakeProvider";
    public string WebhookUrl => "http://localhost/webhook";

    public List<UpdateSummary> SentSummaries { get; } = [];
    public int UpdateStartedCount { get; private set; }
    public int StartupTestCount { get; private set; }

    public Task SendSummary(UpdateSummary summary)
    {
        SentSummaries.Add(summary);
        return Task.CompletedTask;
    }

    public Task SendStartupTest()
    {
        StartupTestCount++;
        return Task.CompletedTask;
    }

    public Task SendUpdateStarted()
    {
        UpdateStartedCount++;
        return Task.CompletedTask;
    }
}
