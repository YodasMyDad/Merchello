namespace Merchello.Core.Payments.Providers.Mollie.Models;

/// <summary>
/// Monetary amount object in Mollie Payments API v2 format (ISO 4217 currency and formatted decimal string).
/// </summary>
internal sealed class MollieAmount
{
    public string Currency { get; set; } = string.Empty;

    public string Value { get; set; } = string.Empty;
}
