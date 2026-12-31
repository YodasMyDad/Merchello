using Merchello.Core.Fulfilment.Models;

namespace Merchello.Core.Fulfilment.Dtos;

/// <summary>
/// Request to update a fulfilment provider configuration.
/// </summary>
public class UpdateFulfilmentProviderDto
{
    /// <summary>
    /// Display name override
    /// </summary>
    public string? DisplayName { get; set; }

    /// <summary>
    /// Whether the provider is enabled
    /// </summary>
    public bool? IsEnabled { get; set; }

    /// <summary>
    /// Inventory sync mode
    /// </summary>
    public InventorySyncMode? InventorySyncMode { get; set; }

    /// <summary>
    /// Configuration values (key-value pairs)
    /// </summary>
    public Dictionary<string, string>? Configuration { get; set; }

    /// <summary>
    /// In a store: true uses the global settings, false uses the submitted ones, null decides from what was submitted.
    /// A store never mixes its own settings with the global ones
    /// </summary>
    public bool? UseGlobalConfiguration { get; set; }
}
