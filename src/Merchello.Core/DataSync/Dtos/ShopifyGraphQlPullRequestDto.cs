using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Dtos;

public class ShopifyGraphQlPullRequestDto
{
    public string StoreDomain { get; set; } = string.Empty;
    public string AccessToken { get; set; } = string.Empty;
    public DataSyncEntityType EntityType { get; set; } = DataSyncEntityType.Products;
    public bool IncludeArchived { get; set; } = true;
    public int? MaxItems { get; set; }
}
