using System.ComponentModel;

namespace Merchello.AI.Tools;

/// <summary>
/// Arguments for <see cref="GetGiftCardTool"/>.
/// </summary>
public sealed record GetGiftCardArgs(
    [property: Description("The GUID of the Merchello gift card to inspect.")]
    Guid GiftCardId,
    [property: Description("Optional Merchello store key (e.g. 'uk-store') or store GUID. Omit to use the active store.")]
    string? StoreKey = null);
