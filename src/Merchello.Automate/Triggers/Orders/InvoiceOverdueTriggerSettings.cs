using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Orders;

public sealed class InvoiceOverdueTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Minimum Days Overdue",
        Description = "Only fire when the invoice is at least this many days past due.",
        SortOrder = 1)]
    public int? MinDaysOverdue { get; set; }

    [Field(
        Label = "Reminder Number",
        Description = "Optional reminder sequence number filter (1, 2, 3, etc.). Leave blank for all reminders.",
        SortOrder = 2)]
    public int? ReminderNumber { get; set; }
}
