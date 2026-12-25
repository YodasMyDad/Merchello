using Merchello.Core.Payments.Models;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// The permission to ask the gateway about one payment attempt, or the reason why not.
/// </summary>
internal sealed record PaymentAttemptClaim
{
    public required Guid InvoiceId { get; init; }

    /// <summary>The attempt, or null when nothing is recorded because there is no open invoice.</summary>
    public PaymentAttempt? Attempt { get; init; }

    /// <summary>What was known before this request, or null for a new attempt.</summary>
    public PaymentAttempt? Before { get; init; }

    /// <summary>The gateway IDs of a payment that the shopper already made, when this only finds out how it ended.</summary>
    public IReadOnlyList<string?> Confirms { get; init; } = [];

    /// <summary>Whether this request made the order wait. Then it must end that wait when nothing was charged.</summary>
    public bool StartedTheWait { get; init; }

    /// <summary>Why the gateway must not be asked, or null.</summary>
    public PaymentResult? Refusal { get; init; }

    /// <summary>The invoice the gateway knows the payment by.</summary>
    public Guid GatewayInvoiceId => Attempt?.GatewayInvoiceId ?? InvoiceId;
}
