using System.ComponentModel;

namespace Merchello.AI.Tools;

/// <summary>
/// Arguments for <see cref="GetDraftOrderTool"/>.
/// </summary>
public sealed record GetDraftOrderArgs(
    [property: Description("The GUID of the Merchello draft order / B2B quote to inspect.")]
    Guid DraftOrderId,
    [property: Description("Optional Merchello store key (e.g. 'uk-store') or store GUID. Omit to use the active store.")]
    string? StoreKey = null);
