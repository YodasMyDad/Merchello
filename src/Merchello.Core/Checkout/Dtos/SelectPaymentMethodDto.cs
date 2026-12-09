namespace Merchello.Core.Checkout.Dtos;

/// <summary>
/// Request to record the shopper's selected payment method in the checkout session
/// and recalculate basket totals (including any configured payment method fee).
/// </summary>
public class SelectPaymentMethodDto
{
    public string? ProviderAlias { get; set; }

    public string? MethodAlias { get; set; }
}
