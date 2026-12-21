using FluentFTP;
using Merchello.Core.Shared.Security;

namespace Merchello.Core.Fulfilment.Providers.SupplierDirect.Transport;

/// <summary>
/// FluentFTP client whose control and data sockets are pinned to a pre-validated IP address, so DNS is never
/// re-resolved at connect time (DNS-rebinding protection) and malicious server-supplied <c>PASV</c> IP addresses
/// can never pivot outbound data connections to private, loopback, or cloud-metadata endpoints.
/// <c>Host</c> stays the configured host name, so FTPS still authenticates the server certificate (and sends SNI)
/// for that name.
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
    protected override async Task ConnectAsync(FtpSocketStream stream, CancellationToken token)
    {
        if (PinnedAddress != null)
        {
            await base.ConnectAsync(stream, PinnedAddress, Port, Config.InternetProtocolVersions, token);
            return;
        }

        var (isValid, resolvedAddress, error) = await UrlSecurityValidator.TryResolveAndValidatePublicHostAsync(
            Host,
            Port,
            token);
        if (!isValid || resolvedAddress == null)
        {
            throw new InvalidOperationException($"FTP control connection blocked: {error}");
        }

        await base.ConnectAsync(stream, resolvedAddress.ToString(), Port, Config.InternetProtocolVersions, token);
    }

    /// <summary>
    /// Data connections: unconditionally pin to <see cref="PinnedAddress"/> when set (ignoring any server-supplied
    /// PASV IP address), or resolve &amp; validate via <see cref="UrlSecurityValidator"/> when unpinned.
    /// </summary>
    protected override async Task ConnectAsync(
        FtpSocketStream stream,
        string host,
        int port,
        FtpIpVersion ipVersions,
        CancellationToken token)
    {
        if (PinnedAddress != null)
        {
            await base.ConnectAsync(stream, PinnedAddress, port, ipVersions, token);
            return;
        }

        var (isValid, resolvedAddress, error) = await UrlSecurityValidator.TryResolveAndValidatePublicHostAsync(
            host,
            port,
            token);
        if (!isValid || resolvedAddress == null)
        {
            throw new InvalidOperationException($"FTP data connection blocked: {error}");
        }

        await base.ConnectAsync(stream, resolvedAddress.ToString(), port, ipVersions, token);
    }
}
