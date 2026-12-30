namespace Merchello.Core.DraftOrders.Services.Parameters;

/// <summary>
/// Catalogue prices that staff want to put in a draft order.
/// </summary>
public class ConvertPricesForDraftOrderParameters
{
    public required Guid DraftOrderId { get; init; }

    /// <summary>The currency of <see cref="Prices"/>.</summary>
    public required string CurrencyCode { get; init; }

    public required IReadOnlyList<decimal> Prices { get; init; }
}
