using System.Security.Cryptography;
using Merchello.Core.Shared.Security;
using Microsoft.Extensions.Logging;
using Renci.SshNet;

namespace Merchello.Core.Fulfilment.Providers.SupplierDirect.Transport;

/// <summary>
/// SFTP client wrapper using SSH.NET library.
/// </summary>
public sealed class SftpClientWrapper : IFtpClient
{
    private readonly SftpClient _client;
    private readonly FtpConnectionSettings _settings;
    private readonly ILogger<SftpClientWrapper> _logger;
    private string? _hostKeyRejectionMessage;
    private bool _disposed;

    public SftpClientWrapper(FtpConnectionSettings settings, ILogger<SftpClientWrapper> logger)
        : this(settings, logger, resolvedConnectAddress: null)
    {
    }

    /// <param name="settings">Connection settings; host key verification always uses <see cref="FtpConnectionSettings.Host"/>.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="resolvedConnectAddress">
    /// Pre-validated IP address to connect to instead of re-resolving <see cref="FtpConnectionSettings.Host"/> (DNS-rebinding protection).
    /// </param>
    public SftpClientWrapper(
        FtpConnectionSettings settings,
        ILogger<SftpClientWrapper> logger,
        string? resolvedConnectAddress)
    {
        _settings = settings;
        _logger = logger;

        var targetHost = !string.IsNullOrWhiteSpace(resolvedConnectAddress)
            ? resolvedConnectAddress
            : _settings.Host;

        var connectionInfo = new ConnectionInfo(
            targetHost,
            _settings.Port,
            _settings.Username,
            new PasswordAuthenticationMethod(_settings.Username, _settings.Password))
        {
            Timeout = TimeSpan.FromSeconds(Math.Max(1, _settings.TimeoutSeconds))
        };

        _client = new SftpClient(connectionInfo);

        // Host key validation
        if (!string.IsNullOrWhiteSpace(_settings.HostFingerprint))
        {
            _client.HostKeyReceived += (sender, e) =>
            {
                e.CanTrust = VerifyHostFingerprint(_settings.HostFingerprint, e.HostKey, e.FingerPrint);

                if (!e.CanTrust)
                {
                    var observedSha256 = FormatSha256Fingerprint(e.HostKey);
                    _hostKeyRejectionMessage =
                        $"SFTP host key mismatch for '{_settings.Host}'. Observed server fingerprint: {observedSha256}.";
                    _logger.LogWarning(
                        "SFTP host key mismatch for {Host}. Observed SHA-256 fingerprint: {Fingerprint}.",
                        _settings.Host,
                        observedSha256);
                }
            };
        }
        else if (_settings.AllowUntrustedHostKey)
        {
            _client.HostKeyReceived += (sender, e) =>
            {
                var observedSha256 = FormatSha256Fingerprint(e.HostKey);
                _logger.LogWarning(
                    "SFTP host key verification bypassed for {Host} because AllowUntrustedHostKey is enabled. Configure HostFingerprint ({Fingerprint}) for MITM protection.",
                    _settings.Host,
                    observedSha256);
                e.CanTrust = true;
            };
        }
        else
        {
            _client.HostKeyReceived += (sender, e) =>
            {
                var observedSha256 = FormatSha256Fingerprint(e.HostKey);
                _hostKeyRejectionMessage =
                    $"SFTP host key fingerprint is required for '{_settings.Host}'. Verify and configure HostFingerprint: {observedSha256}.";
                _logger.LogWarning(
                    "SFTP connection to {Host} rejected because HostFingerprint is not configured. Observed server SHA-256 fingerprint: {Fingerprint}.",
                    _settings.Host,
                    observedSha256);
                e.CanTrust = false;
            };
        }
    }

    internal static bool VerifyHostFingerprint(string expectedFingerprint, byte[]? hostKey, byte[]? md5Fingerprint)
    {
        if (string.IsNullOrWhiteSpace(expectedFingerprint))
        {
            return false;
        }

        var trimmed = expectedFingerprint.Trim();

        // Standard OpenSSH SHA-256 format: "SHA256:<base64>" (with or without '=' padding)
        if (trimmed.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase))
        {
            if (hostKey == null || hostKey.Length == 0)
            {
                return false;
            }

            var expectedBase64 = trimmed["SHA256:".Length..].Trim();
            if (string.IsNullOrEmpty(expectedBase64))
            {
                return false;
            }

            var padded = (expectedBase64.Length % 4) switch
            {
                2 => expectedBase64 + "==",
                3 => expectedBase64 + "=",
                _ => expectedBase64
            };

            byte[] expectedBytes;
            try
            {
                expectedBytes = Convert.FromBase64String(padded);
            }
            catch (FormatException)
            {
                return false;
            }

            var actualHash = SHA256.HashData(hostKey);
            return expectedBytes.Length == actualHash.Length &&
                   CryptographicOperations.FixedTimeEquals(expectedBytes, actualHash);
        }

        // MD5 format: "MD5:aa:bb:..." or legacy colon/hyphen/plain hex "AA:BB:..."
        if (md5Fingerprint == null || md5Fingerprint.Length == 0)
        {
            return false;
        }

        var hexPart = trimmed.StartsWith("MD5:", StringComparison.OrdinalIgnoreCase)
            ? trimmed["MD5:".Length..]
            : trimmed;
        var normalizedHex = hexPart.Replace(":", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Trim();

        if (normalizedHex.Length != md5Fingerprint.Length * 2)
        {
            return false;
        }

        byte[] expectedMd5Bytes;
        try
        {
            expectedMd5Bytes = Convert.FromHexString(normalizedHex);
        }
        catch (FormatException)
        {
            return false;
        }

        return expectedMd5Bytes.Length == md5Fingerprint.Length &&
               CryptographicOperations.FixedTimeEquals(expectedMd5Bytes, md5Fingerprint);
    }

    internal static string FormatSha256Fingerprint(byte[]? hostKey)
    {
        if (hostKey == null || hostKey.Length == 0)
        {
            return "SHA256:unknown";
        }

        var hash = SHA256.HashData(hostKey);
        return $"SHA256:{Convert.ToBase64String(hash).TrimEnd('=')}";
    }

    internal static string FormatMd5Fingerprint(byte[]? md5Fingerprint)
    {
        if (md5Fingerprint == null || md5Fingerprint.Length == 0)
        {
            return "MD5:unknown";
        }

        return $"MD5:{string.Join(":", md5Fingerprint.Select(b => b.ToString("x2")))}";
    }

    /// <inheritdoc />
    public async Task<FtpTestResult> TestConnectionAsync(CancellationToken ct = default)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!_client.IsConnected)
            {
                await EnsureHostAllowedAsync(ct);
                await _client.ConnectAsync(ct);
            }

            if (!await _client.ExistsAsync(_settings.RemotePath, ct))
            {
                return FtpTestResult.Failed($"Remote directory '{_settings.RemotePath}' does not exist");
            }

            _logger.LogDebug("SFTP connection test successful for {Host}", _settings.Host);
            return FtpTestResult.Succeeded();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrWhiteSpace(_hostKeyRejectionMessage))
            {
                return FtpTestResult.Failed(_hostKeyRejectionMessage);
            }

            var safeError = SupplierDirectSecretRedactor.RedactSecrets(ex.Message);
            _logger.LogWarning(
                "SFTP connection test failed for {Host}. Error: {Error}",
                _settings.Host,
                safeError);
            return FtpTestResult.Failed($"SFTP connection failed: {safeError}");
        }
    }

    /// <inheritdoc />
    public async Task<bool> UploadFileAsync(
        string remotePath,
        byte[] content,
        bool overwrite = false,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (!_client.IsConnected)
        {
            await EnsureHostAllowedAsync(ct);
            await _client.ConnectAsync(ct);
        }

        // Check if file exists when not overwriting
        if (!overwrite && await _client.ExistsAsync(remotePath, ct))
        {
            _logger.LogDebug("SFTP file already exists and overwrite=false: {RemotePath}", remotePath);
            return false;
        }

        // Ensure parent directory exists
        var directory = Path.GetDirectoryName(remotePath)?.Replace('\\', '/');
        if (!string.IsNullOrEmpty(directory) && !await _client.ExistsAsync(directory, ct))
        {
            await CreateDirectoryRecursiveAsync(directory, ct);
        }

        await using var localStream = new MemoryStream(content, writable: false);
        await using var remoteStream = await _client.OpenAsync(
            remotePath,
            overwrite ? FileMode.Create : FileMode.CreateNew,
            FileAccess.Write,
            ct);
        await localStream.CopyToAsync(remoteStream, ct);
        await remoteStream.FlushAsync(ct);

        _logger.LogInformation("SFTP upload successful: {RemotePath} ({Size} bytes)", remotePath, content.Length);
        return true;
    }

    /// <inheritdoc />
    public async Task<bool> FileExistsAsync(string remotePath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (!_client.IsConnected)
        {
            await EnsureHostAllowedAsync(ct);
            await _client.ConnectAsync(ct);
        }

        return await _client.ExistsAsync(remotePath, ct);
    }

    private async Task EnsureHostAllowedAsync(CancellationToken ct)
    {
        var (isValid, _, error) = await UrlSecurityValidator.TryResolveAndValidatePublicHostAsync(
            _settings.Host,
            _settings.Port,
            ct);
        if (!isValid)
        {
            throw new InvalidOperationException($"SFTP connection blocked: {error}");
        }
    }

    /// <inheritdoc />
    public Task DisconnectAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (_client.IsConnected)
        {
            _client.Disconnect();
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        if (_disposed) return ValueTask.CompletedTask;
        _disposed = true;

        _client.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task CreateDirectoryRecursiveAsync(string path, CancellationToken ct)
    {
        var parts = path.Split('/').Where(p => !string.IsNullOrEmpty(p)).ToList();
        var currentPath = "";

        foreach (var part in parts)
        {
            ct.ThrowIfCancellationRequested();
            currentPath = currentPath + "/" + part;
            if (!await _client.ExistsAsync(currentPath, ct))
            {
                await _client.CreateDirectoryAsync(currentPath, ct);
            }
        }
    }
}
