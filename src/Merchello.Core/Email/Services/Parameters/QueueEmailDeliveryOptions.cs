using Merchello.Core.Email.Attachments;

namespace Merchello.Core.Email.Services.Parameters;

/// <summary>
/// Options for queueing an email delivery with additional attachments, empty plain-text body mode,
/// or fail-fast attachment handling.
/// </summary>
public class QueueEmailDeliveryOptions
{
    public Guid? EntityId { get; init; }
    public string? EntityType { get; init; }
    public string? ToOverride { get; init; }
    public bool SuppressReviewAfs { get; init; }
    public bool UseEmptyPlainTextBody { get; init; }
    public IReadOnlyList<EmailAttachmentResult>? AdditionalAttachments { get; init; }
    public bool FailOnAttachmentError { get; init; }
}
