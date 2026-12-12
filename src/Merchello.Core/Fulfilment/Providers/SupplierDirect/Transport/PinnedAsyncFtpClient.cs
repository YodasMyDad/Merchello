using FluentFTP;

namespace Merchello.Core.Fulfilment.Providers.SupplierDirect.Transport;

/// <summary>
/// FluentFTP client whose sockets to the configured host are pinned to a pre-validated IP address, so DNS is never
/// re-resolved at connect time (DNS-rebinding protection). <c>Host</c> stays the configured host name, so FTPS still
/// authenticates the server certificate (and sends SNI) for that name.
/// </summary>
internal sealed class PinnedAsyncFtpClient(
    string configuredHost,
    string username,
    string password,
    int configuredPort,
    string? pinnedAddress) : AsyncFtpClient(configuredHost, username, password, configuredPort)
{
    internal string? PinnedAddress { get; } = string.IsNullOrWhiteSpace(pinnedAddress) ? null : pinnedAddress.Trim();

    /// <summary>Control connection.</summary>
    protected override Task ConnectAsync(FtpSocketStream stream, CancellationToken token) =>
        PinnedAddress == null
            ? base.ConnectAsync(stream, token)
            : base.ConnectAsync(stream, PinnedAddress, Port, Config.InternetProtocolVersions, token);

    /// <summary>Data connections: EPSV and non-routable PASV replies target the configured host, which is pinned too.</summary>
    protected override Task ConnectAsync(FtpSocketStream stream, string host, int port, FtpIpVersion ipVersions, CancellationToken token) =>
        base.ConnectAsync(
            stream,
            PinnedAddress != null && string.Equals(host, Host, StringComparison.OrdinalIgnoreCase) ? PinnedAddress : host,
            port,
            ipVersions,
            token);
}
