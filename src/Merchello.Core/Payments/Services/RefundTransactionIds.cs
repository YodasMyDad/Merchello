namespace Merchello.Core.Payments.Services;

/// <summary>
/// The IDs of refunds that came without one from the gateway.
/// </summary>
internal static class RefundTransactionIds
{
    private const string MadeUpPrefix = "WH-REFUND-";

    /// <summary>
    /// Makes an ID for a refund that the gateway gave none for.
    /// </summary>
    /// <param name="reference">What the gateway did give, or null.</param>
    internal static string MakeUp(string? reference = null) =>
        MadeUpPrefix + (string.IsNullOrWhiteSpace(reference) ? Guid.NewGuid().ToString("N").ToUpperInvariant() : reference);

    /// <summary>
    /// Whether the gateway does not know this ID, so that its events about the refund have another one.
    /// </summary>
    internal static bool IsMadeUp(string? transactionId) =>
        string.IsNullOrWhiteSpace(transactionId) || transactionId.StartsWith(MadeUpPrefix, StringComparison.Ordinal);
}
