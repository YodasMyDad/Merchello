using System.ComponentModel;

namespace Merchello.AI.Tools;

public sealed record SearchSubscriptionsArgs(
    [property: Description("Optional status filter: Trialing, Active, PastDue, Paused, Cancelled, Ended, or Unpaid.")]
    string? Status = null,
    [property: Description("Optional payment provider alias filter (e.g. stripe, paypal, braintree).")]
    string? ProviderAlias = null,
    [property: Description("Optional search text matching plan name, provider subscription ID, or customer email.")]
    string? Search = null,
    [property: Description("Maximum number of subscriptions to return (1-50, default 20).")]
    int PageSize = 20,
    [property: Description("Optional Merchello store key (e.g. 'uk-store') or store GUID. Omit to use the active store.")]
    string? StoreKey = null);
