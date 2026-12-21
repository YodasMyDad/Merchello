using System.ComponentModel;

namespace Merchello.AI.Tools;

/// <summary>
/// Arguments for <see cref="GetSubscriptionTool"/>.
/// </summary>
public sealed record GetSubscriptionArgs(
    [property: Description("The GUID of the Merchello subscription to inspect.")]
    Guid SubscriptionId,
    [property: Description("Optional Merchello store key (e.g. 'uk-store') or store GUID. Omit to use the active store.")]
    string? StoreKey = null);
