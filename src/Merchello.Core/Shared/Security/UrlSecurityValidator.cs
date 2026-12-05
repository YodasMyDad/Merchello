using System.Net;
using System.Net.Sockets;

namespace Merchello.Core.Shared.Security;

/// <summary>
/// Validates outbound URLs and connections to prevent SSRF and DNS rebinding.
/// </summary>
public static class UrlSecurityValidator
{
    public static bool TryValidatePublicHttpUrl(
        string? url,
        bool requireHttps,
        out Uri? uri,
        out string error)
    {
        uri = null;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(url))
        {
            error = "URL is required.";
            return false;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed))
        {
            error = "URL must be an absolute URI.";
            return false;
        }

        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = "Only HTTP and HTTPS URLs are allowed.";
            return false;
        }

        if (requireHttps && !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = "HTTPS is required.";
            return false;
        }

        if (parsed.IsLoopback || IsLocalHostName(parsed.DnsSafeHost))
        {
            error = "Loopback and local hostnames are not allowed.";
            return false;
        }

        if (parsed.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6)
        {
            if (!IPAddress.TryParse(parsed.DnsSafeHost, out var ip))
            {
                error = "Invalid IP host.";
                return false;
            }

            if (IsPrivateOrReservedAddress(ip))
            {
                error = "Private, loopback, and link-local IP ranges are not allowed.";
                return false;
            }

            uri = parsed;
            return true;
        }

        try
        {
            var addresses = Dns.GetHostAddresses(parsed.DnsSafeHost);
            if (addresses.Any(IsPrivateOrReservedAddress))
            {
                error = "Host resolves to a private or reserved address.";
                return false;
            }
        }
        catch (SocketException)
        {
            // Best-effort static DNS check: unresolved hosts will fail closed inside
            // CreateSafeSocketsHttpHandler's ConnectCallback at request time.
        }
        catch (ArgumentException)
        {
            error = "Invalid host.";
            return false;
        }

        uri = parsed;
        return true;
    }

    /// <summary>
    /// Creates a <see cref="SocketsHttpHandler"/> that disables automatic redirects and validates every
    /// resolved IP address immediately prior to TCP connection, preventing redirect SSRF and DNS rebinding.
    /// </summary>
    public static SocketsHttpHandler CreateSafeSocketsHttpHandler(
        DecompressionMethods automaticDecompression = DecompressionMethods.None)
    {
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = automaticDecompression,
            ConnectCallback = async (context, cancellationToken) =>
            {
                var host = context.DnsEndPoint.Host;
                if (IsLocalHostName(host))
                {
                    throw new HttpRequestException($"Outbound connection blocked: local hostname '{host}' is not allowed.");
                }

                IPAddress[] addresses;
                if (IPAddress.TryParse(host, out var literalIp))
                {
                    addresses = [literalIp];
                }
                else
                {
                    addresses = await Dns.GetHostAddressesAsync(host, cancellationToken);
                }

                if (addresses.Length == 0)
                {
                    throw new HttpRequestException($"Outbound connection blocked: host '{host}' could not be resolved.");
                }

                foreach (var address in addresses)
                {
                    if (IsPrivateOrReservedAddress(address))
                    {
                        throw new HttpRequestException($"Outbound connection blocked: host '{host}' resolved to a private or reserved IP address.");
                    }
                }

                Exception? lastException = null;
                foreach (var address in addresses)
                {
                    var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                    {
                        NoDelay = true
                    };
                    try
                    {
                        await socket.ConnectAsync(address, context.DnsEndPoint.Port, cancellationToken);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        socket.Dispose();
                        lastException = ex;
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                }

                throw lastException ?? new HttpRequestException($"Failed to connect to host '{host}'.");
            }
        };
    }

    internal static bool IsLocalHostName(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return true;
        }

        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsPrivateOrReservedAddress(IPAddress address)
    {
        var ip = address;
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (IPAddress.IsLoopback(ip) ||
            ip.Equals(IPAddress.Any) ||
            ip.Equals(IPAddress.None) ||
            ip.Equals(IPAddress.IPv6Any) ||
            ip.Equals(IPAddress.IPv6None))
        {
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || ip.IsIPv6Teredo)
            {
                return true;
            }

            var bytes = ip.GetAddressBytes();
            // fc00::/7 unique local addresses
            if ((bytes[0] & 0xFE) == 0xFC)
            {
                return true;
            }

            // IPv4-compatible IPv6 (::a.b.c.d — first 12 bytes zero)
            var isIpv4Compatible = true;
            for (var i = 0; i < 12; i++)
            {
                if (bytes[i] != 0)
                {
                    isIpv4Compatible = false;
                    break;
                }
            }
            if (isIpv4Compatible)
            {
                return true;
            }

            // NAT64 well-known prefix 64:ff9b::/96 and local-use 64:ff9b:1::/48
            if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xFF && bytes[3] == 0x9B)
            {
                if ((bytes[4] == 0 && bytes[5] == 1) ||
                    (bytes[4] == 0 && bytes[5] == 0 && bytes[6] == 0 && bytes[7] == 0 &&
                     bytes[8] == 0 && bytes[9] == 0 && bytes[10] == 0 && bytes[11] == 0))
                {
                    return true;
                }
            }

            // 6to4 (2002::/16) — embeds IPv4 in bytes 2..5; check embedded IPv4 (or block private embedded IPv4)
            if (bytes[0] == 0x20 && bytes[1] == 0x02)
            {
                var embeddedIpv4 = new IPAddress(bytes.AsSpan(2, 4));
                if (IsPrivateOrReservedAddress(embeddedIpv4))
                {
                    return true;
                }
            }

            // Teredo (2001:0000::/32)
            if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x00 && bytes[3] == 0x00)
            {
                return true;
            }

            // Documentation range 2001:db8::/32
            if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0D && bytes[3] == 0xB8)
            {
                return true;
            }

            return false;
        }

        if (ip.AddressFamily != AddressFamily.InterNetwork)
        {
            return true;
        }

        var bytes4 = ip.GetAddressBytes();
        var first = bytes4[0];
        var second = bytes4[1];

        // RFC1918 + common non-public ranges
        return first == 10 ||                                      // 10.0.0.0/8
               first == 127 ||                                     // 127.0.0.0/8
               first == 0 ||                                       // 0.0.0.0/8
               (first == 100 && second >= 64 && second <= 127) || // 100.64.0.0/10
               (first == 169 && second == 254) ||                 // 169.254.0.0/16
               (first == 172 && second >= 16 && second <= 31) ||  // 172.16.0.0/12
               (first == 192 && second == 168) ||                 // 192.168.0.0/16
               (first == 198 && (second == 18 || second == 19)) ||// 198.18.0.0/15
               first >= 224;                                       // Multicast/reserved
    }
}
