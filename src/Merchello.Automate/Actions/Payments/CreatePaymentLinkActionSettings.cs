using System.ComponentModel.DataAnnotations;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Payments;

public sealed class CreatePaymentLinkActionSettings
{
    [Required]
    [Field(
        Label = "Invoice ID",
        Description = "The unpaid Merchello invoice GUID to generate a payment link for (supports ${...} bindings).",
        SupportsBindings = true,
        SortOrder = 1)]
    public string InvoiceId { get; set; } = string.Empty;

    [Field(
        Label = "Payment Provider Alias (Optional)",
        Description = "Payment provider alias that supports payment links (for example, stripe or paypal). Leave blank to automatically use the first enabled payment-link provider.",
        SupportsBindings = true,
        SortOrder = 2)]
    public string? ProviderAlias { get; set; }
}
