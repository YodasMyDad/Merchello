using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Orders;

public sealed class DraftOrderCreatedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Minimum Total",
        Description = "Optional minimum draft order total to trigger on.",
        SortOrder = 1)]
    public decimal? MinimumTotal { get; set; }

    [Field(
        Label = "Currency Code",
        Description = "Optional 3-letter ISO currency code filter.",
        SortOrder = 2)]
    public string? CurrencyCode { get; set; }
}
