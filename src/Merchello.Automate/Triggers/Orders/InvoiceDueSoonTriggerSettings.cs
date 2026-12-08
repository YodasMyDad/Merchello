using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Orders;

public sealed class InvoiceDueSoonTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Maximum Days Until Due",
        Description = "Optional upper bound on days until due date (for example, 3 fires when 3 or fewer days remain).",
        SortOrder = 1)]
    public int? MaxDaysUntilDue { get; set; }

    [Field(
        Label = "Minimum Balance Due (Store Currency)",
        Description = "Optional minimum remaining balance due in store currency.",
        SortOrder = 2)]
    public decimal? MinBalanceDueInStoreCurrency { get; set; }
}
