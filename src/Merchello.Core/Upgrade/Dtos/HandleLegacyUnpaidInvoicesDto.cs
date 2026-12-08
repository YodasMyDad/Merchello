namespace Merchello.Core.Upgrade.Dtos;

/// <summary>
/// Request specifying how to handle legacy unpaid checkout invoices from v1.x.
/// </summary>
public class HandleLegacyUnpaidInvoicesDto
{
    /// <summary>
    /// "exempt" (preserve legacy invoices and resume job for new orders) | "allow-expiration" (resume job immediately).
    /// </summary>
    public string Action { get; set; } = "exempt";
}
