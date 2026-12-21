namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Warehouse dropdown option for Orders List filtering.
/// </summary>
public class OrderFilterWarehouseOptionDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
}
