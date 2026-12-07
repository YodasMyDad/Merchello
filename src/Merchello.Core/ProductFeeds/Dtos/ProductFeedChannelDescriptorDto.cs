namespace Merchello.Core.ProductFeeds.Dtos;

public class ProductFeedChannelDescriptorDto
{
    public string Alias { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string DefaultFormat { get; set; } = string.Empty;
    public List<ProductFeedFormatDescriptorDto> SupportedFormats { get; set; } = [];
    public bool SupportsPromotions { get; set; }
    public bool SupportsAutoDiscount { get; set; }
    public bool SupportsCustomLabels { get; set; } = true;
    public string CustomLabelsTitle { get; set; } = "Custom Labels";
    public string? CustomLabelsDescription { get; set; }
    public bool CustomLabelsSupportCustomKeys { get; set; }
    public bool AllowsArbitraryCustomAttributes { get; set; }
    public List<ProductFeedAttributeDescriptorDto> AllowedCustomAttributes { get; set; } = [];
}
