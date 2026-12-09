using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Orders;

public sealed class DraftOrderConvertedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Minimum Total",
        Description = "Optional minimum converted total to trigger on.",
        SortOrder = 1)]
    public decimal? MinimumTotal { get; set; }
}
