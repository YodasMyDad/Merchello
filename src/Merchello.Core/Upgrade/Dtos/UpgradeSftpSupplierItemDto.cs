namespace Merchello.Core.Upgrade.Dtos;

/// <summary>
/// Represents a Supplier Direct SFTP supplier missing a pinned host key fingerprint.
/// </summary>
public class UpgradeSftpSupplierItemDto
{
    public Guid SupplierId { get; set; }
    public string SupplierName { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 22;
}
