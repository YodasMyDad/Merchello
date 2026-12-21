namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Custom order status dropdown option for Orders List filtering.
/// </summary>
public class OrderFilterCustomStatusOptionDto
{
    public Guid Id { get; set; }
    public string Alias { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ColorHex { get; set; } = string.Empty;
}
