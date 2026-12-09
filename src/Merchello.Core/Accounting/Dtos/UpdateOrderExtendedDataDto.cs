namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Request to update a single non-protected extended data property on an invoice/order.
/// </summary>
public class UpdateOrderExtendedDataDto
{
    public string Alias { get; set; } = string.Empty;
    public string? Value { get; set; }
}
