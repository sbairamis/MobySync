using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Docker.DotNet.Models;
using MobySync.Extensions;
using Polly.Timeout;

namespace MobySync.Helpers;

public class RegistryHelper(ILogger<RegistryHelper> logger, IHttpClientFactory httpClientFactory)
{
    /// <summary>
    /// Named HttpClient that accepts any TLS certificate. It is used only for registries the Docker daemon is
    /// configured to treat as insecure, which Docker itself contacts over HTTPS without checking the certificate,
    /// then over plain HTTP.
    /// </summary>
    public const string InsecureClientName = "insecure-registry";

    private const string DockerHubAuthRealm = "https://auth.docker.io/token";
    private const string DockerHubService = "registry.docker.io";

    private static readonly string[] ManifestMediaTypes =
    [
        "application/vnd.docker.distribution.manifest.list.v2+json",
        "application/vnd.docker.distribution.manifest.v2+json",
        "application/vnd.oci.image.index.v1+json",
        "application/vnd.oci.image.manifest.v1+json"
    ];

    // How a registry wants to be authenticated, from its /v2/ answer: null when it needs nothing
    private sealed record AuthChallenge(string Scheme, string Realm = "", string Service = "")
    {
        public bool IsBasic => Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase);
    }

    // Where and how to reach a registry: its base address (https, or http for an insecure one) and the client to use
    private sealed record RegistryEndpoint(string Host, Uri BaseUri, HttpClient Client, AuthChallenge? Challenge);

    // Returns the manifest digest currently published for baseImageName:tag, or throws: a missing digest
    // must never be mistaken for "up to date". Uses credentials if provided; falls back to anonymous on failure.
    // insecureRegistry: the Docker daemon treats this registry as insecure, so it may be reached like Docker does
    // (HTTPS without certificate checks, then plain HTTP); never set it for a registry the daemon treats as secure.
    public virtual async Task<string> GetManifestDigest(string baseImageName, string tag, AuthConfig credentials,
        bool insecureRegistry = false)
    {
        var repository = RepositoryReference.Parse(baseImageName);
        var hasCredentials = !string.IsNullOrEmpty(credentials.Username);
        var endpoint = await ConnectAsync(repository, insecureRegistry);

        try
        {
            var authorization = await AuthorizeAsync(endpoint, repository, credentials.Username, credentials.Password);
            return await FetchDigest(endpoint, repository, tag, authorization);
        }
        // A Basic-auth registry rejecting the credentials would reject anonymous requests too: that first error is the useful one.
        // Only fall back on actual credential rejections so exhausted transient outages (e.g., 503/timeout) aren't retried anonymously or misreported as auth errors.
        catch (Exception ex) when (hasCredentials && endpoint.Challenge?.IsBasic != true && IsCredentialRejection(ex))
        {
            logger.LogWarning("Credentialed registry check failed for {Image}, retrying anonymously: {Message}",
                baseImageName, ex.Message);
            var authorization = await AuthorizeAsync(endpoint, repository, null, null);
            return await FetchDigest(endpoint, repository, tag, authorization);
        }
    }

    private static bool IsCredentialRejection(Exception ex) =>
        ex is HttpRequestException
        {
            StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.BadRequest
        }
        || (ex is InvalidOperationException && ex.Message.StartsWith("No token in auth response", StringComparison.Ordinal));

    private async Task<RegistryEndpoint> ConnectAsync(RepositoryReference repository, bool insecureRegistry)
    {
        var registryHost = repository.ApiHost;

        if (repository.IsDockerHub)
        {
            return new RegistryEndpoint(registryHost, new Uri($"https://{registryHost}"), httpClientFactory.CreateClient(),
                new AuthChallenge("Bearer", DockerHubAuthRealm, DockerHubService));
        }

        if (!insecureRegistry)
            return await ProbeAsync(registryHost, new Uri($"https://{registryHost}"), httpClientFactory.CreateClient());

        var client = httpClientFactory.CreateClient(InsecureClientName);

        try
        {
            return await ProbeAsync(registryHost, new Uri($"https://{registryHost}"), client, skipConnectionRetry: true);
        }
        catch (Exception ex) when (ex is HttpRequestException { StatusCode: null } or TimeoutRejectedException)
        {
            // No HTTPS answer at all (e.g. a TLS handshake or timeout against a plain-HTTP server): same fallback as Docker's
            logger.LogDebug("HTTPS to insecure registry {Registry} failed ({Message}); using plain HTTP", registryHost, ex.Message);
            return await ProbeAsync(registryHost, new Uri($"http://{registryHost}"), client);
        }
    }

    // Probes /v2/ to discover how the registry authenticates: not at all, with a Bearer token from a realm, or Basic
    private static async Task<RegistryEndpoint> ProbeAsync(string registryHost, Uri baseUri, HttpClient client,
        bool skipConnectionRetry = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUri, "/v2/"));

        if (skipConnectionRetry)
            request.Options.Set(HttpResilienceExtensions.SkipConnectionRetryKey, true);

        using var response = await client.SendAsync(request);

        if (response.StatusCode == HttpStatusCode.OK)
            return new RegistryEndpoint(registryHost, baseUri, client, null);

        if (response.StatusCode != HttpStatusCode.Unauthorized)
            throw new InvalidOperationException(
                $"Unexpected status {(int)response.StatusCode} from {registryHost}/v2/");

        var challenges = response.Headers.WwwAuthenticate;
        var bearer = challenges.FirstOrDefault(c => c.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase));

        if (bearer is not null)
        {
            var realm = ExtractHeaderParam(bearer.Parameter ?? string.Empty, "realm");

            if (!Uri.TryCreate(realm, UriKind.Absolute, out _))
                throw new InvalidOperationException(
                    $"Could not parse Www-Authenticate from {registryHost}: {challenges}");

            return new RegistryEndpoint(registryHost, baseUri, client,
                new AuthChallenge("Bearer", realm, ExtractHeaderParam(bearer.Parameter ?? string.Empty, "service")));
        }

        // Self-hosted registries with an htpasswd file: credentials go with every request, there is no token service
        if (challenges.Any(c => c.Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase)))
            return new RegistryEndpoint(registryHost, baseUri, client, new AuthChallenge("Basic"));

        throw new InvalidOperationException(
            $"Unsupported Www-Authenticate from {registryHost}: {challenges}");
    }

    private async Task<AuthenticationHeaderValue?> AuthorizeAsync(RegistryEndpoint endpoint, RepositoryReference repository,
        string? username, string? password)
    {
        if (endpoint.Challenge is null)
            return null; // Registry requires no auth

        if (endpoint.Challenge.IsBasic)
        {
            // Worded without "authentication"/"unauthorized" so it isn't reported as expired credentials
            if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
                throw new InvalidOperationException(
                    $"{endpoint.Host} requires a username and password (HTTP Basic) and none were found in config.json for it");

            return BasicCredentials(username, password);
        }

        var token = await GetBearerToken(endpoint, repository, username, password);
        return token is null ? null : new AuthenticationHeaderValue("Bearer", token);
    }

    private static AuthenticationHeaderValue BasicCredentials(string username, string password) =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")));

    private async Task<string?> GetBearerToken(RegistryEndpoint endpoint, RepositoryReference repository,
        string? username, string? password)
    {
        var (_, realm, service) = endpoint.Challenge!;
        var scope = $"repository:{repository.Path}:pull";
        var tokenUrl = $"{realm}?service={Uri.EscapeDataString(service)}&scope={Uri.EscapeDataString(scope)}";

        using var request = new HttpRequestMessage(HttpMethod.Get, tokenUrl);

        if (!string.IsNullOrEmpty(username) && !string.IsNullOrEmpty(password))
            request.Headers.Authorization = BasicCredentials(username, password);

        using var response = await endpoint.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();

        if (json.TryGetProperty("token", out var tokenProp) && tokenProp.GetString() is { } t)
            return t;

        if (json.TryGetProperty("access_token", out var accessProp) && accessProp.GetString() is { } a)
            return a;

        throw new InvalidOperationException($"No token in auth response from {realm}");
    }

    private async Task<string> FetchDigest(RegistryEndpoint endpoint, RepositoryReference repository, string tag,
        AuthenticationHeaderValue? authorization)
    {
        var client = endpoint.Client;
        var registryHost = endpoint.Host;
        var manifestUrl = new Uri(endpoint.BaseUri, $"/v2/{repository.Path}/manifests/{tag}");

        using var headRequest = CreateManifestRequest(HttpMethod.Head, manifestUrl, authorization);
        using var headResponse = await client.SendAsync(headRequest, HttpCompletionOption.ResponseHeadersRead);

        if (headResponse.IsSuccessStatusCode)
        {
            if (TryExtractDigest(headResponse, out var headDigest))
                return headDigest!;

            logger.LogDebug(
                "HEAD manifest response for {Registry}/{Repository}:{Tag} omitted Docker-Content-Digest; falling back to GET",
                registryHost, repository.Path, tag);
        }
        else if (headResponse.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
        {
            logger.LogDebug(
                "HEAD manifest check returned {StatusCode} for {Registry}/{Repository}:{Tag}; falling back to GET",
                (int)headResponse.StatusCode, registryHost, repository.Path, tag);
        }
        else
        {
            headResponse.EnsureSuccessStatusCode();
        }

        using var getRequest = CreateManifestRequest(HttpMethod.Get, manifestUrl, authorization);
        using var getResponse = await client.SendAsync(getRequest, HttpCompletionOption.ResponseHeadersRead);
        getResponse.EnsureSuccessStatusCode();

        if (TryExtractDigest(getResponse, out var getDigest))
            return getDigest!;

        // Without a digest header the body must be a manifest, otherwise this host is not a registry
        // (e.g. a website answering 200 with an HTML page)
        var mediaType = getResponse.Content.Headers.ContentType?.MediaType;
        if (mediaType is null || !ManifestMediaTypes.Contains(mediaType, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"{registryHost} did not return an image manifest for {repository.Path}:{tag} " +
                $"(Content-Type: {mediaType ?? "none"}); it may not be a container registry");
        }

        // The digest header is optional; a manifest's digest is by definition the SHA-256 of its bytes
        var manifestBytes = await getResponse.Content.ReadAsByteArrayAsync();
        return $"sha256:{Convert.ToHexStringLower(SHA256.HashData(manifestBytes))}";
    }

    private static HttpRequestMessage CreateManifestRequest(HttpMethod method, Uri url, AuthenticationHeaderValue? authorization)
    {
        var request = new HttpRequestMessage(method, url);

        foreach (var mediaType in ManifestMediaTypes)
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(mediaType));

        request.Headers.Authorization = authorization;

        return request;
    }

    private static bool TryExtractDigest(HttpResponseMessage response, out string? digest)
    {
        digest = response.Headers.TryGetValues("Docker-Content-Digest", out var values)
            ? values.FirstOrDefault()
            : null;

        return !string.IsNullOrWhiteSpace(digest);
    }

    private static string ExtractHeaderParam(string header, string param)
    {
        var key = $"{param}=\"";
        var start = header.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return string.Empty;
        start += key.Length;
        var end = header.IndexOf('"', start);
        return end < 0 ? string.Empty : header[start..end];
    }
}
