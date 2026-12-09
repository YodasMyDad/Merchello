using System.ComponentModel.DataAnnotations;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Subscriptions;

public sealed class CancelSubscriptionActionSettings
{
    [Required]
    [Field(Label = "Subscription ID", Description = "The Merchello subscription GUID to cancel (supports ${...} bindings).", SupportsBindings = true, SortOrder = 1)]
    public string SubscriptionId { get; set; } = string.Empty;

    [Field(Label = "Cancel At Period End", Description = "When checked, cancels at the end of the current billing period rather than immediately.", SortOrder = 2)]
    public bool CancelAtPeriodEnd { get; set; } = true;

    [Field(Label = "Reason", Description = "Optional cancellation reason.", SupportsBindings = true, SortOrder = 3)]
    public string? Reason { get; set; }

    [Field(Label = "Store ID", Description = "Optional store GUID scope override.", Group = "Advanced", SortOrder = 9)]
    public string? StoreId { get; set; }

    [Field(Label = "Suppress Re-Triggering", Description = "Suppresses Automate trigger bridging for this change to prevent loops.", Group = "Advanced", SortOrder = 10)]
    public bool SuppressReTrigger { get; set; } = true;
}
