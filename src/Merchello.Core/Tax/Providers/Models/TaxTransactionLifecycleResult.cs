using Merchello.Core.Shared.Models;

namespace Merchello.Core.Tax.Providers.Models;

/// <summary>
/// Result returned by <see cref="Interfaces.ITaxTransactionLifecycleProvider"/> operations.
/// </summary>
public class TaxTransactionLifecycleResult : IResult
{
    /// <summary>
    /// Whether the lifecycle operation succeeded (including when intentionally skipped).
    /// </summary>
    public bool Success { get; init; }

    /// <summary>
    /// True when the operation was intentionally skipped (for example, transaction recording is disabled).
    /// </summary>
    public bool Skipped { get; init; }

    /// <summary>
    /// Provider-assigned transaction or reversal identifier, if returned.
    /// </summary>
    public string? TransactionId { get; init; }

    /// <summary>
    /// Error message when <see cref="Success"/> is false.
    /// </summary>
    public string? ErrorMessage { get; init; }

    /// <summary>
    /// True when the provider certainly recorded nothing, for example because it answered that the request is not valid.
    /// Leave it false after a timeout or a server error: Merchello then sends exactly the same request again.
    /// </summary>
    public bool IsRefused { get; init; }

    /// <summary>
    /// The tax that the provider itself works out for a recorded sale, when it knows. Staff get a note on the invoice when
    /// that is not what the customer paid.
    /// </summary>
    public decimal? ProviderTax { get; init; }

    public static TaxTransactionLifecycleResult Succeeded(string? transactionId = null) => new()
    {
        Success = true,
        Skipped = false,
        TransactionId = transactionId
    };

    public static TaxTransactionLifecycleResult Succeeded(string? transactionId, decimal? providerTax) => new()
    {
        Success = true,
        TransactionId = transactionId,
        ProviderTax = providerTax
    };

    public static TaxTransactionLifecycleResult NotApplicable() => new()
    {
        Success = true,
        Skipped = true
    };

    public static TaxTransactionLifecycleResult Failed(string errorMessage) => new()
    {
        Success = false,
        Skipped = false,
        ErrorMessage = errorMessage
    };

    public static TaxTransactionLifecycleResult Refused(string errorMessage) => new()
    {
        ErrorMessage = errorMessage,
        IsRefused = true
    };
}
