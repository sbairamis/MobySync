using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Docker.DotNet.Models;

namespace MobySync.Helpers;

public class RegistryHelper(ILogger<RegistryHelper> logger, IHttpClientFactory httpClientFactory)
{
    private const string DockerHubAuthRealm = "https://auth.docker.io/token";
    private const string DockerHubService = "registry.docker.io";

    private static readonly string[] ManifestMediaTypes =
    [
        "application/vnd.docker.distribution.manifest.list.v2+json",
        "application/vnd.docker.distribution.manifest.v2+json",
        "application/vnd.oci.image.index.v1+json",
        "application/vnd.oci.image.manifest.v1+json"
    ];

    // Returns the manifest digest currently published for baseImageName:tag, or throws: a missing digest
    // must never be mistaken for "up to date". Uses credentials if provided; falls back to anonymous on failure.
    public virtual async Task<string> GetManifestDigest(string baseImageName, string tag, AuthConfig credentials)
    {
        var repository = RepositoryReference.Parse(baseImageName);
        var hasCredentials = !string.IsNullOrEmpty(credentials.Username);

        try
        {
            var token = await GetBearerToken(repository, credentials.Username, credentials.Password);
            return await FetchDigest(repository, tag, token);
        }
        catch (Exception ex) when (hasCredentials)
        {
            logger.LogWarning("Credentialed registry check failed for {Image}, retrying anonymously: {Message}",
                baseImageName, ex.Message);
            var token = await GetBearerToken(repository, null, null);
            return await FetchDigest(repository, tag, token);
        }
    }

    private async Task<string?> GetBearerToken(RepositoryReference repository, string? username, string? password)
    {
        string realm, service;

        if (repository.IsDockerHub)
        {
            realm = DockerHubAuthRealm;
            service = DockerHubService;
        }
        else
        {
            (realm, service) = await DiscoverAuthEndpoint(repository.ApiHost);

            if (string.IsNullOrEmpty(realm))
                return null; // Registry requires no auth
        }

        var scope = $"repository:{repository.Path}:pull";
        var tokenUrl = $"{realm}?service={Uri.EscapeDataString(service)}&scope={Uri.EscapeDataString(scope)}";

        var client = httpClientFactory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, tokenUrl);

        if (!string.IsNullOrEmpty(username) && !string.IsNullOrEmpty(password))
        {
            var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", encoded);
        }

        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();

        if (json.TryGetProperty("token", out var tokenProp) && tokenProp.GetString() is { } t)
            return t;

        if (json.TryGetProperty("access_token", out var accessProp) && accessProp.GetString() is { } a)
            return a;

        throw new InvalidOperationException($"No token in auth response from {realm}");
    }

    // Probes /v2/ to discover the Bearer auth realm and service for a registry.
    // Returns empty strings if the registry needs no authentication.
    private async Task<(string realm, string service)> DiscoverAuthEndpoint(string registryHost)
    {
        var client = httpClientFactory.CreateClient();
        using var response = await client.GetAsync($"https://{registryHost}/v2/");

        if (response.StatusCode == HttpStatusCode.OK)
            return (string.Empty, string.Empty);

        if (response.StatusCode != HttpStatusCode.Unauthorized)
            throw new InvalidOperationException(
                $"Unexpected status {(int)response.StatusCode} from {registryHost}/v2/");

        var wwwAuth = response.Headers.WwwAuthenticate.ToString();
        var realm = ExtractHeaderParam(wwwAuth, "realm");
        var service = ExtractHeaderParam(wwwAuth, "service");

        if (string.IsNullOrEmpty(realm))
            throw new InvalidOperationException(
                $"Could not parse Www-Authenticate from {registryHost}: {wwwAuth}");

        return (realm, service);
    }

    private async Task<string> FetchDigest(RepositoryReference repository, string tag, string? token)
    {
        var client = httpClientFactory.CreateClient();
        var registryHost = repository.ApiHost;
        var manifestUrl = $"https://{registryHost}/v2/{repository.Path}/manifests/{tag}";

        using var headRequest = CreateManifestRequest(HttpMethod.Head, manifestUrl, token);
        using var headResponse = await client.SendAsync(headRequest, HttpCompletionOption.ResponseHeadersRead);

        if (headResponse.IsSuccessStatusCode)
        {
            if (TryExtractDigest(headResponse, out var headDigest))
                return headDigest!;

            logger.LogDebug(
                "HEAD manifest response for {Registry}/{Repository}:{Tag} omitted Docker-Content-Digest; falling back to GET",
                registryHost, repository, tag);
        }
        else if (headResponse.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
        {
            logger.LogDebug(
                "HEAD manifest check returned {StatusCode} for {Registry}/{Repository}:{Tag}; falling back to GET",
                (int)headResponse.StatusCode, registryHost, repository, tag);
        }
        else
        {
            headResponse.EnsureSuccessStatusCode();
        }

        using var getRequest = CreateManifestRequest(HttpMethod.Get, manifestUrl, token);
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

    private static HttpRequestMessage CreateManifestRequest(HttpMethod method, string url, string? token)
    {
        var request = new HttpRequestMessage(method, url);

        foreach (var mediaType in ManifestMediaTypes)
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(mediaType));

        if (!string.IsNullOrEmpty(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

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
