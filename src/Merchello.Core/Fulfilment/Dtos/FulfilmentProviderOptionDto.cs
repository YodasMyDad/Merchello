namespace Merchello.Core.Fulfilment.Dtos;

/// <summary>
/// Simple DTO for fulfilment provider dropdown options.
/// </summary>
public class FulfilmentProviderOptionDto
{
    /// <summary>The configuration that is in effect in the current store.</summary>
    public Guid ConfigurationId { get; set; }

    /// <summary>
    /// The configuration to save on a warehouse or supplier. All stores share those, so this is the global configuration
    /// when there is one.
    /// </summary>
    public Guid SharedConfigurationId { get; set; }

    public required string DisplayName { get; set; }
    public required string ProviderKey { get; set; }
    public bool IsEnabled { get; set; }
}
