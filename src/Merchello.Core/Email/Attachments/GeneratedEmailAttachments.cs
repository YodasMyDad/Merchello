namespace Merchello.Core.Email.Attachments;

/// <summary>
/// The attachments that were generated, and the names of those that should have been there but could not be created.
/// </summary>
internal sealed class GeneratedEmailAttachments : List<EmailAttachmentResult>
{
    public List<string> FailedNames { get; } = [];
}
