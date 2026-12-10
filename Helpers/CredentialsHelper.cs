using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using MobySync.Models;
using Docker.DotNet.Models;

namespace MobySync.Helpers;

public class CredentialsHelper(ILogger<CredentialsHelper> logger)
{
    private readonly string _credentialsPath = Path.Combine("/app", "creds", "config.json");

    // Registries already warned about, so an unusable entry is reported once rather than on every check
    private readonly ConcurrentDictionary<string, bool> _warnedRegistries = new(StringComparer.OrdinalIgnoreCase);

    // Docker Hub credentials can be stored under several keys depending on which tool wrote config.json.
    private static readonly string[] DockerHubKeys =
    [
        "https://index.docker.io/v1/", // Docker Desktop / docker login default
        "registry-1.docker.io",        // Podman, some CI toolchains
        "docker.io"                     // older Docker CLI versions
    ];

    public virtual async Task<AuthConfig> FetchCredentials(string baseImageName)
    {
        var parts = baseImageName.Split('/');

        string registryServerAddress;
        string[] lookupKeys;

        if (parts.Length > 1 && (parts[0].Contains('.') || parts[0].Contains(':')))
        {
            registryServerAddress = parts[0];
            lookupKeys = [registryServerAddress];
        }
        else
        {
            registryServerAddress = "docker.io";
            lookupKeys = DockerHubKeys;
        }

        if (!File.Exists(_credentialsPath))
        {
            logger.LogDebug("No credentials file found at {Path} — pulling {Image} anonymously", _credentialsPath, baseImageName);
            return new AuthConfig();
        }

        return await ParseCredentialsFile(registryServerAddress, lookupKeys, baseImageName);
    }

    private async Task<AuthConfig> ParseCredentialsFile(string registryServerAddress, string[] lookupKeys, string baseImageName)
    {
        try
        {
            var jsonString = await File.ReadAllTextAsync(_credentialsPath);

            var config = JsonSerializer.Deserialize<RegistryCredentials>(jsonString,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

            if (config?.Auths != null)
            {
                foreach (var key in lookupKeys)
                {
                    if (!config.Auths.TryGetValue(key, out var authEntry) || string.IsNullOrEmpty(authEntry.Auth))
                        continue;

                    var decodedAuthBytes = Convert.FromBase64String(authEntry.Auth);
                    var decodedAuthString = Encoding.UTF8.GetString(decodedAuthBytes);
                    var splitIndex = decodedAuthString.IndexOf(':');

                    if (splitIndex <= 0)
                        continue;

                    logger.LogDebug("Found credentials for {Registry} (key: {Key})", registryServerAddress, key);

                    return new AuthConfig
                    {
                        ServerAddress = registryServerAddress,
                        Username = decodedAuthString.Substring(0, splitIndex),
                        Password = decodedAuthString.Substring(splitIndex + 1)
                    };
                }
            }

            if (config is not null && DescribeUnreadableCredentials(config, lookupKeys) is { } reason)
            {
                if (_warnedRegistries.TryAdd(registryServerAddress, true))
                {
                    logger.LogWarning(
                        "Credentials for {Registry} {Reason}, which MobySync cannot use: checking and pulling {Image} anonymously. " +
                        "To use them, log in with a configuration that keeps them in the file (docker --config <dir> login {Registry}) " +
                        "and mount <dir>/config.json instead",
                        registryServerAddress, reason, baseImageName, registryServerAddress);
                }
                else
                {
                    logger.LogDebug("Credentials for {Registry} {Reason} — pulling {Image} anonymously", registryServerAddress, reason, baseImageName);
                }

                return new AuthConfig();
            }

            logger.LogDebug("No credentials found for {Registry} — pulling {Image} anonymously", registryServerAddress, baseImageName);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to read credentials file — pulling {Image} anonymously", baseImageName);
        }

        return new AuthConfig();
    }

    // Why config.json has credentials for this registry that are not in it: they are kept by a credential helper
    // (credHelpers for this registry, or credsStore for every registry) or stored as an identity token.
    // Null when config.json has no credentials for the registry at all.
    private static string? DescribeUnreadableCredentials(RegistryCredentials config, string[] lookupKeys)
    {
        foreach (var key in lookupKeys)
        {
            if (config.CredHelpers?.TryGetValue(key, out var helper) == true && !string.IsNullOrWhiteSpace(helper))
                return $"are kept by the credential helper docker-credential-{helper} (credHelpers in config.json)";
        }

        foreach (var key in lookupKeys)
        {
            if (config.Auths?.TryGetValue(key, out var entry) != true || !string.IsNullOrEmpty(entry.Auth))
                continue;

            if (!string.IsNullOrEmpty(entry.IdentityToken))
                return "are an identity token (identitytoken in config.json)";

            if (!string.IsNullOrWhiteSpace(config.CredsStore))
                return $"are kept by the credential helper docker-credential-{config.CredsStore} (credsStore in config.json)";

            return "have no \"auth\" value in config.json";
        }

        return null;
    }
}
