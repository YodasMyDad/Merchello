namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Payment provider dropdown option for Orders List filtering.
/// </summary>
public class OrderFilterProviderOptionDto
{
    public string Alias { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
}
