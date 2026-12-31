namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Request to release an order that is on hold.
/// </summary>
public class ReleaseOrderHoldDto
{
    /// <summary>
    /// The <see cref="OrderHoldDto.Version"/> the person looked at. A newer hold is not released.
    /// </summary>
    public string HoldVersion { get; set; } = string.Empty;

    /// <summary>
    /// The <see cref="OrderHoldDto.Warnings"/> the person was shown. A new warning stops the release.
    /// </summary>
    public List<string> AcknowledgedWarnings { get; set; } = [];

    /// <summary>
    /// Why the order is released. Required, and shown to staff on the timeline.
    /// </summary>
    public string Reason { get; set; } = string.Empty;
}
