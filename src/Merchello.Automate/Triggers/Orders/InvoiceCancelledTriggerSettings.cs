using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Orders;

public sealed class InvoiceCancelledTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Minimum Total (Store Currency)",
        Description = "Only fire when the cancelled invoice total in store currency is greater than or equal to this amount.",
        SortOrder = 1)]
    public decimal? MinTotalInStoreCurrency { get; set; }
}
