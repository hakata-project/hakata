using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Infrastructure;

namespace Hakata.Services;

/// <summary>The guard around fetching a file link a provider hands back: the socket connects only to
/// a public address that was judged before the connect, so a rebinding DNS answer or a hostile
/// response cannot turn the fetch into a probe of this machine or the local network.</summary>
internal static class LinkGuard
{
    /// <summary>
    /// The client a provider-handed file link is fetched with. No credentials, no redirects, and the
    /// socket connects to the exact address that was validated, so a DNS answer that changes between
    /// the check and the connect cannot slip through.
    /// </summary>
    internal static readonly HttpClient LinkHttp = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        ConnectCallback = LinkConnectAsync,
    });

    static async ValueTask<Stream> LinkConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        // resolve once here and judge exactly the addresses returned; the socket then uses them
        var addresses = await Dns.GetHostAddressesAsync(host, ct);
        Exception? last = null;
        var hadPublic = false;
        foreach (var address in addresses)
        {
            var mapped = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
            if (!IsPublicAddress(mapped)) continue;
            hadPublic = true;
            var socket = new Socket(mapped.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(mapped, context.DnsEndPoint.Port), ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { socket.Dispose(); throw; }
            catch (Exception e) { last = e; socket.Dispose(); }
        }
        if (!hadPublic)
            throw new HttpRequestException(Loc.T("Errors_LinkLocalOrPrivateHost", host));
        throw last ?? new HttpRequestException(Loc.T("Errors_LinkConnectFailed", host));
    }

    /// <summary>
    /// A link a provider hands back for its own file. Fetched only when it points at a public host, so a
    /// hostile response cannot make the app probe this machine or the local network.
    /// </summary>
    public static bool IsFetchableLink(string link, out Uri uri, bool requireHttps = false)
    {
        uri = null!;
        if (!Uri.TryCreate(link, UriKind.Absolute, out var parsed)) return false;
        if (requireHttps
            ? !string.Equals(parsed.Scheme, "https", StringComparison.OrdinalIgnoreCase)
            : parsed.Scheme is not ("http" or "https"))
            return false;
        if (!string.IsNullOrEmpty(parsed.UserInfo)) return false;
        if (IsLocalTarget(parsed)) return false;
        uri = parsed;
        return true;
    }

    /// <summary>Dispatches an external URL to the OS handler, but only after the same scheme and
    /// host validation a provider-handed link gets: a string taken from a remote response must
    /// never reach the shell unvalidated.</summary>
    public static bool OpenExternal(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !IsFetchableLink(url, out var parsed)) return false;
        try
        {
            Process.Start(new ProcessStartInfo(parsed.AbsoluteUri) { UseShellExecute = true });
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static bool IsLocalTarget(Uri uri)
    {
        var host = uri.Host.TrimEnd('.');
        if (host.Length == 0 ||
            host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
            return true;
        // Uri.Host keeps the brackets on an IPv6 literal; the parser wants them gone
        if (!IPAddress.TryParse(host.Trim('[', ']'), out var ip)) return false;
        return !IsPublicAddress(ip);
    }

    internal static bool HasCredentials(HttpRequestMessage request) =>
        request.Headers.Authorization is not null
        || request.Headers.Contains("Authorization")
        || request.Headers.Contains("X-Api-Key")
        || request.Headers.Contains("Api-Key")
        || request.Headers.Contains("Cookie")
        || request.Headers.Contains("X-Auth-Token");

    /// <summary>The gate on a client that carries credentials: a request with credential
    /// headers may only be sent to an https URL whose host resolves exclusively to
    /// public addresses. Judged on exactly the addresses the connect will use, so a DNS answer that
    /// changes between the check and the connect cannot slip a credential through. A headerless
    /// request (no key configured) is always allowed, so keyless local servers stay reachable.</summary>
    internal static bool MaySendCredentials(HttpRequestMessage request, IPAddress[] resolved)
    {
        if (!HasCredentials(request)) return true;
        return IsValidCredentialDestination(request.RequestUri, resolved);
    }

    internal static bool IsValidCredentialDestination(Uri? uri, IPAddress[] resolved)
    {
        if (uri is null || !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)) return false;
        if (resolved.Length == 0) return false;
        foreach (var address in resolved)
        {
            if (!IsPublicAddress(address)) return false;
        }
        return true;
    }

    /// <summary>Credential gate when connecting through a configured proxy: the socket connects to
    /// the proxy itself (which may be localhost or LAN), so the target URI is checked for https and
    /// non-local literal targets instead of checking the proxy's IP address.</summary>
    internal static bool MaySendCredentialsThroughProxy(HttpRequestMessage request)
    {
        if (!HasCredentials(request)) return true;
        return IsValidCredentialProxyDestination(request.RequestUri);
    }

    internal static bool IsValidCredentialProxyDestination(Uri? uri)
    {
        if (uri is null) return false;
        if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)) return false;
        return !IsLocalTarget(uri);
    }

    /// <summary>True when the address is safe to connect to: not loopback, link-local, site-local,
    /// unique-local, private, CGNAT, multicast, reserved or unspecified. IPv4-mapped IPv6 is judged
    /// as its IPv4, and so are the transition prefixes that embed an IPv4 target (NAT64, 6to4,
    /// Teredo, IPv4-compatible), so an embedded 127.0.0.1 cannot hide behind a public-looking v6.</summary>
    internal static bool IsPublicAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal) return false;
        if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return false;
        var b = ip.GetAddressBytes();
        return ip.AddressFamily switch
        {
            AddressFamily.InterNetwork => PublicV4(b),
            AddressFamily.InterNetworkV6 => PublicV6(b),
            _ => false,
        };
    }

    static bool PublicV4(byte[] b) =>
        b[0] is not (0 or 10 or 127)
        && !(b[0] == 100 && b[1] is >= 64 and <= 127)             // CGNAT 100.64.0.0/10
        && b[0] < 224                                              // multicast 224.0.0.0/4, reserved 240.0.0.0/4
        && !(b[0] == 172 && b[1] is >= 16 and <= 31)
        && !(b[0] == 192 && b[1] == 168)
        && !(b[0] == 192 && b[1] == 0 && b[2] == 0)                // 192.0.0.0/24 IETF protocol assignments
        && !(b[0] == 169 && b[1] == 254)                           // link-local
        && !(b[0] == 198 && b[1] is 18 or 19);                     // 198.18.0.0/15 benchmarking

    static bool PublicV6(byte[] b)
    {
        if ((b[0] & 0xfe) == 0xfc) return false;                   // unique local fc00::/7
        if (b[0] == 0xff) return false;                            // multicast ff00::/8
        if (b[0] == 0x01 && b[1] == 0x00 && IsZero(b, 2, 6))       // discard-only 100::/64
            return false;
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8) // documentation 2001:db8::/32
            return false;
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x02 && b[4] == 0x00 && b[5] == 0x00) // benchmarking 2001:2::/48
            return false;
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && ((b[3] & 0xf0) == 0x10 || (b[3] & 0xf0) == 0x20)) // ORCHID / ORCHIDv2 2001:10::/28, 2001:20::/28
            return false;
        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b && b[4] == 0x00 && b[5] == 0x01) // local-use NAT64 64:ff9b:1::/48
            return false;
        // prefixes whose low bits carry an IPv4 destination: judge that destination, not the wrapper
        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b && IsZero(b, 4, 8))   // NAT64 64:ff9b::/96
            return PublicV4(b[12..]);
        if (IsZero(b, 0, 8) && b[8] == 0xff && b[9] == 0xff && b[10] == 0 && b[11] == 0)      // SIIT ::ffff:0:0:0/96
            return PublicV4(b[12..]);
        if (b[0] == 0x20 && b[1] == 0x02)                                     // 6to4 2002::/16, v4 in bytes 2..5
            return PublicV4(b[2..6]);
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0 && b[3] == 0)            // Teredo 2001:0::/32, v4 obfuscated in low 32 bits
        {
            var v4 = new byte[4];
            for (var i = 0; i < 4; i++) v4[i] = (byte)~b[12 + i];
            return PublicV4(v4);
        }
        if (IsZero(b, 0, 12))                                                 // IPv4-compatible ::/96
            return PublicV4(b[12..]);
        return true;
    }

    static bool IsZero(byte[] b, int from, int count)
    {
        for (var i = from; i < from + count; i++) if (b[i] != 0) return false;
        return true;
    }
}
