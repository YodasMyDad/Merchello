namespace Merchello.Core.Upgrade.Dtos;

/// <summary>
/// Request to pin a verified SFTP host key fingerprint onto a Supplier Direct supplier.
/// </summary>
public class FixSupplierSftpHostKeyDto
{
    public Guid SupplierId { get; set; }
    public string HostFingerprint { get; set; } = string.Empty;
}
