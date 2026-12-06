namespace Merchello.Core.Settings.Models;

/// <summary>
/// Controls backoffice complexity and default single-location vs multi-warehouse behavior.
/// </summary>
public enum StoreMode
{
    /// <summary>
    /// Single managed shipping location with simplified stock and fulfilment UI.
    /// Split shipments per order remain fully supported.
    /// </summary>
    Simple = 0,

    /// <summary>
    /// Full enterprise mode with multiple warehouses, suppliers, and 3PL fulfilment providers.
    /// </summary>
    Advanced = 1
}
