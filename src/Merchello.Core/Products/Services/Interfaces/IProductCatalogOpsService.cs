using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Products.Services.Interfaces;

/// <summary>
/// Companion service for catalog operations: normalized tags, vendor autocomplete,
/// deep product cloning, cross-product bulk edits, and legacy ExtendedData backfill.
/// </summary>
public interface IProductCatalogOpsService
{
    Task<List<ProductTagDto>> GetTagsAsync(GetProductTagsParameters parameters, CancellationToken cancellationToken = default);

    Task<List<string>> GetVendorsAsync(GetProductVendorsParameters parameters, CancellationToken cancellationToken = default);

    Task<CrudResult<ProductRoot>> CloneProductAsync(CloneProductParameters parameters, CancellationToken cancellationToken = default);

    Task<CrudResult<BulkEditProductsResultDto>> BulkEditProductsAsync(BulkEditProductsParameters parameters, CancellationToken cancellationToken = default);

    Task<int> BackfillVendorAndTagsFromExtendedDataAsync(CancellationToken cancellationToken = default);
}
