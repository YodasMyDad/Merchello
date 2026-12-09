namespace Merchello.Core.Payments.Providers.Mollie.Models;

/// <summary>
/// Itemized order line object for Mollie Payments API v2 (required for Klarna payments).
/// </summary>
internal sealed class MolliePaymentLine
{
    public string? Type { get; set; }

    public required string Description { get; set; }

    public int Quantity { get; set; } = 1;

    public required MollieAmount UnitPrice { get; set; }

    public required MollieAmount TotalAmount { get; set; }

    public string? VatRate { get; set; }

    public MollieAmount? VatAmount { get; set; }

    public string? Sku { get; set; }
}
