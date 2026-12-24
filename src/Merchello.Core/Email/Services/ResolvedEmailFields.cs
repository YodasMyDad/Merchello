namespace Merchello.Core.Email.Services;

internal sealed class ResolvedEmailFields
{
    public required string To { get; init; }
    public string? Cc { get; init; }
    public string? Bcc { get; init; }
    public string? From { get; init; }
    public string? ReplyTo { get; init; }
    public required string Subject { get; init; }

    /// <summary>
    /// The subject as it is stored and shown to staff: the same, but with secret values hidden.
    /// </summary>
    public required string StoredSubject { get; init; }
}
