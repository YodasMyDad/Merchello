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
    /// Validates that a non-HTTP host and TCP port (such as FTP/SFTP) does not target loopback,
    /// local/internal hostnames, cloud metadata services, or private/reserved IP ranges.
    /// </summary>
    public static bool TryValidatePublicHost(
        string? host,
        int port,
        out string error)
    {
        error = string.Empty;

        if (port is < 1 or > 65535)
        {
            error = "Port must be between 1 and 65535.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(host))
        {
            error = "Host is required.";
            return false;
        }

        var trimmed = host.Trim();
        if (trimmed.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ||
            trimmed.Contains('/') ||
            trimmed.Contains('\\') ||
            trimmed.Contains('@'))
        {
            error = "Host contains invalid characters.";
            return false;
        }

        if (IsLocalHostName(trimmed))
        {
            error = "Loopback, local, internal, and cloud metadata hostnames are not allowed.";
            return false;
        }

        var candidate = trimmed.Trim('[', ']');
        if (IPAddress.TryParse(candidate, out var literalIp))
        {
            if (IsPrivateOrReservedAddress(literalIp))
            {
                error = "Private, loopback, and link-local IP addresses are not allowed.";
                return false;
            }

            return true;
        }

        var normalizedHost = trimmed.TrimEnd('.');
        if (Uri.CheckHostName(normalizedHost) != UriHostNameType.Dns)
        {
            error = "Host must be a valid DNS hostname or public IP address.";
            return false;
        }

        try
        {
            var addresses = Dns.GetHostAddresses(normalizedHost);
            if (addresses.Any(IsPrivateOrReservedAddress))
            {
                error = "Host resolves to a private or reserved IP address.";
                return false;
            }
        }
        catch (SocketException)
        {
            // Best-effort static DNS check: connect-time TryResolveAndValidatePublicHostAsync fails closed.
        }
        catch (ArgumentException)
        {
            error = "Invalid host.";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Resolves and validates a non-HTTP host and port immediately prior to TCP connection,
    /// returning a safe resolved <see cref="IPAddress"/> to prevent SSRF and DNS rebinding.
    /// </summary>
    public static async Task<(bool IsValid, IPAddress? ResolvedAddress, string Error)> TryResolveAndValidatePublicHostAsync(
        string? host,
        int port,
        CancellationToken cancellationToken = default)
    {
        if (!TryValidatePublicHost(host, port, out var staticError))
        {
            return (false, null, staticError);
        }

        var trimmed = host!.Trim();
        var candidate = trimmed.Trim('[', ']');
        if (IPAddress.TryParse(candidate, out var literalIp))
        {
            return IsPrivateOrReservedAddress(literalIp)
                ? (false, null, "Private, loopback, and link-local IP addresses are not allowed.")
                : (true, literalIp, string.Empty);
        }

        var normalizedHost = trimmed.TrimEnd('.');
        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(normalizedHost, cancellationToken);
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            return (false, null, "Host could not be resolved.");
        }

        if (addresses.Length == 0)
        {
            return (false, null, "Host could not be resolved.");
        }

        foreach (var address in addresses)
        {
            if (IsPrivateOrReservedAddress(address))
            {
                return (false, null, "Host resolves to a private or reserved IP address.");
            }
        }

        return (true, addresses[0], string.Empty);
    }

    /// <summary>
    /// Creates a <see cref="SocketsHttpHandler"/> that disables automatic redirects and validates every
    /// resolved IP address immediately prior to TCP connection, preventing redirect SSRF and DNS rebinding.
    /// </summary>
    public static SocketsHttpHandler CreateSafeSocketsHttpHandler(
        DecompressionMethods automaticDecompression = DecompressionMethods.None)
    {
        return CreateValidatedSocketsHttpHandler(
            automaticDecompression,
            pooledConnectionLifetime: TimeSpan.FromMinutes(2),
            blockAllPrivateAndLocal: true);
    }

    /// <summary>
    /// Creates a <see cref="SocketsHttpHandler"/> for admin-configured service endpoints that may be
    /// self-hosted on internal networks (e.g. Docker/LAN), while disabling automatic redirects and
    /// blocking cloud metadata, link-local, unspecified, and multicast targets at connect time.
    /// </summary>
    public static SocketsHttpHandler CreateMetadataSafeSocketsHttpHandler(
        DecompressionMethods automaticDecompression = DecompressionMethods.None,
        TimeSpan? pooledConnectionLifetime = null)
    {
        return CreateValidatedSocketsHttpHandler(
            automaticDecompression,
            pooledConnectionLifetime ?? TimeSpan.FromMinutes(10),
            blockAllPrivateAndLocal: false);
    }

    private static SocketsHttpHandler CreateValidatedSocketsHttpHandler(
        DecompressionMethods automaticDecompression,
        TimeSpan? pooledConnectionLifetime,
        bool blockAllPrivateAndLocal)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            Proxy = null,
            AutomaticDecompression = automaticDecompression,
            ConnectCallback = async (context, cancellationToken) =>
            {
                var host = context.DnsEndPoint.Host;
                if (blockAllPrivateAndLocal ? IsLocalHostName(host) : IsCloudMetadataHostName(host))
                {
                    throw new HttpRequestException($"Outbound connection blocked: hostname '{host}' is not allowed.");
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
                    var isBlocked = blockAllPrivateAndLocal
                        ? IsPrivateOrReservedAddress(address)
                        : IsMetadataOrLinkLocalAddress(address);

                    if (isBlocked)
                    {
                        var reason = blockAllPrivateAndLocal
                            ? "a private or reserved IP address"
                            : "a link-local, cloud metadata, or reserved IP address";
                        throw new HttpRequestException($"Outbound connection blocked: host '{host}' resolved to {reason}.");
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

        if (pooledConnectionLifetime.HasValue)
        {
            handler.PooledConnectionLifetime = pooledConnectionLifetime.Value;
        }

        return handler;
    }

    internal static bool IsCloudMetadataHostName(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return true;
        }

        var normalized = host.Trim().TrimEnd('.');
        if (normalized.Length == 0)
        {
            return true;
        }

        return normalized.Equals("metadata.google.internal", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith(".metadata.google.internal", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("metadata.goog", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith(".metadata.goog", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("metadata.azure.internal", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("instance-data", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("instance-data.ec2.internal", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsMetadataOrLinkLocalAddress(IPAddress address)
    {
        var ip = address;
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (ip.Equals(IPAddress.Any) ||
            ip.Equals(IPAddress.None) ||
            ip.Equals(IPAddress.IPv6Any) ||
            ip.Equals(IPAddress.IPv6None))
        {
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6Multicast || ip.IsIPv6Teredo)
            {
                return true;
            }

            var bytes = ip.GetAddressBytes();

            // AWS EC2 IPv6 IMDS endpoint: fd00:ec2::254
            if (bytes[0] == 0xFD && bytes[1] == 0x00 &&
                bytes[2] == 0x0E && bytes[3] == 0xC2 &&
                bytes[4] == 0x00 && bytes[5] == 0x00 &&
                bytes[6] == 0x00 && bytes[7] == 0x00 &&
                bytes[8] == 0x00 && bytes[9] == 0x00 &&
                bytes[10] == 0x00 && bytes[11] == 0x00 &&
                bytes[12] == 0x00 && bytes[13] == 0x00 &&
                bytes[14] == 0x02 && bytes[15] == 0x54)
            {
                return true;
            }

            // IPv4-compatible IPv6 (::a.b.c.d — first 12 bytes zero), excluding ::1 loopback
            if (!IPAddress.IsLoopback(ip))
            {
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
                    var embeddedIpv4 = new IPAddress(bytes.AsSpan(12, 4));
                    if (IsMetadataOrLinkLocalAddress(embeddedIpv4))
                    {
                        return true;
                    }
                }
            }

            // SIIT / IPv4-translated IPv6 (::ffff:0:0/96, RFC 2765)
            if (IsSiitIpv4Translated(bytes))
            {
                return true;
            }

            // NAT64 well-known prefix 64:ff9b::/96 and local-use 64:ff9b:1::/48 (RFC 8215 / RFC 6052)
            if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xFF && bytes[3] == 0x9B)
            {
                // Unconditionally block RFC 8215 local-use NAT64 64:ff9b:1::/48 because RFC 6052
                // non-/96 prefixes can embed metadata IPv4 octets outside bytes[12..15].
                if (bytes[4] == 0 && bytes[5] == 1)
                {
                    return true;
                }

                if (bytes[4] == 0 && bytes[5] == 0 && bytes[6] == 0 && bytes[7] == 0 &&
                    bytes[8] == 0 && bytes[9] == 0 && bytes[10] == 0 && bytes[11] == 0)
                {
                    var embeddedIpv4 = new IPAddress(bytes.AsSpan(12, 4));
                    if (IsMetadataOrLinkLocalAddress(embeddedIpv4))
                    {
                        return true;
                    }
                }
            }

            // 6to4 (2002::/16) — embeds IPv4 in bytes 2..5
            if (bytes[0] == 0x20 && bytes[1] == 0x02)
            {
                var embeddedIpv4 = new IPAddress(bytes.AsSpan(2, 4));
                if (IsMetadataOrLinkLocalAddress(embeddedIpv4))
                {
                    return true;
                }
            }

            // Teredo (2001:0000::/32)
            if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x00 && bytes[3] == 0x00)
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

        return first == 0 ||                                                                        // 0.0.0.0/8 unspecified
               (first == 169 && second == 254) ||                                                   // 169.254.0.0/16 link-local & AWS/Azure/GCP IMDS
               (first == 100 && second == 100 && bytes4[2] == 100 && bytes4[3] == 200) ||           // 100.100.100.200 Alibaba Cloud IMDS
               (first == 168 && second == 63 && bytes4[2] == 129 && bytes4[3] == 16) ||             // 168.63.129.16 Azure WireServer
               (first == 192 && second == 0 && bytes4[2] == 0) ||                                   // 192.0.0.0/24 IETF protocol assignments (incl. Oracle Cloud IMDS 192.0.0.192)
               first >= 224;                                                                        // Multicast/reserved
    }

    internal static bool IsLocalHostName(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return true;
        }

        var normalized = host.Trim().TrimEnd('.');
        if (normalized.Length == 0)
        {
            return true;
        }

        return normalized.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) ||
               IsCloudMetadataHostName(normalized);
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

            // SIIT / IPv4-translated IPv6 (::ffff:0:0/96, RFC 2765)
            if (IsSiitIpv4Translated(bytes))
            {
                return true;
            }

            // Discard-only prefix 100::/64 (RFC 6666)
            if (bytes[0] == 0x01 && bytes[1] == 0x00 &&
                bytes[2] == 0x00 && bytes[3] == 0x00 &&
                bytes[4] == 0x00 && bytes[5] == 0x00 &&
                bytes[6] == 0x00 && bytes[7] == 0x00)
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
               (first == 168 && second == 63 && bytes4[2] == 129 && bytes4[3] == 16) || // 168.63.129.16 Azure WireServer
               (first == 172 && second >= 16 && second <= 31) ||  // 172.16.0.0/12
               (first == 192 && second == 0 && bytes4[2] == 0) || // 192.0.0.0/24 IETF protocol assignments (incl. Oracle Cloud IMDS)
               (first == 192 && second == 168) ||                 // 192.168.0.0/16
               (first == 198 && (second == 18 || second == 19)) ||// 198.18.0.0/15
               first >= 224;                                       // Multicast/reserved
    }

    /// <summary>
    /// Detects SIIT / IPv4-translated IPv6 addresses (<c>::ffff:0:0/96</c>, RFC 2765) whose bytes 0..7 are 0,
    /// bytes 8..9 are 0xFF, and bytes 10..11 are 0x00. .NET's <see cref="IPAddress.IsIPv4MappedToIPv6"/> returns
    /// <see langword="false"/> for this range.
    /// </summary>
    private static bool IsSiitIpv4Translated(byte[] bytes) =>
        bytes.Length == 16 &&
        bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0x00 && bytes[3] == 0x00 &&
        bytes[4] == 0x00 && bytes[5] == 0x00 && bytes[6] == 0x00 && bytes[7] == 0x00 &&
        bytes[8] == 0xFF && bytes[9] == 0xFF &&
        bytes[10] == 0x00 && bytes[11] == 0x00;
}
