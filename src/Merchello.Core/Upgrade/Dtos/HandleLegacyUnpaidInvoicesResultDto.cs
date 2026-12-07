namespace Merchello.Core.Upgrade.Dtos;

/// <summary>
/// Result of applying an administrator's choice for legacy unpaid checkout invoices.
/// </summary>
public class HandleLegacyUnpaidInvoicesResultDto
{
    public string ActionTaken { get; set; } = string.Empty;
    public int ExemptedInvoiceCount { get; set; }
    public bool ExpirationJobResumed { get; set; }
    public string Message { get; set; } = string.Empty;
}
