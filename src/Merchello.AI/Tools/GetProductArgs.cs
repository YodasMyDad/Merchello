using System.ComponentModel;

namespace Merchello.AI.Tools;

/// <summary>
/// Arguments for <see cref="GetProductTool"/>.
/// </summary>
public sealed record GetProductArgs(
    [property: Description("The GUID of the Merchello ProductRoot to retrieve.")]
    Guid ProductRootId,
    [property: Description("Optional Merchello store key (e.g. 'uk-store') or store GUID. Omit to use the active store.")]
    string? StoreKey = null);
