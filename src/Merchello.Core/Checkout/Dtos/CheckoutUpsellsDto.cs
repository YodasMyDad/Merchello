using Merchello.Core.Upsells.Dtos;

namespace Merchello.Core.Checkout.Dtos;

/// <summary>
/// Checkout upsell suggestions grouped by their checkout display mode.
/// </summary>
public class CheckoutUpsellsDto
{
    /// <summary>
    /// Collapsible inline checkout upsells.
    /// </summary>
    public List<UpsellSuggestionDto> Inline { get; set; } = [];

    /// <summary>
    /// Interstitial upsells presented before continuing checkout.
    /// </summary>
    public List<UpsellSuggestionDto> Interstitial { get; set; } = [];

    /// <summary>
    /// Checkbox order bumps rendered directly inside the checkout form.
    /// </summary>
    public List<UpsellSuggestionDto> OrderBump { get; set; } = [];
}
