using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Security.Authorization;
using Umbraco.Cms.Core.Services;

namespace Merchello.Controllers;

[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class ProductsApiController(
    IProductService productService,
    IProductTypeService productTypeService,
    IProductCollectionService productCollectionService,
    IGoogleShoppingCategoryService googleShoppingCategoryService,
    IShippingService shippingService,
    IContentTypeService contentTypeService,
    IDataTypeService dataTypeService,
    IOptions<MerchelloSettings> merchelloSettings,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IProductBundleService? productBundleService = null,
    IMerchelloPermissionEvaluator? permissionEvaluator = null,
    IBackOfficeSecurityAccessor? backOfficeSecurityAccessor = null,
    IAuthorizationHelper? authorizationHelper = null,
    IProductCatalogOpsService? productCatalogOpsService = null,
    ISmartCollectionService? smartCollectionService = null,
    IMediaUrlResolver? mediaUrlResolver = null,
    IMerchelloMultiStoreService? multiStoreService = null) : MerchelloApiControllerBase
{
    private readonly MerchelloSettings _settings = merchelloSettings.Value;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;

    private Task<bool> CanMutateGlobalCatalogAsync(CancellationToken ct) =>
        GlobalResourceAuthorizationHelper.CanMutateGlobalResourceAsync(
            permissionEvaluator,
            backOfficeSecurityAccessor,
            multiStoreService,
            authorizationHelper,
            User,
            ct);
    #region Product Detail Endpoints

    /// <summary>
    /// Gets a full product root with all variants, options, and details
    /// </summary>
    [HttpGet("products/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<ProductRootDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetProductDetail(Guid id, CancellationToken ct)
    {
        var product = await productService.GetProductRootWithDetails(id, ct);
        if (product == null)
        {
            return NotFound();
        }
        return Ok(product);
    }

    /// <summary>
    /// Returns Google Shopping categories for autocomplete, resolved by store default country with US fallback.
    /// </summary>
    [HttpGet("products/google-shopping-categories")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<GoogleShoppingCategoryResultDto>(StatusCodes.Status200OK)]
    public async Task<GoogleShoppingCategoryResultDto> GetGoogleShoppingCategories(
        [FromQuery] string? query,
        [FromQuery] string? countryCode,
        [FromQuery] int limit = 25,
        CancellationToken ct = default)
    {
        return await googleShoppingCategoryService.GetCategoriesAsync(
            new GetGoogleShoppingCategoriesParameters
            {
                Query = query,
                CountryCode = countryCode,
                Limit = limit
            },
            ct);
    }

    /// <summary>
    /// Creates a new product root with a default variant
    /// </summary>
    [HttpPost("products")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<ProductRootDetailDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateProduct([FromBody] CreateProductRootDto request, CancellationToken ct)
    {
        var result = await productService.CreateProductRoot(request, ct);
        if (CrudErrors(result) is { } error) return error;

        var detail = await productService.GetProductRootWithDetails(result.ResultObject!.Id, ct);
        return CreatedAtAction(nameof(GetProductDetail), new { id = result.ResultObject!.Id }, detail);
    }

    /// <summary>
    /// Updates an existing product root
    /// </summary>
    [HttpPut("products/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<ProductRootDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> UpdateProduct(Guid id, [FromBody] UpdateProductRootDto request, CancellationToken ct)
    {
        var result = await productService.UpdateProductRoot(id, request, ct);
        if (CrudErrors(result) is { } error) return error;

        var detail = await productService.GetProductRootWithDetails(id, ct);
        return Ok(detail);
    }

    /// <summary>
    /// Deletes a product root and all its variants
    /// </summary>
    [HttpDelete("products/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogDelete)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteProduct(Guid id, CancellationToken ct)
    {
        var result = await productService.DeleteProductRoot(id, ct);
        if (CrudError(result) is { } error) return error;
        return NoContent();
    }

    /// <summary>
    /// Deep-clones a product root (options, variants, packages, warehouse links, collections, tags, filters, media)
    /// into a new Draft product with unique SKUs and URL slugs.
    /// </summary>
    [HttpPost("products/{id:guid}/clone")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<ProductRootDetailDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CloneProduct(Guid id, [FromBody] CloneProductDto? request, CancellationToken ct)
    {
        if (productCatalogOpsService == null)
        {
            return BadRequest("Product catalog operations service is unavailable.");
        }

        var cloneRequest = request ?? new CloneProductDto();
        var result = await productCatalogOpsService.CloneProductAsync(
            new CloneProductParameters
            {
                SourceProductRootId = id,
                NewRootName = cloneRequest.NewRootName,
                SkuSuffix = cloneRequest.SkuSuffix,
                ZeroStock = cloneRequest.ZeroStock,
                CopyMedia = cloneRequest.CopyMedia,
                CopyCollections = cloneRequest.CopyCollections,
                CopyTags = cloneRequest.CopyTags,
                CopyFilters = cloneRequest.CopyFilters,
                CopyPackages = cloneRequest.CopyPackages,
                ActorName = ResolveActorName()
            },
            ct);

        if (CrudErrors(result) is { } error) return error;

        var detail = await productService.GetProductRootWithDetails(result.ResultObject!.Id, ct);
        return CreatedAtAction(nameof(GetProductDetail), new { id = result.ResultObject!.Id }, detail);
    }

    private string? ResolveActorName()
    {
        var currentUser = backOfficeSecurityAccessor?.BackOfficeSecurity?.CurrentUser;
        return currentUser?.Name ?? currentUser?.Username ?? User?.Identity?.Name;
    }

    /// <summary>
    /// Applies bulk changes (status, vendor, tax group, price/compare-at adjustments, tags, collections, warehouses)
    /// across multiple products in a single operation.
    /// </summary>
    [HttpPost("products/bulk-edit")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<BulkEditProductsResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> BulkEditProducts([FromBody] BulkEditProductsDto request, CancellationToken ct)
    {
        if (productCatalogOpsService == null)
        {
            return BadRequest("Product catalog operations service is unavailable.");
        }

        var result = await productCatalogOpsService.BulkEditProductsAsync(
            new BulkEditProductsParameters { Request = request },
            ct);

        if (CrudErrors(result) is { } error) return error;
        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Returns product tags with usage counts for autocomplete and filtering.
    /// </summary>
    [HttpGet("products/tags")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<List<ProductTagDto>>(StatusCodes.Status200OK)]
    public async Task<List<ProductTagDto>> GetProductTags(
        [FromQuery] string? search = null,
        [FromQuery] int limit = 50,
        CancellationToken ct = default)
    {
        if (productCatalogOpsService == null)
        {
            return [];
        }

        return await productCatalogOpsService.GetTagsAsync(
            new GetProductTagsParameters
            {
                Search = search,
                Limit = Math.Clamp(limit, 1, 200)
            },
            ct);
    }

    /// <summary>
    /// Returns distinct product vendors for autocomplete and filtering.
    /// </summary>
    [HttpGet("products/vendors")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<List<string>>(StatusCodes.Status200OK)]
    public async Task<List<string>> GetProductVendors(
        [FromQuery] string? search = null,
        [FromQuery] int limit = 50,
        CancellationToken ct = default)
    {
        if (productCatalogOpsService == null)
        {
            return [];
        }

        return await productCatalogOpsService.GetVendorsAsync(
            new GetProductVendorsParameters
            {
                Search = search,
                Limit = Math.Clamp(limit, 1, 200)
            },
            ct);
    }

    #endregion

    #region Variant Endpoints

    /// <summary>
    /// Gets a specific variant by product root ID and variant ID
    /// </summary>
    [HttpGet("products/{productRootId:guid}/variants/{variantId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<ProductVariantDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetVariant(Guid productRootId, Guid variantId, CancellationToken ct)
    {
        var variant = await productService.GetVariant(productRootId, variantId, ct);
        if (variant == null)
        {
            return NotFound();
        }

        var lowStockThreshold = await GetLowStockThresholdAsync(ct);
        return Ok(MapToVariantDto(variant, lowStockThreshold));
    }

    /// <summary>
    /// Updates a specific variant
    /// </summary>
    [HttpPut("products/{productRootId:guid}/variants/{variantId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<ProductVariantDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> UpdateVariant(Guid productRootId, Guid variantId, [FromBody] UpdateVariantDto request, CancellationToken ct)
    {
        var result = await productService.UpdateVariant(productRootId, variantId, request, ct);
        var stockConflicts = result.Messages.OfType<StockConflictMessage>().Select(m => m.Conflict).ToList();
        if (stockConflicts.Count > 0)
        {
            return BadRequest(new { errors = result.Messages.Select(m => m.Message).ToList(), stockConflicts });
        }

        if (CrudErrors(result) is { } error) return error;

        var reloaded = await productService.GetVariant(productRootId, variantId, ct) ?? result.ResultObject!;
        var lowStockThreshold = await GetLowStockThresholdAsync(ct);
        return Ok(MapToVariantDto(reloaded, lowStockThreshold));
    }

    /// <summary>
    /// Sets a variant as the default for the product
    /// </summary>
    [HttpPut("products/{productRootId:guid}/variants/{variantId:guid}/set-default")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SetDefaultVariant(Guid productRootId, Guid variantId, CancellationToken ct)
    {
        var result = await productService.SetDefaultVariant(variantId, ct);
        if (CrudError(result) is { } error) return error;
        return NoContent();
    }

    /// <summary>
    /// Gets product variants by their IDs. Used by property editors to verify existence
    /// and load display data for selected products. Returns lookup results with a 'found' flag
    /// to detect deleted products.
    /// </summary>
    [HttpPost("products/variants/by-ids")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogReadOrOrdersRead)]
    [ProducesResponseType<List<VariantLookupDto>>(StatusCodes.Status200OK)]
    public async Task<List<VariantLookupDto>> GetVariantsByIds([FromBody] List<Guid> variantIds, CancellationToken ct)
        => await productService.GetVariantLookupsAsync(variantIds, ct);

    #endregion

    #region Shipping Exclusions Endpoints

    /// <summary>
    /// Gets available shipping options for a product with exclusion status.
    /// </summary>
    [HttpGet("products/{productRootId:guid}/shipping-options")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<List<ShippingOptionExclusionDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetProductShippingOptions(
        Guid productRootId,
        CancellationToken ct)
    {
        var options = await productService.GetAvailableShippingOptionsAsync(productRootId, ct);
        if (options == null) return NotFound();
        return Ok(options);
    }

    /// <summary>
    /// Updates shipping exclusions for all variants (bulk mode).
    /// </summary>
    [HttpPut("products/{productRootId:guid}/shipping-exclusions")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateProductShippingExclusions(
        Guid productRootId,
        [FromBody] UpdateShippingExclusionsDto request,
        CancellationToken ct)
    {
        var result = await productService.UpdateProductRootExcludedShippingOptionsAsync(
            productRootId,
            request.ExcludedShippingOptionIds,
            ct);

        if (CrudError(result) is { } error) return error;
        return NoContent();
    }

    /// <summary>
    /// Excludes or allows single shipping options for all variants, or for one variant. Other exclusions are kept.
    /// </summary>
    [HttpPatch("products/{productRootId:guid}/shipping-exclusions")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ChangeShippingExclusions(
        Guid productRootId,
        [FromBody] ChangeShippingExclusionsDto request,
        CancellationToken ct)
    {
        var result = await productService.ChangeShippingExclusionsAsync(
            new ChangeShippingExclusionsParameters
            {
                ProductRootId = productRootId,
                VariantId = request.VariantId,
                ExcludeShippingOptionIds = request.ExcludeShippingOptionIds,
                AllowShippingOptionIds = request.AllowShippingOptionIds
            },
            ct);

        if (CrudError(result) is { } error) return error;
        return NoContent();
    }

    /// <summary>
    /// Updates shipping exclusions for a specific variant.
    /// </summary>
    [HttpPut("products/{productRootId:guid}/variants/{variantId:guid}/shipping-exclusions")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateVariantShippingExclusions(
        Guid productRootId,
        Guid variantId,
        [FromBody] UpdateShippingExclusionsDto request,
        CancellationToken ct)
    {
        var result = await productService.UpdateVariantExcludedShippingOptions(
            variantId,
            request.ExcludedShippingOptionIds,
            ct);

        if (CrudError(result) is { } error) return error;
        return NoContent();
    }

    /// <summary>
    /// Gets fulfillment options for a product variant to a destination.
    /// Returns the best warehouse that can fulfill based on priority, region eligibility, and stock.
    /// Used by product picker modal to determine shipping eligibility in a single API call.
    /// </summary>
    [HttpGet("products/variants/{variantId:guid}/fulfillment-options")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogReadOrOrdersRead)]
    [ProducesResponseType<ProductFulfillmentOptionsDto>(StatusCodes.Status200OK)]
    public async Task<ProductFulfillmentOptionsDto> GetFulfillmentOptionsForProduct(
        Guid variantId,
        [FromQuery] GetFulfillmentOptionsQuery query,
        CancellationToken ct = default)
    {
        return await shippingService.GetFulfillmentOptionsForProductAsync(
            variantId,
            query.DestinationCountryCode,
            query.DestinationStateCode,
            ct);
    }

    /// <summary>
    /// Gets the default fulfilling warehouse for a product variant based on priority and stock.
    /// Used when no destination address is known (e.g., browsing products before checkout).
    /// Unlike fulfillment-options endpoint, this does NOT check region serviceability.
    /// </summary>
    [HttpGet("products/variants/{variantId:guid}/default-warehouse")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogReadOrOrdersRead)]
    [ProducesResponseType<ProductFulfillmentOptionsDto>(StatusCodes.Status200OK)]
    public async Task<ProductFulfillmentOptionsDto> GetDefaultFulfillingWarehouse(
        Guid variantId,
        CancellationToken ct = default)
    {
        return await shippingService.GetDefaultFulfillingWarehouseAsync(variantId, ct);
    }

    /// <summary>
    /// Calculates the total price for a variant with selected add-ons.
    /// Backend-calculated to ensure proper currency handling.
    /// Used by product picker modal to show price preview during addon selection.
    /// </summary>
    [HttpPost("products/variants/{variantId:guid}/preview-addon-price")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogReadOrOrdersRead)]
    [ProducesResponseType<AddonPricePreviewDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> PreviewAddonPrice(
        Guid variantId,
        [FromBody] AddonPricePreviewRequestDto request,
        CancellationToken ct = default)
    {
        var result = await productService.PreviewAddonPriceAsync(variantId, request, ct);
        if (result == null)
        {
            return NotFound();
        }
        return Ok(result);
    }

    #endregion

    #region Options Endpoints

    /// <summary>
    /// Saves all product options (creates new, updates existing, deletes removed). The list must be complete: an option or
    /// value that is not in it is deleted with its variants, also when somebody added it after the caller loaded the product.
    /// </summary>
    [HttpPut("products/{productRootId:guid}/options")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<List<ProductOptionDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SaveOptions(Guid productRootId, [FromBody] List<SaveProductOptionDto> options, CancellationToken ct)
    {
        var result = await productService.SaveProductOptions(productRootId, options, ct);
        if (CrudErrors(result) is { } error) return error;

        return Ok(result.ResultObject!.Select(MapToOptionDto).ToList());
    }

    #endregion

    #region Product List Endpoints

    [HttpGet("products")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<ProductPageDto>(StatusCodes.Status200OK)]
    public async Task<ProductPageDto> GetProducts([FromQuery] ProductQueryDto query, CancellationToken ct)
    {
        var lowStockThreshold = await GetLowStockThresholdAsync(ct);
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 200);

        var parameters = new ProductQueryParameters
        {
            CurrentPage = page,
            AmountPerPage = pageSize,
            ProductTypeKey = query.ProductTypeId,
            Search = query.Search,
            Vendor = query.Vendor,
            Tag = query.Tag,
            AvailabilityFilter = MapAvailabilityFilter(query.Availability),
            StockStatusFilter = MapStockStatusFilter(query.StockStatus),
            Status = MapStatusFilter(query.Status),
            LowStockThreshold = lowStockThreshold,
            OrderBy = MapOrderBy(query.SortBy, query.SortDir),
            // Restrict catalog-filter bypass strictly to verified Umbraco Administrators
            IgnoreStoreCatalogFilter = query.IgnoreStoreCatalogFilter &&
                GlobalResourceAuthorizationHelper.IsAdministrator(
                    permissionEvaluator,
                    backOfficeSecurityAccessor,
                    authorizationHelper,
                    User)
        };

        if (query.ProductTypeIds is { Count: > 0 })
        {
            parameters.ProductTypeKeys = query.ProductTypeIds.Distinct().ToList();
        }

        var collectionIds = new HashSet<Guid>();
        if (query.CollectionId.HasValue)
        {
            collectionIds.Add(query.CollectionId.Value);
        }
        if (query.CollectionIds is { Count: > 0 })
        {
            collectionIds.UnionWith(query.CollectionIds);
        }
        if (collectionIds.Count > 0)
        {
            parameters.CollectionIds = collectionIds.ToList();
        }

        if (query.FilterValueIds is { Count: > 0 })
        {
            parameters.FilterKeys = query.FilterValueIds.Distinct().ToList();
        }

        // Use summary projection query - returns DTOs directly
        var result = await productService.QueryProductsSummary(parameters, ct);

        return new ProductPageDto
        {
            Items = result.Items.ToList(),
            Page = result.PageIndex,
            PageSize = pageSize,
            TotalItems = result.TotalItems,
            TotalPages = result.TotalPages
        };
    }

    private async Task<int> GetLowStockThresholdAsync(CancellationToken ct)
    {
        if (_storeSettingsService != null)
        {
            return (await _storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello.LowStockThreshold;
        }

        return _settings.LowStockThreshold;
    }

    private static ProductOrderBy MapOrderBy(string? sortBy, string? sortDir)
    {
        var isDesc = string.Equals(sortDir, "desc", StringComparison.OrdinalIgnoreCase);
        return sortBy?.ToLowerInvariant() switch
        {
            "price" => isDesc ? ProductOrderBy.PriceDesc : ProductOrderBy.PriceAsc,
            "datecreated" => ProductOrderBy.DateCreated,
            "dateupdated" => ProductOrderBy.DateUpdated,
            "popularity" => ProductOrderBy.Popularity,
            "name" or "rootname" => isDesc ? ProductOrderBy.ProductRootDesc : ProductOrderBy.ProductRoot,
            _ => isDesc ? ProductOrderBy.ProductRootDesc : ProductOrderBy.ProductRoot
        };
    }

    /// <summary>
    /// Maps availability filter string to enum
    /// </summary>
    private static ProductAvailabilityFilter MapAvailabilityFilter(string? availability)
    {
        return availability?.ToLower() switch
        {
            "available" => ProductAvailabilityFilter.Available,
            "unavailable" => ProductAvailabilityFilter.Unavailable,
            _ => ProductAvailabilityFilter.All
        };
    }

    /// <summary>
    /// Maps stock status filter string to enum
    /// </summary>
    private static ProductStockStatusFilter MapStockStatusFilter(string? stockStatus)
    {
        return stockStatus?.ToLower() switch
        {
            "in-stock" => ProductStockStatusFilter.InStock,
            "low-stock" => ProductStockStatusFilter.LowStock,
            "out-of-stock" => ProductStockStatusFilter.OutOfStock,
            _ => ProductStockStatusFilter.All
        };
    }

    private static ProductStatus? MapStatusFilter(string? status)
    {
        return status?.Trim().ToLowerInvariant() switch
        {
            "draft" or "0" => ProductStatus.Draft,
            "active" or "10" => ProductStatus.Active,
            "archived" or "20" => ProductStatus.Archived,
            _ => null
        };
    }

    [HttpGet("products/types")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<List<ProductTypeDto>>(StatusCodes.Status200OK)]
    public async Task<List<ProductTypeDto>> GetProductTypes(CancellationToken ct)
    {
        var types = await productTypeService.GetProductTypes(ct);
        return types.Select(t => new ProductTypeDto { Id = t.Id, Name = t.Name ?? string.Empty, Alias = t.Alias }).ToList();
    }

    [HttpPost("products/types")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<ProductTypeDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> CreateProductType([FromBody] CreateProductTypeDto request, CancellationToken ct)
    {
        if (!await CanMutateGlobalCatalogAsync(ct))
        {
            return Forbid();
        }

        var result = await productTypeService.CreateProductType(request.Name, ct);
        if (CrudError(result) is { } error) return error;

        var productType = result.ResultObject!;
        return Ok(new ProductTypeDto { Id = productType.Id, Name = productType.Name ?? string.Empty, Alias = productType.Alias });
    }

    [HttpPut("products/types/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<ProductTypeDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateProductType(Guid id, [FromBody] UpdateProductTypeDto request, CancellationToken ct)
    {
        if (!await CanMutateGlobalCatalogAsync(ct))
        {
            return Forbid();
        }

        var result = await productTypeService.UpdateProductType(id, request.Name, ct);
        if (CrudError(result) is { } error) return error;

        var productType = result.ResultObject!;
        return Ok(new ProductTypeDto { Id = productType.Id, Name = productType.Name ?? string.Empty, Alias = productType.Alias });
    }

    [HttpDelete("products/types/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogDelete)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteProductType(Guid id, CancellationToken ct)
    {
        if (!await CanMutateGlobalCatalogAsync(ct))
        {
            return Forbid();
        }

        var result = await productTypeService.DeleteProductType(id, ct);
        if (CrudError(result) is { } error) return error;

        return NoContent();
    }

    #region Collections

    [HttpGet("products/collections")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<List<ProductCollectionDto>>(StatusCodes.Status200OK)]
    public async Task<List<ProductCollectionDto>> GetProductCollections(CancellationToken ct)
    {
        var collections = await productCollectionService.GetProductCollectionsWithCounts(ct);
        ResolveCollectionImageUrls(collections);
        return collections;
    }

    [HttpGet("products/collections/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<ProductCollectionDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetProductCollectionDetail(Guid id, CancellationToken ct)
    {
        var detail = await productCollectionService.GetCollectionDetailAsync(id, ct);
        if (detail == null)
        {
            return NotFound("Collection not found");
        }

        ResolveCollectionDetailImageUrl(detail);
        return Ok(detail);
    }

    [HttpPost("products/collections")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<ProductCollectionDetailDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> CreateProductCollection([FromBody] CreateProductCollectionDto dto, CancellationToken ct)
    {
        if (!await CanMutateGlobalCatalogAsync(ct))
        {
            return Forbid();
        }

        if (string.IsNullOrWhiteSpace(dto.Name))
        {
            return BadRequest("Collection name is required");
        }

        var result = await productCollectionService.CreateCollectionAsync(
            new CreateProductCollectionParameters
            {
                Name = dto.Name.Trim(),
                Slug = dto.Slug,
                Description = dto.Description,
                ImageMediaKey = dto.ImageMediaKey,
                PageTitle = dto.PageTitle,
                MetaDescription = dto.MetaDescription,
                NoIndex = dto.NoIndex,
                DefaultSortOrder = dto.DefaultSortOrder ?? CollectionSortOrder.Featured,
                CollectionType = dto.CollectionType ?? CollectionType.Manual,
                RuleMatchMode = dto.RuleMatchMode ?? CollectionRuleMatchMode.All,
                Rules = dto.Rules?.Select(r => r == null
                    ? null!
                    : new CollectionRule
                    {
                        Field = r.Field,
                        Operator = r.Operator,
                        Value = r.Value ?? string.Empty
                    }).ToList()
            },
            ct);
        if (CrudError(result) is { } error) return error;

        var collection = result.ResultObject!;
        var detail = await productCollectionService.GetCollectionDetailAsync(collection.Id, ct)
            ?? new ProductCollectionDetailDto
            {
                Id = collection.Id,
                Name = collection.Name ?? string.Empty,
                Slug = collection.Slug,
                Description = collection.Description,
                ImageMediaKey = collection.ImageMediaKey,
                PageTitle = collection.PageTitle,
                MetaDescription = collection.MetaDescription,
                NoIndex = collection.NoIndex,
                DefaultSortOrder = collection.DefaultSortOrder,
                CollectionType = collection.CollectionType,
                RuleMatchMode = collection.RuleMatchMode,
                Rules = (collection.Rules ?? []).Select(r => new CollectionRuleDto
                {
                    Field = r.Field,
                    Operator = r.Operator,
                    Value = r.Value
                }).ToList(),
                ProductCount = 0,
                LastEvaluatedAtUtc = collection.LastEvaluatedAtUtc,
                DateCreatedUtc = collection.DateCreatedUtc,
                DateUpdatedUtc = collection.DateUpdatedUtc
            };

        ResolveCollectionDetailImageUrl(detail);
        return CreatedAtAction(
            nameof(GetProductCollectionDetail),
            new { id = detail.Id },
            detail);
    }

    [HttpPut("products/collections/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<ProductCollectionDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateProductCollection(Guid id, [FromBody] UpdateProductCollectionDto dto, CancellationToken ct)
    {
        if (!await CanMutateGlobalCatalogAsync(ct))
        {
            return Forbid();
        }

        if (string.IsNullOrWhiteSpace(dto.Name))
        {
            return BadRequest("Collection name is required");
        }

        var result = await productCollectionService.UpdateCollectionAsync(
            new UpdateProductCollectionParameters
            {
                Id = id,
                Name = dto.Name.Trim(),
                Slug = dto.Slug,
                Description = dto.Description,
                ImageMediaKey = dto.ImageMediaKey,
                ClearImage = dto.ClearImage == true,
                PageTitle = dto.PageTitle,
                MetaDescription = dto.MetaDescription,
                NoIndex = dto.NoIndex,
                DefaultSortOrder = dto.DefaultSortOrder,
                CollectionType = dto.CollectionType,
                RuleMatchMode = dto.RuleMatchMode,
                Rules = dto.Rules?.Select(r => r == null
                    ? null!
                    : new CollectionRule
                    {
                        Field = r.Field,
                        Operator = r.Operator,
                        Value = r.Value ?? string.Empty
                    }).ToList()
            },
            ct);
        if (CrudError(result) is { } error) return error;

        var detail = await productCollectionService.GetCollectionDetailAsync(id, ct);
        if (detail == null)
        {
            return NotFound("Collection not found");
        }

        ResolveCollectionDetailImageUrl(detail);
        return Ok(detail);
    }

    [HttpDelete("products/collections/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogDelete)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteProductCollection(Guid id, CancellationToken ct)
    {
        if (!await CanMutateGlobalCatalogAsync(ct))
        {
            return Forbid();
        }

        var result = await productCollectionService.DeleteProductCollection(id, ct);
        if (CrudError(result) is { } error) return error;

        return NoContent();
    }

    [HttpGet("products/collections/{id:guid}/products")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<CollectionProductsPageDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetCollectionProducts(
        Guid id,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? search = null,
        [FromQuery] CollectionSortOrder? sortOrder = null,
        CancellationToken ct = default)
    {
        var result = await productCollectionService.GetCollectionProductsAsync(
            new CollectionProductsQueryParameters
            {
                CollectionId = id,
                Page = page,
                PageSize = pageSize,
                Search = search,
                SortOrder = sortOrder
            },
            ct);

        if (result == null)
        {
            return NotFound("Collection not found");
        }

        ResolveCollectionProductImageUrls(result.Items);
        return Ok(result);
    }

    [HttpPost("products/collections/{id:guid}/products")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<CollectionProductMutationResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> AddProductsToCollection(
        Guid id,
        [FromBody] AddCollectionProductsDto dto,
        CancellationToken ct)
    {
        if (dto?.ProductRootIds is not { Count: > 0 })
        {
            return BadRequest("At least one product ID is required.");
        }

        var result = await productCollectionService.AddProductsToCollectionAsync(id, dto.ProductRootIds, ct);
        if (CrudError(result) is { } error) return error;

        return Ok(result.ResultObject);
    }

    [HttpDelete("products/collections/{id:guid}/products")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<CollectionProductMutationResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RemoveProductsFromCollection(
        Guid id,
        [FromBody] RemoveCollectionProductsDto dto,
        CancellationToken ct)
    {
        if (dto?.ProductRootIds is not { Count: > 0 })
        {
            return BadRequest("At least one product ID is required.");
        }

        var result = await productCollectionService.RemoveProductsFromCollectionAsync(id, dto.ProductRootIds, ct);
        if (CrudError(result) is { } error) return error;

        return Ok(result.ResultObject);
    }

    [HttpDelete("products/collections/{id:guid}/products/{productRootId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<CollectionProductMutationResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RemoveProductFromCollection(
        Guid id,
        Guid productRootId,
        CancellationToken ct)
    {
        var result = await productCollectionService.RemoveProductsFromCollectionAsync(id, [productRootId], ct);
        if (CrudError(result) is { } error) return error;

        return Ok(result.ResultObject);
    }

    [HttpPut("products/collections/{id:guid}/products/reorder")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ReorderCollectionProducts(
        Guid id,
        [FromBody] ReorderCollectionProductsDto dto,
        CancellationToken ct)
    {
        if (dto?.OrderedProductRootIds is not { Count: > 0 })
        {
            return BadRequest("Ordered product IDs are required.");
        }

        var result = await productCollectionService.ReorderCollectionProductsAsync(id, dto.OrderedProductRootIds, ct);
        if (CrudError(result) is { } error) return error;

        return NoContent();
    }

    [HttpPost("products/collections/preview-rules")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<SmartCollectionPreviewResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> PreviewSmartCollectionRules(
        [FromBody] PreviewSmartCollectionRulesDto dto,
        CancellationToken ct)
    {
        if (smartCollectionService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Smart collection service is not available.");
        }

        var rules = (dto?.Rules ?? [])
            .Select(r => r == null
                ? null!
                : new CollectionRule
                {
                    Field = r.Field,
                    Operator = r.Operator,
                    Value = r.Value ?? string.Empty
                })
            .ToList();

        var preview = await smartCollectionService.PreviewRulesAsync(
            dto?.RuleMatchMode ?? CollectionRuleMatchMode.All,
            rules,
            dto?.MaxSampleItems ?? 20,
            ct);

        ResolveCollectionProductImageUrls(preview.SampleProducts);
        return Ok(preview);
    }

    [HttpPost("products/collections/{id:guid}/refresh")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<SmartCollectionRefreshResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RefreshSmartCollection(Guid id, CancellationToken ct)
    {
        if (!await CanMutateGlobalCatalogAsync(ct))
        {
            return Forbid();
        }

        if (smartCollectionService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Smart collection service is not available.");
        }

        var result = await smartCollectionService.RefreshCollectionAsync(id, ct);
        if (CrudError(result) is { } error) return error;

        return Ok(result.ResultObject);
    }

    private void ResolveCollectionImageUrls(IEnumerable<ProductCollectionDto> collections)
    {
        if (mediaUrlResolver == null)
        {
            return;
        }

        foreach (var collection in collections)
        {
            if (collection.ImageMediaKey.HasValue)
            {
                collection.ImageUrl = mediaUrlResolver.ResolveMediaUrl(collection.ImageMediaKey);
            }
        }
    }

    private void ResolveCollectionDetailImageUrl(ProductCollectionDetailDto detail)
    {
        if (mediaUrlResolver != null && detail.ImageMediaKey.HasValue)
        {
            detail.ImageUrl = mediaUrlResolver.ResolveMediaUrl(detail.ImageMediaKey);
        }
    }

    private void ResolveCollectionProductImageUrls(IEnumerable<CollectionProductItemDto> items)
    {
        if (mediaUrlResolver == null)
        {
            return;
        }

        foreach (var item in items)
        {
            if (!string.IsNullOrWhiteSpace(item.ImageUrl))
            {
                item.ImageUrl = mediaUrlResolver.ResolveMediaUrl(item.ImageUrl) ?? item.ImageUrl;
            }
        }
    }

    #endregion

    #endregion

    #region Element Type Endpoints

    /// <summary>
    /// Gets available Element Types for selection.
    /// </summary>
    [HttpGet("products/element-types")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<List<ElementTypeListItemDto>>(StatusCodes.Status200OK)]
    public IActionResult GetElementTypes()
    {
        var elementTypes = contentTypeService
            .GetAll()
            .Where(ct => ct.IsElement)
            .OrderBy(ct => ct.Name ?? ct.Alias)
            .Select(ct => new ElementTypeListItemDto
            {
                Key = ct.Key,
                Alias = ct.Alias,
                Name = ct.Name ?? ct.Alias
            })
            .ToList();

        return Ok(elementTypes);
    }

    /// <summary>
    /// Gets the Element Type structure for the provided alias.
    /// Returns null if no Element Type is configured or found.
    /// </summary>
    [HttpGet("products/element-type")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<ElementTypeDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetProductElementType([FromQuery] string? alias, CancellationToken ct)
    {
        var contentType = await productService.GetProductElementTypeAsync(alias, ct);
        if (contentType is null)
            return Ok(null);

        var model = await MapToElementTypeResponse(contentType, ct);
        return Ok(model);
    }

    /// <summary>
    /// Gets available product views from configured view locations.
    /// Views are discovered from files and compiled Razor Class Libraries.
    /// </summary>
    [HttpGet("products/views")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<IReadOnlyList<ProductViewDto>>(StatusCodes.Status200OK)]
    public IActionResult GetAvailableViews()
    {
        var views = productService.GetAvailableViews();
        var response = views.Select(v => new ProductViewDto
        {
            Alias = v.Alias,
            VirtualPath = v.VirtualPath
        }).ToList();
        return Ok(response);
    }

    private async Task<ElementTypeDto> MapToElementTypeResponse(IContentType contentType, CancellationToken ct = default)
    {
        // Match Umbraco's content type mapping logic:
        // - Containers can be nested by encoding hierarchy in aliases using "/" (e.g. "tabAlias/groupAlias")
        // - Property -> container mapping should be derived from the property groups' property type lists (not PropertyGroupId)
        var containerKeysByGroupAlias = contentType.PropertyGroups.ToDictionary(g => g.Alias, g => g.Key);

        Guid? GetParentKey(PropertyGroup group)
        {
            var path = group.Alias.Split('/');
            return path.Length == 1 || !containerKeysByGroupAlias.TryGetValue(path[0], out var parentKey)
                ? null
                : parentKey;
        }

        var containers = contentType.PropertyGroups
            .Select(g => new ElementTypeContainerDto
            {
                Id = g.Key,
                ParentId = GetParentKey(g),
                Name = g.Name,
                Type = g.Type.ToString(),
                SortOrder = g.SortOrder
            })
            .ToList();

        var containerKeyByPropertyKey = contentType.PropertyGroups
            .SelectMany(group => (group.PropertyTypes?.ToArray() ?? Array.Empty<PropertyType>())
                .Select(propertyType => new { propertyType.Key, GroupKey = group.Key }))
            .ToDictionary(map => map.Key, map => map.GroupKey);

        List<ElementTypePropertyDto> properties = [];
        foreach (var prop in contentType.PropertyTypes)
        {
            var containerId = containerKeyByPropertyKey.TryGetValue(prop.Key, out var groupKey) ? groupKey : (Guid?)null;
            var elementProp = await MapPropertyType(prop, containerId, ct);
            properties.Add(elementProp);
        }

        return new ElementTypeDto
        {
            Id = contentType.Key,
            Alias = contentType.Alias,
            Name = contentType.Name ?? contentType.Alias,
            Containers = containers,
            Properties = properties
        };
    }

    private async Task<ElementTypePropertyDto> MapPropertyType(IPropertyType prop, Guid? containerId, CancellationToken ct = default)
    {
        var dataType = await dataTypeService.GetAsync(prop.DataTypeKey);
        var configuration = dataType?.ConfigurationData
            .Select(kvp => new { alias = kvp.Key, value = kvp.Value })
            .ToArray() ?? Array.Empty<object>();

        return new ElementTypePropertyDto
        {
            Id = prop.Key,
            ContainerId = containerId,
            Alias = prop.Alias,
            Name = prop.Name ?? prop.Alias,
            Description = prop.Description,
            SortOrder = prop.SortOrder,
            DataTypeId = prop.DataTypeKey,
            PropertyEditorUiAlias = dataType?.EditorUiAlias ?? string.Empty,
            DataTypeConfiguration = configuration,
            Mandatory = prop.Mandatory,
            MandatoryMessage = prop.MandatoryMessage,
            ValidationRegex = prop.ValidationRegExp,
            ValidationRegexMessage = prop.ValidationRegExpMessage,
            LabelOnTop = prop.LabelOnTop
        };
    }

    #endregion

    #region Mapping Helpers

    private static ProductVariantDto MapToVariantDto(Product product, int lowStockThreshold) =>
        ProductService.MapToProductVariantDto(
            product,
            product.ProductRoot?.ProductRootWarehouses ?? [],
            lowStockThreshold);

    [HttpGet("products/{productId:guid}/bundle-components")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<ProductBundleConfigDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetBundleConfig(
        Guid productId,
        [FromQuery] Guid? warehouseId = null,
        CancellationToken ct = default)
    {
        if (productBundleService == null) return NotFound();
        var lookup = (await productService.GetVariantLookupsAsync([productId], ct)).FirstOrDefault();
        if (lookup is not { Found: true }) return NotFound();
        var config = await productBundleService.GetBundleConfigAsync(productId, warehouseId, ct);
        return config == null ? NotFound() : Ok(config);
    }

    [HttpPut("products/{productId:guid}/bundle-components")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<ProductBundleConfigDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SaveBundleConfig(
        Guid productId,
        [FromBody] SaveProductBundleConfigDto dto,
        CancellationToken ct = default)
    {
        if (productBundleService == null) return BadRequest("Bundle service is unavailable.");
        var lookup = (await productService.GetVariantLookupsAsync([productId], ct)).FirstOrDefault();
        if (lookup is not { Found: true }) return NotFound();
        var result = await productBundleService.SaveBundleConfigAsync(productId, dto, ct);
        if (CrudError(result) is { } err) return err;
        return Ok(result.ResultObject);
    }

    private static ProductOptionDto MapToOptionDto(ProductOption option)
    {
        return new ProductOptionDto
        {
            Id = option.Id,
            Name = option.Name ?? string.Empty,
            Alias = option.Alias,
            SortOrder = option.SortOrder,
            OptionTypeAlias = option.OptionTypeAlias,
            OptionUiAlias = option.OptionUiAlias,
            IsVariant = option.IsVariant,
            IsMultiSelect = option.IsMultiSelect,
            IsRequired = option.IsRequired,
            InputType = option.InputType,
            MaxLength = option.MaxLength,
            ValidationRegex = option.ValidationRegex,
            AllowedFileExtensions = option.AllowedFileExtensions,
            MaxFileSizeBytes = option.MaxFileSizeBytes,
            Values = option.ProductOptionValues.OrderBy(v => v.SortOrder).Select(MapToOptionValueDto).ToList()
        };
    }

    private static ProductOptionValueDto MapToOptionValueDto(ProductOptionValue value)
    {
        return new ProductOptionValueDto
        {
            Id = value.Id,
            Name = value.Name ?? string.Empty,
            FullName = value.FullName,
            SortOrder = value.SortOrder,
            HexValue = value.HexValue,
            MediaKey = value.MediaKey,
            PriceAdjustment = value.PriceAdjustment,
            CostAdjustment = value.CostAdjustment,
            SkuSuffix = value.SkuSuffix,
            WeightKg = value.WeightKg
        };
    }

    #endregion
}
