using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Fulfilment.Models;

/// <summary>
/// Status update received from a fulfilment provider.
/// </summary>
public record FulfilmentStatusUpdate
{
    public required string ProviderReference { get; init; }
    public required string ProviderStatus { get; init; }
    public required OrderStatus MappedStatus { get; init; }
    public DateTime StatusDate { get; init; } = DateTime.UtcNow;
    public string? ErrorMessage { get; init; }
    public Dictionary<string, object> ExtendedData { get; init; } = [];

    /// <summary>
    /// The Merchello order ID, when the provider sends it back. An update for an order that does not exist here is then
    /// ignored instead of refused.
    /// </summary>
    public Guid? OrderId { get; init; }

    public Guid? ProviderConfigurationId { get; init; }
    public string? ProviderKey { get; init; }
}
