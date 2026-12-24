using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// What is known about a <see cref="PaymentAttempt"/>. The table of all changes is under "Payment attempts" in
/// docs/internal/subsystems/checkout-and-payments.md.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<PaymentAttemptState>))]
internal enum PaymentAttemptState
{
    /// <summary>The gateway has been asked and has not answered yet. It stays so when the server stops here.</summary>
    Sent,

    /// <summary>The shopper has to pass a check, such as 3D Secure. No money was taken.</summary>
    NeedsAction,

    /// <summary>Nobody knows whether the shopper was charged.</summary>
    Unknown,

    /// <summary>The gateway accepted the payment and confirms it later.</summary>
    Pending,

    /// <summary>As <see cref="Unknown"/>, and asking again cannot help. Only staff can find out.</summary>
    Unsettled,

    /// <summary>The money arrived and is recorded.</summary>
    Paid,

    /// <summary>The gateway said that no money was taken, or gave all of it back.</summary>
    Failed
}
