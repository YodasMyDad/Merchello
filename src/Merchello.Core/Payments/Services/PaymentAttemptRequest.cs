namespace Merchello.Core.Payments.Services;

/// <summary>
/// A request to ask a gateway for one payment.
/// </summary>
internal sealed record PaymentAttemptRequest
{
    public required Guid InvoiceId { get; init; }

    public required string ProviderAlias { get; init; }

    /// <summary>From <see cref="PaymentAttempts.GetKey"/> or <see cref="PaymentAttempts.GetDerivedKey"/>.</summary>
    public required string Key { get; init; }

    /// <summary>Whether the client sent the key. A derived key can also belong to a second try with the same token.</summary>
    public bool IsClientKey { get; init; }

    /// <summary>The shopper already paid at the gateway, and this only finds out how it ended. Never refused.</summary>
    public bool IsConfirmation { get; init; }

    /// <summary>A charge on top of an order that is already paid. It is not stopped by other payments and stops none.</summary>
    public bool IsExtraCharge { get; init; }

    /// <summary>
    /// The shopper's browser is about to confirm this payment at the gateway without the server. The first of
    /// <see cref="References"/> is its gateway ID.
    /// </summary>
    public bool IsConfirmedInBrowser { get; init; }

    /// <summary>The gateway IDs this request names, to find an attempt that was made with another key.</summary>
    public IReadOnlyList<string?> References { get; init; } = [];
}
