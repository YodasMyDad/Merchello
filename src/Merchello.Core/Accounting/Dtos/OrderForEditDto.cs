namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Order data for editing
/// </summary>
public class OrderForEditDto
{
    public Guid Id { get; set; }
    public string Status { get; set; } = string.Empty;
    public bool CanEdit { get; set; } = true;
    public bool HasShipments { get; set; }
    public string? CannotEditReason { get; set; }
    public decimal ShippingCost { get; set; }
    public string? ShippingMethodName { get; set; }
    public List<LineItemForEditDto> LineItems { get; set; } = [];
}

