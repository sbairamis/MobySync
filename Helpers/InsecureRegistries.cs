using System.Net;
using System.Net.Sockets;
using Docker.DotNet.Models;

namespace MobySync.Helpers;

/// <summary>
/// Whether the Docker daemon treats a registry as insecure (its "insecure-registries" setting), in which case it
/// contacts it over HTTPS without checking the certificate, then over plain HTTP. MobySync applies the daemon's
/// decision to its own registry checks, so it reaches exactly the registries the daemon can pull from.
/// </summary>
public static class InsecureRegistries
{
    /// <summary>
    /// Docker's rule: a registry listed by name decides by itself; otherwise the registry is insecure when its
    /// host is an address in one of the insecure CIDRs (127.0.0.0/8 and ::1/128 by default).
    /// </summary>
    public static async Task<bool> IsInsecureAsync(ServiceConfig? daemonRegistryConfig, string registryHost,
        Func<string, Task<IPAddress[]>>? resolve = null)
    {
        if (daemonRegistryConfig is null)
            return false;

        if (daemonRegistryConfig.IndexConfigs?.TryGetValue(registryHost, out var index) == true && index is not null)
            return !index.Secure;

        var networks = (daemonRegistryConfig.InsecureRegistryCIDRs ?? [])
            .Select(cidr => IPNetwork.TryParse(cidr, out var network) ? network : (IPNetwork?)null)
            .OfType<IPNetwork>()
            .ToList();

        if (networks.Count == 0)
            return false;

        var host = HostWithoutPort(registryHost);
        IPAddress[] addresses;

        if (IPAddress.TryParse(host, out var literal))
        {
            addresses = [literal];
        }
        else
        {
            try
            {
                addresses = await (resolve ?? Dns.GetHostAddressesAsync)(host);
            }
            catch (SocketException)
            {
                return false;
            }
        }

        return addresses.Any(address => networks.Any(network => network.Contains(address)));
    }

    // "host:5000" → "host", "[::1]:5000" → "::1", "host" → "host"
    private static string HostWithoutPort(string registryHost)
    {
        if (registryHost.StartsWith('['))
        {
            var end = registryHost.IndexOf(']');
            return end > 0 ? registryHost[1..end] : registryHost;
        }

        var colon = registryHost.IndexOf(':');
        return colon >= 0 && colon == registryHost.LastIndexOf(':') ? registryHost[..colon] : registryHost;
    }
}
