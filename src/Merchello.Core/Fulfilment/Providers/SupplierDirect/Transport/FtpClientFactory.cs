using Merchello.Core.Shared.Security;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Fulfilment.Providers.SupplierDirect.Transport;

/// <summary>
/// Factory for creating FTP/SFTP clients based on connection settings.
/// </summary>
public sealed class FtpClientFactory : IFtpClientFactory
{
    private readonly ILoggerFactory _loggerFactory;

    public FtpClientFactory(ILoggerFactory loggerFactory)
    {
        _loggerFactory = loggerFactory;
    }

    /// <inheritdoc />
    public async Task<IFtpClient> CreateClientAsync(FtpConnectionSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var (isValid, resolvedAddress, error) = await UrlSecurityValidator.TryResolveAndValidatePublicHostAsync(
            settings.Host,
            settings.Port,
            ct);
        if (!isValid || resolvedAddress == null)
        {
            throw new InvalidOperationException($"FTP/SFTP connection blocked: {error}");
        }

        IFtpClient client = settings.UseSftp
            ? new SftpClientWrapper(settings, _loggerFactory.CreateLogger<SftpClientWrapper>(), resolvedAddress.ToString())
            : new FtpClientWrapper(settings, _loggerFactory.CreateLogger<FtpClientWrapper>(), resolvedAddress.ToString());

        return client;
    }
}
