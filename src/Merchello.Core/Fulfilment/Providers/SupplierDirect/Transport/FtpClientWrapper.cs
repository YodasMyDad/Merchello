using FluentFTP;
using Merchello.Core.Shared.Security;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Fulfilment.Providers.SupplierDirect.Transport;

/// <summary>
/// FTP client wrapper using FluentFTP library.
/// </summary>
public sealed class FtpClientWrapper : IFtpClient
{
    private readonly PinnedAsyncFtpClient _client;
    private readonly FtpConnectionSettings _settings;
    private readonly ILogger<FtpClientWrapper> _logger;
    private bool _disposed;

    /// <summary>The validated IP address sockets are pinned to, or null when the host name is resolved at connect time.</summary>
    internal string? ResolvedConnectAddress => _client.PinnedAddress;

    internal FtpDataConnectionType ConfiguredDataConnectionType => _client.Config.DataConnectionType;

    public FtpClientWrapper(FtpConnectionSettings settings, ILogger<FtpClientWrapper> logger)
        : this(settings, logger, resolvedConnectAddress: null)
    {
    }

    /// <param name="settings">Connection settings; FTPS certificates are always validated against <see cref="FtpConnectionSettings.Host"/>.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="resolvedConnectAddress">
    /// Pre-validated IP address to connect to instead of re-resolving <see cref="FtpConnectionSettings.Host"/> (DNS-rebinding protection).
    /// </param>
    public FtpClientWrapper(
        FtpConnectionSettings settings,
        ILogger<FtpClientWrapper> logger,
        string? resolvedConnectAddress)
    {
        _settings = settings;
        _logger = logger;

        _client = new PinnedAsyncFtpClient(
            _settings.Host,
            _settings.Username,
            _settings.Password,
            _settings.Port,
            resolvedConnectAddress)
        {
            Config = new FtpConfig
            {
                // PASVEX ignores server-supplied PASV IP addresses and connects data channels to the control host,
                // preventing malicious FTP servers from pivoting data sockets to cloud metadata or internal IPs.
                DataConnectionType = _settings.UsePassiveMode
                    ? FtpDataConnectionType.PASVEX
                    : FtpDataConnectionType.AutoActive,
                EncryptionMode = _settings.UseTls
                    ? FtpEncryptionMode.Explicit
                    : FtpEncryptionMode.None,
                ConnectTimeout = _settings.TimeoutSeconds * 1000,
                DataConnectionConnectTimeout = _settings.TimeoutSeconds * 1000,
                ReadTimeout = _settings.TimeoutSeconds * 1000
            }
        };
    }

    /// <inheritdoc />
    public async Task<FtpTestResult> TestConnectionAsync(CancellationToken ct = default)
    {
        try
        {
            await EnsureHostAllowedAsync(ct);
            await _client.Connect(ct);

            var exists = await _client.DirectoryExists(_settings.RemotePath, ct);
            if (!exists)
            {
                return FtpTestResult.Failed($"Remote directory '{_settings.RemotePath}' does not exist");
            }

            _logger.LogDebug("FTP connection test successful for {Host}", _settings.Host);
            return FtpTestResult.Succeeded();
        }
        catch (Exception ex)
        {
            var safeError = SupplierDirectSecretRedactor.RedactSecrets(ex.Message);
            _logger.LogWarning(
                "FTP connection test failed for {Host}. Error: {Error}",
                _settings.Host,
                safeError);
            return FtpTestResult.Failed($"FTP connection failed: {safeError}");
        }
    }

    /// <inheritdoc />
    public async Task<bool> UploadFileAsync(
        string remotePath,
        byte[] content,
        bool overwrite = false,
        CancellationToken ct = default)
    {
        await ConnectAsync(ct);
        if (!await RemoteFileUpload.UploadAsync(new FtpRemoteFiles(_client), remotePath, content, overwrite, ct))
        {
            _logger.LogDebug("FTP file already exists and overwrite=false: {RemotePath}", remotePath);
            return false;
        }

        _logger.LogInformation("FTP upload successful: {RemotePath} ({Size} bytes)", remotePath, content.Length);
        return true;
    }

    /// <inheritdoc />
    public async Task<RemoteFileState> CompareFileAsync(string remotePath, byte[] content, CancellationToken ct = default)
    {
        await ConnectAsync(ct);
        return await RemoteFileUpload.CompareAsync(new FtpRemoteFiles(_client), remotePath, content, ct);
    }

    private async Task ConnectAsync(CancellationToken ct)
    {
        if (_client.IsConnected)
        {
            return;
        }

        try
        {
            await EnsureHostAllowedAsync(ct);
            await _client.Connect(ct);
        }
        catch (Exception ex)
        {
            throw new FileNotDeliveredException(ex);
        }
    }

    /// <inheritdoc />
    public async Task<bool> FileExistsAsync(string remotePath, CancellationToken ct = default)
    {
        if (!_client.IsConnected)
        {
            await EnsureHostAllowedAsync(ct);
            await _client.Connect(ct);
        }

        return await _client.FileExists(remotePath, ct);
    }

    private async Task EnsureHostAllowedAsync(CancellationToken ct)
    {
        var (isValid, _, error) = await UrlSecurityValidator.TryResolveAndValidatePublicHostAsync(
            _settings.Host,
            _settings.Port,
            ct);
        if (!isValid)
        {
            throw new InvalidOperationException($"FTP connection blocked: {error}");
        }
    }

    /// <inheritdoc />
    public async Task DisconnectAsync(CancellationToken ct = default)
    {
        if (_client.IsConnected)
        {
            await _client.Disconnect(ct);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            await DisconnectAsync();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error disconnecting FTP client for {Host} during dispose", _settings.Host);
        }
        finally
        {
            _client.Dispose();
        }
    }
}
