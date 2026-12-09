using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.FedEx.Models;

/// <summary>
/// Duties payor wrapper for FedEx customs clearance.
/// </summary>
public class FedExPayor
{
    [JsonPropertyName("responsibleParty")]
    public FedExResponsibleParty? ResponsibleParty { get; set; }
}
