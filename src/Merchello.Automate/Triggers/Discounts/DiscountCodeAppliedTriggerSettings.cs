using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Discounts;

public sealed class DiscountCodeAppliedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Discount Code",
        Description = "Optional discount code filter (case-insensitive exact match).",
        SortOrder = 1)]
    public string? DiscountCode { get; set; }

    [Field(
        Label = "Discount",
        Description = "Optional Merchello discount to filter by. Leave empty to match any discount.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.DiscountPicker,
        SortOrder = 2)]
    public string? DiscountId { get; set; }
}
