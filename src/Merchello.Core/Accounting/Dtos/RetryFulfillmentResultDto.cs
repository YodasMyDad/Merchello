namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Result payload for retrying a failed fulfilment submission.
/// </summary>
public class RetryFulfillmentResultDto
{
    public Guid OrderId { get; set; }
    public bool Submitted { get; set; }
    public bool AlreadySubmitted { get; set; }
    public string Message { get; set; } = string.Empty;
    public string? FulfilmentProviderReference { get; set; }
}
