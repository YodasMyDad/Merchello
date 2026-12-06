namespace Merchello.Core.Protocols.Models;

/// <summary>
/// Persisted buyer consent purpose decision (UCP buyer_consent extension).
/// </summary>
public class ProtocolConsentPurposeData
{
    public bool Granted { get; set; }

    public string Source { get; set; } = "business";

    public Dictionary<string, ProtocolConsentSegmentData>? Segments { get; set; }
}
