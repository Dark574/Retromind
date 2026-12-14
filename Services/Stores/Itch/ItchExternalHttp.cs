using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Retromind.Services.Stores.Itch;

internal static class ItchExternalHttp
{
    private static readonly IPNetwork[] SpecialIpv4 =
    [
        IPNetwork.Parse("0.0.0.0/8"), IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("100.64.0.0/10"),
        IPNetwork.Parse("127.0.0.0/8"), IPNetwork.Parse("169.254.0.0/16"), IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.0.0.0/24"), IPNetwork.Parse("192.0.2.0/24"), IPNetwork.Parse("192.88.99.0/24"),
        IPNetwork.Parse("192.168.0.0/16"), IPNetwork.Parse("198.18.0.0/15"), IPNetwork.Parse("198.51.100.0/24"),
        IPNetwork.Parse("203.0.113.0/24"), IPNetwork.Parse("224.0.0.0/3")
    ];
    private static readonly IPNetwork GlobalIpv6 = IPNetwork.Parse("2000::/3");
    private static readonly IPNetwork[] SpecialIpv6 =
    [
        IPNetwork.Parse("2001::/23"), IPNetwork.Parse("2001:db8::/32"), IPNetwork.Parse("2002::/16"),
        IPNetwork.Parse("3fff::/20")
    ];

    internal static HttpClient CreateClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        Credentials = null,
        AutomaticDecompression = DecompressionMethods.None,
        MaxResponseDrainSize = 0,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        ConnectCallback = ConnectPublicAsync
    }) { Timeout = TimeSpan.FromSeconds(45) };

    internal static bool RequiresBrowser(string? host)
    {
        var domain = host?.TrimEnd('.');
        return IsDomain(domain, "mega.nz") || IsDomain(domain, "mega.co.nz") ||
               IsDomain(domain, "mega.io") || IsDomain(domain, "workupload.com");
    }

    internal static void RequirePublicHttps(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || uri.Port <= 0 || uri.UserInfo.Length != 0)
            throw new ItchException(ItchFailure.ExternalUnsafeAddress);
        if (RequiresBrowser(uri.IdnHost))
            throw new ItchException(ItchFailure.ExternalBrowserRequired);
        if (uri.Fragment.Length != 0)
            throw new ItchException(ItchFailure.ExternalUnsafeAddress);
        RequirePublicHost(uri.IdnHost);
    }

    private static void RequirePublicHost(string host)
    {
        if (IPAddress.TryParse(host.Trim('[', ']'), out var literal))
        {
            if (!IsPublicAddress(literal))
                throw new ItchException(ItchFailure.ExternalUnsafeAddress);
            return;
        }
        var domain = host.TrimEnd('.');
        if (Uri.CheckHostName(domain) != UriHostNameType.Dns || !domain.Contains('.') ||
            IsDomain(domain, "localhost") || IsDomain(domain, "local") || IsDomain(domain, "internal") ||
            IsDomain(domain, "home.arpa"))
            throw new ItchException(ItchFailure.ExternalUnsafeAddress);
    }

    private static bool IsDomain(string? host, string domain) => string.Equals(host, domain, StringComparison.OrdinalIgnoreCase) ||
        host?.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase) == true;

    internal static bool IsPublicAddress(IPAddress address)
    {
        address = Normalize(address);
        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork => !SpecialIpv4.Any(network => network.Contains(address)),
            AddressFamily.InterNetworkV6 => address.ScopeId == 0 && GlobalIpv6.Contains(address) &&
                                            !SpecialIpv6.Any(network => network.Contains(address)),
            _ => false
        };
    }

    private static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    internal static void RequirePublicAddresses(IPAddress[] addresses, (IPAddress Address, int PrefixLength)[] localNetworks)
    {
        if (addresses.Length == 0 || addresses.Any(address => !IsPublicAddress(address) ||
                localNetworks.Any(network => IsOnLocalNetwork(Normalize(address), network.Address, network.PrefixLength))))
            throw new ItchException(ItchFailure.ExternalUnsafeAddress);
    }

    private static bool IsOnLocalNetwork(IPAddress address, IPAddress local, int prefixLength)
    {
        if (local.IsIPv4MappedToIPv6)
            prefixLength = Math.Max(0, prefixLength - 96);
        local = Normalize(local);
        if (local.AddressFamily != address.AddressFamily)
            return false;
        if (local.Equals(address))
            return true;
        var targetBytes = address.GetAddressBytes();
        var localBytes = local.GetAddressBytes();
        if (prefixLength <= 0 || prefixLength > targetBytes.Length * 8)
            return false;
        var fullBytes = prefixLength / 8;
        var remaining = prefixLength % 8;
        return targetBytes.AsSpan(0, fullBytes).SequenceEqual(localBytes.AsSpan(0, fullBytes)) &&
               (remaining == 0 || targetBytes[fullBytes] >> (8 - remaining) == localBytes[fullBytes] >> (8 - remaining));
    }

    private static async ValueTask<Stream> ConnectPublicAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var destination = context.DnsEndPoint;
        RequirePublicHost(destination.Host);
        var addresses = IPAddress.TryParse(destination.Host.Trim('[', ']'), out var address)
            ? [address] : await Dns.GetHostAddressesAsync(destination.Host, ct).ConfigureAwait(false);
        var local = NetworkInterface.GetAllNetworkInterfaces().SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
            .Select(entry => (entry.Address, entry.PrefixLength)).ToArray();
        RequirePublicAddresses(addresses, local);

        // Connect to a checked DNS answer without a second lookup. HttpClient still verifies TLS for the original host.
        foreach (var resolved in addresses.Select(Normalize).Distinct())
        {
            var socket = new Socket(resolved.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(resolved, destination.Port), ct).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException)
            {
                socket.Dispose();
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        throw new ItchException(ItchFailure.Offline);
    }
}
