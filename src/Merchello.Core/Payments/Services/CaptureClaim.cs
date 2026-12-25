using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// The permission to capture an authorised payment, or the reason why not.
/// </summary>
internal sealed record CaptureClaim
{
    /// <summary>The capture, or null when nothing is sent to the gateway.</summary>
    public CaptureAttempt? Attempt { get; init; }

    /// <summary>An earlier capture that gave no clear answer. The gateway is asked about it first.</summary>
    public CaptureAttempt? Before { get; init; }

    /// <summary>What to capture.</summary>
    public decimal Amount { get; init; }

    /// <summary>The earlier capture is still what is asked for, so it may be sent again with its own key.</summary>
    public bool CanRepeat { get; init; }

    /// <summary>The earlier capture is sent again with its own key.</summary>
    public bool IsRepeat { get; init; }

    /// <summary>Why nothing is captured, in words for staff.</summary>
    public string? Refusal { get; init; }

    /// <summary>What staff should know although the capture goes on.</summary>
    public string? Warning { get; init; }

    /// <summary>The same request was made before: this is the payment it captured or is still capturing.</summary>
    public Payment? Repeated { get; init; }
}
