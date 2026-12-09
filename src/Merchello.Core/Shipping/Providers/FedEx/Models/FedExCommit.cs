using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.FedEx.Models;

public class FedExCommit
{
    [JsonPropertyName("dateDetail")]
    public FedExDateDetail? DateDetail { get; set; }

    [JsonPropertyName("transitDays")]
    [JsonConverter(typeof(FedExTransitDaysJsonConverter))]
    public FedExTransitDays? TransitDays { get; set; }

    [JsonPropertyName("transitTime")]
    public string? TransitTime { get; set; }

    [JsonPropertyName("label")]
    public string? Label { get; set; }

    [JsonPropertyName("commitMessageDetails")]
    public string? CommitMessageDetails { get; set; }
}
