using System.ComponentModel;

namespace Merchello.AI.Tools;

/// <summary>
/// Arguments for <see cref="GetOrderTool"/>.
/// </summary>
public sealed record GetOrderArgs(
    [property: Description("The GUID of the Merchello Invoice to inspect.")]
    Guid InvoiceId,
    [property: Description("Optional Merchello store key (e.g. 'uk-store') or store GUID. Omit to use the active store.")]
    string? StoreKey = null);
