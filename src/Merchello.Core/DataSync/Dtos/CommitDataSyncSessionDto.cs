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
}
