namespace Merchello.Core.ProductFeeds.Dtos;

public class ProductFeedMetadataDto
{
    public List<ProductFeedChannelDescriptorDto> Channels { get; set; } = [];
    public List<ProductFeedResolverDescriptorDto> Resolvers { get; set; } = [];
}
