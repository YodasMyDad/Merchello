using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.FedEx.Models;

/// <summary>
/// Responsible party account reference for FedEx customs duties payment.
/// </summary>
public class FedExResponsibleParty
{
    [JsonPropertyName("accountNumber")]
    public FedExAccountNumber? AccountNumber { get; set; }
}
