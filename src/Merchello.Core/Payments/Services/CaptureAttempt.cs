using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// One capture of an authorised payment, with everything that was retried of it. It uses the states of
/// <see cref="PaymentAttempt"/>, but is kept apart: a capture never makes the shopper wait.
/// </summary>
internal sealed record CaptureAttempt
{
    public required Guid PaymentId { get; init; }

    /// <summary>The key of the caller, or null.</summary>
    public string? Key { get; init; }

    /// <summary>
    /// The key the gateway gets. A capture that surely took nothing gets a new one the next time: gateways also remember
    /// errors, and would repeat them for the same key.
    /// </summary>
    public required string GatewayKey { get; init; }

    /// <summary>How many captures of this payment were started, this one included.</summary>
    public required int Number { get; init; }

    public required decimal Amount { get; init; }

    /// <summary>The gateway gets the amount. Not when everything is captured and nobody typed one.</summary>
    public bool SendsAmount { get; init; }

    public required PaymentAttemptState State { get; init; }

    /// <summary>When the gateway was first asked.</summary>
    public required DateTime StartedUtc { get; init; }

    /// <summary>When the gateway was last asked to capture. Looking it up does not count.</summary>
    public required DateTime SentUtc { get; init; }

    /// <summary>The gateway has said how much it captured, so it can be asked and this capture is not sent again.</summary>
    public bool IsLookedUp { get; init; }

    /// <summary>Why it is closed although it had no clear answer.</summary>
    public string? ClosedBecause { get; init; }

    /// <summary>The gateway's ID of the authorisation when it was closed for <see cref="ClosedBecause"/>.</summary>
    public string? AuthorizationId { get; init; }

    /// <summary>Money may have been taken that is not on the payment yet.</summary>
    [JsonIgnore]
    public bool IsOpen => State is PaymentAttemptState.Sent or PaymentAttemptState.Unknown or PaymentAttemptState.Pending;

    /// <summary>Whether nothing was sent to the gateway between reading the two.</summary>
    internal bool IsSameRequest(CaptureAttempt other) => GatewayKey == other.GatewayKey && SentUtc == other.SentUtc;
}
