namespace Merchello.Core.Protocols.Models;

/// <summary>
/// Persisted buyer consent segment decision under a consent purpose (UCP buyer_consent extension).
/// </summary>
public class ProtocolConsentSegmentData
{
    public bool Granted { get; set; }

    public string Source { get; set; } = "business";
}
