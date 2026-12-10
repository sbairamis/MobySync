using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Docker.DotNet.Models;
using Microsoft.Extensions.Logging.Abstractions;
using MobySync.Helpers;

namespace MobySync.Tests;

/// <summary>
/// Image references written with an explicit Docker Hub domain ("docker.io/library/postgres:16", common in
/// upstream compose files) must be checked against Docker Hub's registry API, and a registry response that
/// is not an image manifest must surface as an error instead of being counted as "up to date".
/// </summary>
[Collection("SequentialEnvTests")]
public class DockerHubReferenceTests
{
    private const string HubManifestUrl = "https://registry-1.docker.io/v2/library/postgres/manifests/16";
    private const string HubTokenUrl =
        "https://auth.docker.io/token?service=registry.docker.io&scope=repository%3Alibrary%2Fpostgres%3Apull";

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!.ToString()));
            return Task.FromResult(responder(request));
        }
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Html() =>
        new(HttpStatusCode.OK) { Content = new StringContent("<!DOCTYPE html><html>Docker</html>", Encoding.UTF8, "text/html") };

    private static HttpResponseMessage ManifestWithDigest(string digest)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Headers.TryAddWithoutValidation("Docker-Content-Digest", digest);
        return response;
    }

    /// <summary>
    /// Behaves like the real internet: Docker Hub's registry API answers at registry-1.docker.io, while
    /// https://docker.io/... redirects to the www.docker.com website, which answers 200 with an HTML page.
    /// </summary>
    private static StubHandler DockerHubLikeInternet(string currentDigest) => new(req =>
    {
        var url = req.RequestUri!.ToString();

        if (url.StartsWith("https://auth.docker.io/token", StringComparison.Ordinal))
            return Json("""{"token":"hub-token"}""");

        if (url == HubManifestUrl)
            return ManifestWithDigest(currentDigest);

        if (req.RequestUri.Host is "docker.io" or "index.docker.io")
            return Html();

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    });

    [Theory]
    [InlineData("postgres")]
    [InlineData("library/postgres")]
    [InlineData("docker.io/postgres")]
    [InlineData("docker.io/library/postgres")]
    [InlineData("index.docker.io/library/postgres")]
    public async Task GetManifestDigest_ForEveryDockerHubSpelling_QueriesDockerHubRegistryApi(string baseImageName)
    {
        var handler = DockerHubLikeInternet("sha256:pg-current");
        var registry = new RegistryHelper(NullLogger<RegistryHelper>.Instance, new StubHttpClientFactory(handler));

        var digest = await registry.GetManifestDigest(baseImageName, "16", new AuthConfig());

        Assert.Equal("sha256:pg-current", digest);
        Assert.Equal([(HttpMethod.Get, HubTokenUrl), (HttpMethod.Head, HubManifestUrl)], handler.Requests);
    }

    [Fact]
    public async Task GetManifestDigest_WhenHostAnswersWithNonManifestContent_ThrowsInsteadOfReturningNoDigest()
    {
        // A host that is not a container registry (e.g. a website) answers 200 to everything
        var handler = new StubHandler(_ => Html());
        var registry = new RegistryHelper(NullLogger<RegistryHelper>.Instance, new StubHttpClientFactory(handler));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registry.GetManifestDigest("www.example.com/team/app", "latest", new AuthConfig()));

        Assert.Contains("text/html", ex.Message);
        Assert.Contains("www.example.com", ex.Message);
    }

    [Fact]
    public async Task GetManifestDigest_WhenManifestOmitsDigestHeader_ComputesDigestFromManifestContent()
    {
        var manifestBytes = Encoding.UTF8.GetBytes("""{"schemaVersion":2,"mediaType":"application/vnd.oci.image.index.v1+json","manifests":[]}""");
        var expectedDigest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(manifestBytes));

        var handler = new StubHandler(req =>
        {
            var url = req.RequestUri!.ToString();

            if (url == "https://registry.example.com/v2/")
                return Json("{}");

            if (url == "https://registry.example.com/v2/team/app/manifests/latest")
            {
                var content = new ByteArrayContent(manifestBytes);
                content.Headers.ContentType = new("application/vnd.oci.image.index.v1+json");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var registry = new RegistryHelper(NullLogger<RegistryHelper>.Instance, new StubHttpClientFactory(handler));

        var digest = await registry.GetManifestDigest("registry.example.com/team/app", "latest", new AuthConfig());

        Assert.Equal(expectedDigest, digest);
    }

    [Theory]
    [InlineData("docker.io/library/postgres")]
    [InlineData("docker.io/myorg/app")]
    [InlineData("index.docker.io/myorg/app")]
    public async Task FetchCredentials_ForExplicitDockerHubDomain_UsesDockerHubCredentials(string baseImageName)
    {
        var path = Path.Combine(Path.GetTempPath(), $"mobysync-hub-creds-{Guid.NewGuid():N}.json");
        var hubAuth = Convert.ToBase64String(Encoding.UTF8.GetBytes("hubuser:hubpass"));
        await File.WriteAllTextAsync(path, $$"""{ "auths": { "https://index.docker.io/v1/": { "auth": "{{hubAuth}}" } } }""",
            TestContext.Current.CancellationToken);

        try
        {
            var credentials = new CredentialsHelper(NullLogger<CredentialsHelper>.Instance);
            typeof(CredentialsHelper)
                .GetField("_credentialsPath", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(credentials, path);

            var auth = await credentials.FetchCredentials(baseImageName);

            Assert.Equal("docker.io", auth.ServerAddress);
            Assert.Equal("hubuser", auth.Username);
            Assert.Equal("hubpass", auth.Password);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task CheckForImageUpdates_ContainerWithExplicitDockerIoImage_IsUpdatedWhenNewerDigestExists()
    {
        var state = new SimulatedDockerState();
        state.Containers["pg-id"] = new SimulatedContainer
        {
            Id = "pg-id",
            Name = "db",
            Image = "docker.io/library/postgres:16",
            ImageId = "sha256:pg-old-image",
            Running = true
        };
        state.ImageDigests["sha256:pg-old-image"] = ["postgres@sha256:pg-old"];

        var registry = new RegistryHelper(NullLogger<RegistryHelper>.Instance,
            new StubHttpClientFactory(DockerHubLikeInternet("sha256:pg-new")));

        var summary = await TestEnv.WithCleanUpdateEnv(() => CreateHelper(state, registry).CheckForImageUpdates());

        Assert.Empty(summary.UpToDate);
        Assert.Equal("db", Assert.Single(summary.Successes).ContainerName);
        Assert.Equal([("docker.io/library/postgres", "16")], state.PulledImages);
        Assert.Contains("create:db:docker.io/library/postgres:16", state.OperationLog);
    }

    [Fact]
    public async Task CheckForImageUpdates_WhenRegistryReturnsNonManifestContent_ReportsFailureInsteadOfUpToDate()
    {
        var state = new SimulatedDockerState();
        state.Containers["app-id"] = new SimulatedContainer
        {
            Id = "app-id",
            Name = "app",
            Image = "www.example.com/team/app:latest",
            ImageId = "sha256:app-image",
            Running = true
        };
        state.ImageDigests["sha256:app-image"] = ["www.example.com/team/app@sha256:app-old"];

        var registry = new RegistryHelper(NullLogger<RegistryHelper>.Instance,
            new StubHttpClientFactory(new StubHandler(_ => Html())));

        var summary = await TestEnv.WithCleanUpdateEnv(() => CreateHelper(state, registry).CheckForImageUpdates());

        Assert.Empty(summary.UpToDate);
        var failure = Assert.Single(summary.FailedPulls);
        Assert.Equal("app", failure.ContainerName);
        Assert.Contains("text/html", failure.ErrorMessage);
        Assert.Empty(state.PulledImages);
    }

    private static DockerHelper CreateHelper(SimulatedDockerState state, RegistryHelper registry) =>
        new(
            NullLogger<DockerHelper>.Instance,
            new FakeCredentialsHelper(),
            registry,
            state.CreateClient(),
            stabilityWindow: TimeSpan.FromMilliseconds(5),
            selfHostname: "not-a-container-id",
            healthCheckTimeout: TimeSpan.FromSeconds(1),
            pollInterval: TimeSpan.FromMilliseconds(2));
}
