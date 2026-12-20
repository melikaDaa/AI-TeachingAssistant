using System.Net;
using System.Net.Sockets;

namespace AI.TeachingAssistant.Web.Services;

/// <summary>
/// Parses trusted ingress proxy configuration for ForwardedHeaders middleware.
/// KnownProxies accepts comma-separated literal IPs; KnownNetworks accepts CIDR ranges (IP/prefix).
/// </summary>
public static class ForwardedHeadersSetup
{
    public const string ProxiesKey = "ForwardedHeaders:KnownProxies";
    public const string NetworksKey = "ForwardedHeaders:KnownNetworks";

    public static (IReadOnlyList<IPAddress> Proxies, IReadOnlyList<IPNetwork> Networks) Read(IConfiguration configuration) =>
        (ParseProxies(configuration[ProxiesKey]), ParseNetworks(configuration[NetworksKey]));

    public static IReadOnlyList<IPAddress> ParseProxies(string? value)
    {
        var result = new List<IPAddress>();
        if (string.IsNullOrWhiteSpace(value)) return result;

        foreach (var entry in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!IPAddress.TryParse(entry, out var address))
                throw new InvalidOperationException($"Invalid {ProxiesKey} IP address: '{entry}'.");
            result.Add(address);
        }
        return result;
    }

    public static IReadOnlyList<IPNetwork> ParseNetworks(string? value)
    {
        var result = new List<IPNetwork>();
        if (string.IsNullOrWhiteSpace(value)) return result;

        foreach (var entry in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var slash = entry.IndexOf('/');
            if (slash <= 0 || slash == entry.Length - 1 ||
                !IPAddress.TryParse(entry[..slash], out var address) ||
                !int.TryParse(entry[(slash + 1)..], out var prefix))
            {
                throw new InvalidOperationException(
                    $"Invalid {NetworksKey} CIDR entry: '{entry}'. Use IP/prefix format, for example 10.200.0.0/16.");
            }

            var maxPrefix = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
            // Prefix /0 would trust every peer and make the trusted-proxy restriction meaningless.
            if (prefix < 1 || prefix > maxPrefix)
            {
                throw new InvalidOperationException(
                    $"Invalid {NetworksKey} prefix length in '{entry}'. Allowed range is 1-{maxPrefix}.");
            }

            result.Add(new IPNetwork(address, prefix));
        }
        return result;
    }

    /// <summary>
    /// Mirrors ForwardedHeadersMiddleware's peer trust check so diagnostics can tell a trusted
    /// proxy that omitted X-Forwarded-Proto apart from a peer that is not in the allowlist.
    /// IPv4-mapped IPv6 peers are matched against IPv4 allowlist entries.
    /// </summary>
    public static bool IsTrustedPeer(IPAddress? address, IReadOnlyList<IPAddress> proxies, IReadOnlyList<IPNetwork> networks)
    {
        if (address is null) return false;
        if (address.IsIPv4MappedToIPv6 && IsTrustedPeer(address.MapToIPv4(), proxies, networks))
            return true;
        if (proxies.Any(proxy => proxy.Equals(address)))
            return true;
        return networks.Any(network => network.Contains(address));
    }
}
