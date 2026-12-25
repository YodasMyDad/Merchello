namespace Merchello.Core.DataSync.Services.Parameters;

public class CommitDataSyncSessionParameters
{
    public required Guid SessionId { get; init; }
    public string? RequestedByUserId { get; init; }
    public string? RequestedByUserName { get; init; }

    /// <summary>
    /// True when a person has seen which values the file clears and which records it removes, and agrees. Otherwise they
    /// stay. Needs <see cref="ClearFingerprint"/>.
    /// </summary>
    public bool ClearBlankValues { get; init; }

    /// <summary>
    /// The fingerprint of the preview that the person saw.
    /// </summary>
    public string? ClearFingerprint { get; init; }
}
