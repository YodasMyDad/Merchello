namespace Merchello.Automate.Triggers.Fulfilment;

public sealed class FulfilmentSubmissionFailedTriggerOutput
{
    public Guid OrderId { get; init; }
    public Guid InvoiceId { get; init; }
    public string InvoiceNumber { get; init; } = string.Empty;
    public string ProviderKey { get; init; } = string.Empty;
    public string ProviderName { get; init; } = string.Empty;
    public string ErrorMessage { get; init; } = string.Empty;
    public int RetryCount { get; init; }
}
