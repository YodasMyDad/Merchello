using System.ComponentModel;

namespace Merchello.AI.Tools;

/// <summary>
/// Arguments for <see cref="GetProvidersOverviewTool"/>.
/// </summary>
public sealed record GetProvidersOverviewArgs(
    [property: Description("Provider category: 'all', 'payment', 'shipping', 'tax', 'fulfilment', 'exchange-rate', 'address-lookup', or 'search'. Defaults to 'all'.")]
    string Category = "all",
    [property: Description("Optional Merchello store key (e.g. 'uk-store') or store GUID. Omit to use the active store.")]
    string? StoreKey = null);
