using System.ComponentModel.DataAnnotations.Schema;
using Merchello.Core.Shared.Providers;

namespace Merchello.Core.Fulfilment.Models;

/// <summary>
/// Configuration for a fulfilment provider instance.
/// </summary>
public class FulfilmentProviderConfiguration : ProviderConfiguration
{
    /// <summary>
    /// Inventory sync mode (Full or Delta)
    /// </summary>
    public InventorySyncMode InventorySyncMode { get; set; } = InventorySyncMode.Full;

    /// <summary>
    /// The global settings without their secrets, on a store row that uses them. The shipping method mapping of an order
    /// needs them. Set by the provider manager; not stored.
    /// </summary>
    [NotMapped]
    internal string? GlobalSettingsWithoutSecretsJson { get; set; }

    /// <summary>
    /// The ID that warehouses and suppliers use for this provider, because all stores share them: the global configuration
    /// when there is one. Set by the provider manager; not stored.
    /// </summary>
    [NotMapped]
    internal Guid? SharedConfigurationId { get; set; }
}
