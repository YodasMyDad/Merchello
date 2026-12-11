using System.ComponentModel.DataAnnotations;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Payments;

public sealed class CreatePaymentLinkActionSettings
{
    [Required]
    [Field(
        Label = "Invoice",
        Description = "Choose the unpaid Merchello invoice to generate a payment link for.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.InvoicePicker,
        SupportsBindings = true,
        SortOrder = 1)]
    public string InvoiceId { get; set; } = string.Empty;

    [Field(
        Label = "Payment Provider",
        Description = "Optional payment provider that supports payment links. Leave as 'Default payment link provider' to use the first enabled provider.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.PaymentProviderPicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.PaymentLinkProviderPicker,
        SupportsBindings = true,
        BindingMustResolve = true,
        SortOrder = 2)]
    public string? ProviderAlias { get; set; }
}
