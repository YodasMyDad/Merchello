namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// What a manual order would cost.
/// </summary>
public class ManualOrderTotalsDto
{
    public string CurrencyCode { get; set; } = string.Empty;

    /// <summary>The items, on the store's terms (see <see cref="PricesIncludeTax"/>).</summary>
    public decimal SubTotal { get; set; }

    public decimal Shipping { get; set; }

    public decimal Tax { get; set; }

    public decimal Total { get; set; }

    /// <summary>Whether the prices of the items contain tax.</summary>
    public bool PricesIncludeTax { get; set; }

    /// <summary>
    /// The tax service that works out the tax when the order is made. It was not asked: <see cref="Tax"/> uses the tax
    /// rates of the store. Null when the store has no such service.
    /// </summary>
    public string? TaxServiceName { get; set; }
}
