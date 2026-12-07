namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Saved payment method metadata in a DSAR export.
/// Intentionally omits raw vault tokens (<c>ProviderMethodId</c>).
/// </summary>
public class DsarSavedPaymentMethodDto
{
    public Guid Id { get; set; }

    public string ProviderAlias { get; set; } = string.Empty;

    public string MethodType { get; set; } = string.Empty;

    public string DisplayLabel { get; set; } = string.Empty;

    public string? CardBrand { get; set; }

    public string? Last4 { get; set; }

    public int? ExpiryMonth { get; set; }

    public int? ExpiryYear { get; set; }

    public string? BillingName { get; set; }

    public string? BillingEmail { get; set; }

    public bool IsDefault { get; set; }

    public DateTime? ConsentDateUtc { get; set; }

    public string? ConsentIpAddress { get; set; }

    public DateTime DateCreatedUtc { get; set; }

    public DateTime? DateLastUsedUtc { get; set; }
}
