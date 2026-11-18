using System.Net;
using System.Net.Sockets;

namespace AI.TeachingAssistant.Infrastructure.Ai;

public interface IImageDnsResolver
{
    Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken);
}

public interface IImageSocketConnector
{
    ValueTask<Stream> ConnectAsync(IPAddress address, int port, CancellationToken cancellationToken);
}

public sealed class SystemImageDnsResolver : IImageDnsResolver
{
    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) =>
        Dns.GetHostAddressesAsync(host, cancellationToken);
}

public sealed class SystemImageSocketConnector : IImageSocketConnector
{
    public async ValueTask<Stream> ConnectAsync(IPAddress address, int port, CancellationToken cancellationToken)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

/// <summary>HTTPS-origin restriction and direct connection to a vetted DNS answer.</summary>
public sealed class SecureImageDownloadPolicy
{
    private readonly IImageDnsResolver _resolver;
    private readonly IImageSocketConnector _connector;

    public SecureImageDownloadPolicy(IImageDnsResolver resolver, IImageSocketConnector connector)
    {
        _resolver = resolver;
        _connector = connector;
    }

    public static bool IsAllowed(Uri target, string configuredOrigin)
    {
        if (!target.IsAbsoluteUri || target.Scheme != Uri.UriSchemeHttps || target.UserInfo.Length != 0 || target.Port != 443 || IPAddress.TryParse(target.Host, out _) ||
            !Uri.TryCreate(configuredOrigin, UriKind.Absolute, out var allowed) || allowed.Scheme != Uri.UriSchemeHttps || allowed.Port != 443 || allowed.UserInfo.Length != 0)
            return false;
        return string.Equals(target.IdnHost, allowed.IdnHost, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(target.GetLeftPart(UriPartial.Authority), allowed.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);
    }

    public async ValueTask<Stream> ConnectAsync(string host, int port, CancellationToken cancellationToken)
    {
        if (port != 443 || IPAddress.TryParse(host, out _))
            throw new HttpRequestException("Only DNS hostnames on HTTPS port 443 are permitted.");

        var addresses = await _resolver.ResolveAsync(host, cancellationToken);
        if (addresses.Length == 0 || addresses.Any(address => !IsGlobalUnicast(address)))
            throw new HttpRequestException("Destination address is not globally routable.");

        Exception? last = null;
        foreach (var address in addresses)
        {
            try
            {
                // The socket is pinned to this validated answer. HttpClient retains its original
                // request hostname for TLS certificate validation and SNI on the returned stream.
                return await _connector.ConnectAsync(address, port, cancellationToken);
            }
            catch (OperationCanceledException) { throw; }
            catch (SocketException ex) { last = ex; }
        }
        throw new HttpRequestException("Could not connect to a validated destination.", last);
    }

    public static SocketsHttpHandler CreateHandler(SecureImageDownloadPolicy policy) => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        ConnectCallback = (context, ct) => policy.ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, ct),
    };

    // Deliberately conservative global-unicast ranges. This rejects special-purpose,
    // documentation, benchmarking, transition, local, multicast and reserved ranges.
    public static bool IsGlobalUnicast(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return !(b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224 ||
                (b[0] == 100 && (b[1] & 0xc0) == 64) ||
                (b[0] == 169 && b[1] == 254) ||
                (b[0] == 172 && (b[1] & 0xf0) == 16) ||
                (b[0] == 192 && b[1] == 0) ||
                (b[0] == 192 && b[1] == 88 && b[2] == 99) ||
                (b[0] == 192 && b[1] == 168) ||
                (b[0] == 198 && (b[1] == 18 || b[1] == 19)) ||
                (b[0] == 198 && b[1] == 51 && b[2] == 100) ||
                (b[0] == 203 && b[1] == 0 && b[2] == 113) ||
                b[0] == 240);
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6) return false;
        var bytes = address.GetAddressBytes();
        // Permit global unicast 2000::/3 only, and exclude special-purpose allocations,
        // documentation, benchmarking, transition and 6to4/Teredo ranges.
        if ((bytes[0] & 0xe0) != 0x20) return false;
        if (bytes[0] == 0x20 && (bytes[1] == 0x01 && bytes[2] == 0x0d && bytes[3] == 0xb8)) return false; // 2001:db8::/32
        if (bytes[0] == 0x20 && bytes[1] == 0x01 && (bytes[2] == 0x00 || bytes[2] == 0x02)) return false; // special/benchmark/transition
        if (bytes[0] == 0x20 && bytes[1] == 0x02) return false; // 6to4
        if (bytes[0] == 0x3f && (bytes[1] & 0xf0) == 0xc0) return false; // documentation 3fff::/20
        return true;
    }
}
