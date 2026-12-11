using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Checkout;

public sealed class CheckoutAbandonedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Abandonment Stage",
        Description = "Filter by abandonment stage (Detected, First, Reminder, or Final). Leave blank for all stages.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.AbandonedCheckoutStages,
        SortOrder = 1)]
    public string? Stage { get; set; }

    [Field(
        Label = "Minimum Basket Total (Store Currency)",
        Description = "Only fire when the abandoned basket total in store currency is greater than or equal to this value.",
        SortOrder = 2)]
    public decimal? MinBasketTotalInStoreCurrency { get; set; }

    [Field(
        Label = "Currency",
        Description = "Optional currency filter. Leave as 'Any currency' to match all currencies.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.CurrencyPicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.CurrencyFilter,
        SortOrder = 3)]
    public string? CurrencyCode { get; set; }
}
