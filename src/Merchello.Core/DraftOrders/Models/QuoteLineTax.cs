namespace Merchello.Core.DraftOrders.Models;

/// <summary>The tax of one line as the merchant quoted it.</summary>
/// <param name="Rate">The tax rate in percent.</param>
/// <param name="IsTaxable">Whether the line is taxable.</param>
internal sealed record QuoteLineTax(decimal Rate, bool IsTaxable);
