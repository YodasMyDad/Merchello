namespace Merchello.Core.Discounts.Dtos;

public class DiscountRuleProviderDto
{
    public string Alias { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool IsLineItemRule { get; set; }
    public List<string> SettingKeys { get; set; } = [];
}
