using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Dtos;

public class SaveProductBundleConfigDto
{
    public bool IsBundle { get; set; }
    public BundleFulfilmentMode FulfilmentMode { get; set; } = BundleFulfilmentMode.PrePacked;
    public List<ProductBundleComponentInputDto> Components { get; set; } = [];
}
