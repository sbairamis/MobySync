using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using Docker.DotNet.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MobySync.Helpers;

namespace MobySync.Tests;

/// <summary>
/// Self-hosted registry setups: Basic auth (registry:2 with htpasswd), plain-HTTP registries the Docker daemon
/// treats as insecure, and config.json entries whose credentials are kept by a credential helper.
/// </summary>
[Collection("SequentialEnvTests")]
public class RegistryAuthTests
{
    private const string Digest = "sha256:5cd0a1d9e8d1e1f5c9e1a0b4fbb3e0a57c0d8f5e0e9f7c3b1a2d4e6f8a0b2c4d";

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url, AuthenticationHeaderValue? Authorization)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!.ToString(), request.Headers.Authorization));
            return Task.FromResult(respond(request));
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public List<string> ClientNames { get; } = [];

        public HttpClient CreateClient(string name)
        {
            ClientNames.Add(name);
            return new HttpClient(handler, disposeHandler: false);
        }
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }

    private static readonly string LabBasic = Convert.ToBase64String(Encoding.UTF8.GetBytes("lab:labpass"));

    private static HttpResponseMessage Manifest()
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Headers.TryAddWithoutValidation("Docker-Content-Digest", Digest);
        return response;
    }

    private static HttpResponseMessage BasicChallenge()
    {
        var response = new HttpResponseMessage(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue("Basic", "realm=\"Registry Realm\""));
        return response;
    }

    // registry:2 with htpasswd: every request needs the Basic credentials, and there is no token service
    private static Handler HtpasswdRegistry() => new(req =>
        req.Headers.Authorization is { Scheme: "Basic" } auth && auth.Parameter == LabBasic
            ? req.RequestUri!.AbsolutePath == "/v2/" ? new HttpResponseMessage(HttpStatusCode.OK) : Manifest()
            : BasicChallenge());

    [Fact]
    public async Task GetManifestDigest_BasicAuthRegistry_SendsTheCredentialsWithTheManifestRequest()
    {
        var handler = HtpasswdRegistry();
        var helper = new RegistryHelper(NullLogger<RegistryHelper>.Instance, new Factory(handler));

        var digest = await helper.GetManifestDigest("registry.lab:5444/team/app", "latest",
            new AuthConfig { Username = "lab", Password = "labpass" });

        Assert.Equal(Digest, digest);
        Assert.DoesNotContain(handler.Requests, r => r.Url.Contains("Registry Realm") || r.Url.Contains("Registry%20Realm"));
        var manifest = Assert.Single(handler.Requests, r => r.Url.Contains("/manifests/"));
        Assert.Equal("https://registry.lab:5444/v2/team/app/manifests/latest", manifest.Url);
        Assert.Equal("Basic", manifest.Authorization?.Scheme);
        Assert.Equal(LabBasic, manifest.Authorization?.Parameter);
    }

    [Fact]
    public async Task GetManifestDigest_BasicAuthRegistryWithoutCredentials_SaysCredentialsAreMissing()
    {
        var handler = HtpasswdRegistry();
        var helper = new RegistryHelper(NullLogger<RegistryHelper>.Instance, new Factory(handler));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            helper.GetManifestDigest("registry.lab:5444/team/app", "latest", new AuthConfig()));

        Assert.Equal("registry.lab:5444 requires a username and password (HTTP Basic) and none were found in config.json for it", ex.Message);
        Assert.Equal("https://registry.lab:5444/v2/", Assert.Single(handler.Requests).Url);
    }

    [Fact]
    public async Task GetManifestDigest_BasicAuthRegistryRejectingTheCredentials_ReportsTheRejection()
    {
        var handler = HtpasswdRegistry();
        var helper = new RegistryHelper(NullLogger<RegistryHelper>.Instance, new Factory(handler));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            helper.GetManifestDigest("registry.lab:5444/team/app", "latest", new AuthConfig { Username = "lab", Password = "wrong" }));

        Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
        Assert.Single(handler.Requests, r => r.Url.EndsWith("/v2/"));
    }

    private static Handler PlainHttpRegistry() => new(req =>
        req.RequestUri!.Scheme == "https"
            ? throw new HttpRequestException("The SSL connection could not be established, see inner exception.")
            : req.RequestUri.AbsolutePath == "/v2/" ? new HttpResponseMessage(HttpStatusCode.OK) : Manifest());

    [Fact]
    public async Task GetManifestDigest_InsecureRegistryWithoutHttps_FallsBackToPlainHttp()
    {
        var handler = PlainHttpRegistry();
        var factory = new Factory(handler);
        var helper = new RegistryHelper(NullLogger<RegistryHelper>.Instance, factory);

        var digest = await helper.GetManifestDigest("registry.lab:5000/team/app", "latest", new AuthConfig(), insecureRegistry: true);

        Assert.Equal(Digest, digest);
        Assert.Equal("https://registry.lab:5000/v2/", handler.Requests[0].Url);
        Assert.Equal("http://registry.lab:5000/v2/team/app/manifests/latest", handler.Requests.Last().Url);
        Assert.All(factory.ClientNames, name => Assert.Equal(RegistryHelper.InsecureClientName, name));
    }

    [Fact]
    public async Task GetManifestDigest_SecureRegistryWithoutHttps_NeverFallsBackToPlainHttp()
    {
        var handler = PlainHttpRegistry();
        var factory = new Factory(handler);
        var helper = new RegistryHelper(NullLogger<RegistryHelper>.Instance, factory);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            helper.GetManifestDigest("registry.lab:5000/team/app", "latest", new AuthConfig { Username = "lab", Password = "labpass" }));

        Assert.All(handler.Requests, r => Assert.StartsWith("https://", r.Url));
        Assert.DoesNotContain(RegistryHelper.InsecureClientName, factory.ClientNames);
    }

    [Fact]
    public async Task GetManifestDigest_InsecureRegistryServingHttps_StaysOnHttps()
    {
        var handler = new Handler(req => req.RequestUri!.AbsolutePath == "/v2/" ? new HttpResponseMessage(HttpStatusCode.OK) : Manifest());
        var helper = new RegistryHelper(NullLogger<RegistryHelper>.Instance, new Factory(handler));

        await helper.GetManifestDigest("registry.lab:5443/team/app", "latest", new AuthConfig(), insecureRegistry: true);

        Assert.All(handler.Requests, r => Assert.StartsWith("https://", r.Url));
    }

    private static ServiceConfig DaemonConfig(params (string Name, bool Secure)[] indexes) => new()
    {
        InsecureRegistryCIDRs = ["::1/128", "127.0.0.0/8"],
        IndexConfigs = indexes.ToDictionary(i => i.Name, i => new IndexInfo { Name = i.Name, Secure = i.Secure })
    };

    [Theory]
    [InlineData("registry.lab:5000", true)]   // listed in insecure-registries
    [InlineData("ghcr.io", false)]            // listed as secure
    [InlineData("127.0.0.1:5000", true)]      // in a default insecure CIDR
    [InlineData("[::1]:5000", true)]
    [InlineData("10.0.0.5:5000", false)]
    [InlineData("localhost:5000", true)]      // resolves into 127.0.0.0/8
    [InlineData("registry.example.com", false)]
    public async Task IsInsecureAsync_FollowsTheDaemonsRules(string registryHost, bool expected)
    {
        var config = DaemonConfig(("registry.lab:5000", false), ("ghcr.io", true), ("docker.io", true));

        Task<IPAddress[]> Resolve(string host) => Task.FromResult(host == "localhost"
            ? new[] { IPAddress.Loopback }
            : new[] { IPAddress.Parse("203.0.113.7") });

        Assert.Equal(expected, await InsecureRegistries.IsInsecureAsync(config, registryHost, Resolve));
    }

    [Fact]
    public async Task IsInsecureAsync_WithoutDaemonSettings_IsSecure() =>
        Assert.False(await InsecureRegistries.IsInsecureAsync(null, "127.0.0.1:5000"));

    [Fact]
    public async Task UpdateCheck_AppliesTheDaemonsInsecureRegistries()
    {
        var state = new SimulatedDockerState
        {
            RegistryConfig = DaemonConfig(("registry.lab:5000", false), ("docker.io", true))
        };

        foreach (var (name, image) in new[] { ("plain", "registry.lab:5000/app:latest"), ("tls", "ghcr.io/org/app:latest"), ("hub", "nginx:latest") })
        {
            state.Containers[$"{name}-id"] = new SimulatedContainer
            {
                Id = $"{name}-id", Name = name, Image = image, ImageId = $"sha256:{name}", Running = true, Hostname = $"{name}-id"
            };
            state.ImageDigests[$"sha256:{name}"] = [$"{image.Split(':')[0]}@sha256:{name}"];
        }

        var registry = new FakeRegistryHelper(new Dictionary<string, string?>());
        var helper = new DockerHelper(NullLogger<DockerHelper>.Instance, new FakeCredentialsHelper(), registry,
            state.CreateClient(), selfHostname: "not-a-container");

        await TestEnvironment(() => helper.CheckForAvailableUpdates());

        Assert.True(registry.InsecureFlags["registry.lab:5000/app:latest"]);
        Assert.False(registry.InsecureFlags["ghcr.io/org/app:latest"]);
        Assert.False(registry.InsecureFlags["nginx:latest"]);
    }

    private static async Task<T> TestEnvironment<T>(Func<Task<T>> action)
    {
        Environment.SetEnvironmentVariable("EXCLUDED_CONTAINERS", "");
        Environment.SetEnvironmentVariable("IMAGE_TAG_OVERRIDES", "");
        return await action();
    }

    private static (CredentialsHelper Helper, ListLogger<CredentialsHelper> Logger, string Path) CredentialsFile(string json)
    {
        var path = System.IO.Path.GetTempFileName();
        File.WriteAllText(path, json);
        var logger = new ListLogger<CredentialsHelper>();
        var helper = new CredentialsHelper(logger);
        typeof(CredentialsHelper).GetField("_credentialsPath", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(helper, path);
        return (helper, logger, path);
    }

    [Theory]
    [InlineData("""{"auths":{"registry.lab:5444":{}},"credsStore":"desktop"}""", "docker-credential-desktop (credsStore")]
    [InlineData("""{"auths":{},"credHelpers":{"registry.lab:5444":"ecr-login"}}""", "docker-credential-ecr-login (credHelpers")]
    [InlineData("""{"auths":{"registry.lab:5444":{"identitytoken":"refresh-token"}}}""", "identity token")]
    public async Task FetchCredentials_UnreadableCredentials_WarnsOnceAndGoesAnonymous(string configJson, string expectedReason)
    {
        var (helper, logger, path) = CredentialsFile(configJson);

        try
        {
            var first = await helper.FetchCredentials("registry.lab:5444/team/app");
            var second = await helper.FetchCredentials("registry.lab:5444/team/other");

            Assert.Null(first.Username);
            Assert.Null(second.Username);
            Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Error);
            var warning = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
            Assert.Contains("registry.lab:5444", warning.Message);
            Assert.Contains(expectedReason, warning.Message);
            Assert.Contains("docker --config <dir> login registry.lab:5444", warning.Message);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task FetchCredentials_CredsStoreWithAnInlineEntry_UsesTheInlineCredentials()
    {
        var (helper, logger, path) = CredentialsFile($$$"""{"auths":{"registry.lab:5444":{"auth":"{{{LabBasic}}}"}},"credsStore":"desktop"}""");

        try
        {
            var credentials = await helper.FetchCredentials("registry.lab:5444/team/app");

            Assert.Equal("lab", credentials.Username);
            Assert.Equal("labpass", credentials.Password);
            Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
