using Merchello.Core.Payments.Models;

namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Display-safe summary of a vaulted saved payment method (never includes raw vault tokens).
/// </summary>
public class CustomerSavedPaymentMethodDto
{
    public Guid Id { get; set; }
    public string ProviderAlias { get; set; } = string.Empty;
    public SavedPaymentMethodType MethodType { get; set; }
    public string MethodTypeLabel { get; set; } = string.Empty;
    public string? CardBrand { get; set; }
    public string? Last4 { get; set; }
    public int? ExpiryMonth { get; set; }
    public int? ExpiryYear { get; set; }
    public string DisplayLabel { get; set; } = string.Empty;
    public string? BillingName { get; set; }
    public string? BillingEmail { get; set; }
    public bool IsDefault { get; set; }
    public bool IsVerified { get; set; }
    public DateTime DateCreated { get; set; }
    public DateTime? DateLastUsed { get; set; }
}
