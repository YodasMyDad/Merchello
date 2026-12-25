using Merchello.Core.Tax.Providers.Models;

namespace Merchello.Core.Tax.Services;

/// <summary>
/// A request to the tax provider, with everything that is needed to send exactly the same one again. Addresses, the
/// customer and the reason are not in it: no provider compares those, so they come from the invoice.
/// </summary>
internal sealed record TaxProviderRequest
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public required TaxProviderRequestKind Kind { get; init; }

    /// <summary>What the staff notes call it, for example "a refund".</summary>
    public required string Subject { get; init; }

    /// <summary>The calculation or transaction to record, void or return.</summary>
    public string? TransactionId { get; init; }

    /// <summary>The new sale, or the one that <see cref="Amount"/> is returned on.</summary>
    public RecordedTaxSale? Sale { get; init; }

    /// <summary>Takes the sale back because the invoice was cancelled.</summary>
    public bool IsCancellation { get; init; }

    public decimal NetSubTotal { get; init; }

    public List<TaxTransactionLifecycleLineItem> LineItems { get; init; } = [];

    public string? Fingerprint { get; init; }

    /// <summary>The provider has no calculation of the sale, see <see cref="TaxTransactionCommitRequest"/>.</summary>
    public bool IsTaxCollectedWithoutProvider { get; init; }

    /// <summary>The number of the version that replaces a voided sale.</summary>
    public int Revision { get; init; }

    /// <summary>Our reference of a return, or the suffix of the reference of a void.</summary>
    public string? Reference { get; init; }

    public DateTime DateUtc { get; init; }

    public decimal Amount { get; init; }

    public decimal Tax { get; init; }

    public decimal Shipping { get; init; }

    public bool IsFullReturn { get; init; }

    public decimal ReturnedBefore { get; init; }

    /// <summary>What the return is remembered by: the refund payment, or the invoice for the rest at a cancellation.</summary>
    public string? ReturnKey { get; init; }

    /// <summary>Parts of the refund that failed while there was no answer. The return is for them too.</summary>
    public List<string> FailedPartKeys { get; init; } = [];

    /// <summary>
    /// The order changed while the provider worked on this. That change sent nothing, so the rest is sent after the answer.
    /// </summary>
    public bool HasOrderChanged { get; init; }
}
