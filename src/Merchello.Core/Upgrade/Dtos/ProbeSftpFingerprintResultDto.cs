namespace Merchello.Core.Upgrade.Dtos;

/// <summary>
/// Result of probing a Supplier Direct SFTP server's SSH host key without authenticating.
/// </summary>
public class ProbeSftpFingerprintResultDto
{
    public Guid SupplierId { get; set; }
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; }
    public string Sha256Fingerprint { get; set; } = string.Empty;
    public string Md5Fingerprint { get; set; } = string.Empty;
    public string KeyAlgorithm { get; set; } = string.Empty;
}
