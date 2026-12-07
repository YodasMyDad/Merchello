namespace Merchello.Core.Authorization.Dtos;

/// <summary>
/// Effective Merchello permissions and refund cap metadata for the currently authenticated backoffice user.
/// </summary>
public class CurrentUserPermissionsDto
{
    public bool HasSectionAccess { get; set; }

    public bool IsAdmin { get; set; }

    public string EnforcementMode { get; set; } = "Enforce";

    public List<string> Permissions { get; set; } = [];

    public bool CanRefund { get; set; }

    public bool IsRefundUnlimited { get; set; }

    public decimal? MaxRefundAmount { get; set; }

    public bool EnforceRefundCapPerInvoice { get; set; }

    public string StoreCurrencyCode { get; set; } = "USD";

    public string StoreCurrencySymbol { get; set; } = "$";
}
