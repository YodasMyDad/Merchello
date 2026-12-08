using System.ComponentModel;

namespace Merchello.AI.Tools;

/// <summary>
/// Arguments for <see cref="GetProvidersOverviewTool"/>.
/// </summary>
public sealed record GetProvidersOverviewArgs(
    [property: Description("Provider category: 'all', 'payment', 'shipping', 'tax', 'fulfilment', 'exchange-rate', or 'address-lookup'. Defaults to 'all'.")]
    string Category = "all");
