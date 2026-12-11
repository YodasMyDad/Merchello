using System.ComponentModel;

namespace Merchello.AI.Tools;

/// <summary>
/// Optional store-scoping arguments for Merchello AI tools that otherwise take no required parameters.
/// </summary>
public sealed record StoreScopedToolArgs(
    [property: Description("Optional Merchello store key (e.g. 'uk-store') or store GUID. Omit to use the active store.")]
    string? StoreKey = null);
