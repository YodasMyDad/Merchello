namespace Merchello.Core.DataSync.Dtos;

public class CommitDataSyncSessionDto
{
    /// <summary>
    /// True when a person has seen which values the file clears and which records it removes, and agrees. Otherwise they
    /// stay. Needs <see cref="ClearFingerprint"/>.
    /// </summary>
    public bool ClearBlankValues { get; set; }

    /// <summary>
    /// The <see cref="DataSyncDryRunPreviewDto.ClearFingerprint"/> of the preview that the person saw.
    /// </summary>
    public string? ClearFingerprint { get; set; }

    /// <summary>
    /// The <see cref="DataSyncSessionDto.Fingerprint"/> of the session that the person checked. When someone changed the
    /// session since then, the import does not start and the answer is 409. Without it, the session is imported as it is.
    /// </summary>
    public string? SessionFingerprint { get; set; }
}
