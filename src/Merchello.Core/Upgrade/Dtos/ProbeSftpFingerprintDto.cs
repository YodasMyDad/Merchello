namespace Merchello.Core.Upgrade.Dtos;

/// <summary>
/// Request to probe the live SSH host key fingerprint for a configured Supplier Direct SFTP supplier.
/// </summary>
public class ProbeSftpFingerprintDto
{
    public Guid SupplierId { get; set; }
}
