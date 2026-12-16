using System.ComponentModel;

namespace Merchello.AI.Tools;

/// <summary>
/// Arguments for <see cref="GetReturnTool"/>.
/// </summary>
public sealed record GetReturnArgs(
    [property: Description("The GUID of the Merchello return (RMA) to inspect.")]
    Guid ReturnId,
    [property: Description("Optional Merchello store key (e.g. 'uk-store') or store GUID. Omit to use the active store.")]
    string? StoreKey = null);
