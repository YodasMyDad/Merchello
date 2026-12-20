using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Security.Authorization;

namespace Merchello.Controllers;

/// <summary>
/// API controller for product filter management
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class FiltersApiController(
    IProductFilterService productFilterService,
    IMerchelloPermissionEvaluator? permissionEvaluator = null,
    IBackOfficeSecurityAccessor? backOfficeSecurityAccessor = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IAuthorizationHelper? authorizationHelper = null) : MerchelloApiControllerBase
{
    private Task<bool> CanMutateGlobalFiltersAsync(CancellationToken ct) =>
        GlobalResourceAuthorizationHelper.CanMutateGlobalResourceAsync(
            permissionEvaluator,
            backOfficeSecurityAccessor,
            multiStoreService,
            authorizationHelper,
            User,
            ct);
    /// <summary>
    /// Get all filter groups with their filters
    /// </summary>
    [HttpGet("filter-groups")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<List<ProductFilterGroupDto>>(StatusCodes.Status200OK)]
    public async Task<List<ProductFilterGroupDto>> GetFilterGroups([FromQuery] int maxResults = 1000, CancellationToken ct = default)
    {
        var clampedMax = Math.Clamp(maxResults, 1, 1000);
        var groups = (await productFilterService.GetFilterGroups(ct))
            .OrderBy(g => g.SortOrder)
            .Take(clampedMax)
            .ToList();

        var filterIds = groups.SelectMany(g => g.Filters).Select(f => f.Id).ToList();
        var productCounts = await productFilterService.GetProductCountsForFiltersAsync(filterIds, ct);

        return groups
            .Select(g => MapGroupToDto(g, productCounts))
            .ToList();
    }

    /// <summary>
    /// Get a single filter group by ID
    /// </summary>
    [HttpGet("filter-groups/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<ProductFilterGroupDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetFilterGroup(Guid id, CancellationToken ct)
    {
        var filterGroup = await productFilterService.GetFilterGroup(id, ct);
        if (filterGroup == null)
        {
            return NotFound();
        }

        var productCounts = await productFilterService.GetProductCountsForFiltersAsync(
            filterGroup.Filters.Select(f => f.Id), ct);

        return Ok(MapGroupToDto(filterGroup, productCounts));
    }

    /// <summary>
    /// Create a new filter group
    /// </summary>
    [HttpPost("filter-groups")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<ProductFilterGroupDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> CreateFilterGroup([FromBody] CreateFilterGroupDto dto, CancellationToken ct)
    {
        if (!await CanMutateGlobalFiltersAsync(ct))
        {
            return Forbid();
        }

        var result = await productFilterService.CreateFilterGroup(dto.Name, ct);
        if (!result.Success)
        {
            return BadRequest(result.Messages.FirstOrDefault()?.Message ?? "Failed to create filter group.");
        }

        var filterGroup = result.ResultObject!;
        var filterGroupDto = MapGroupToDto(filterGroup);

        return Created($"/api/v1/filter-groups/{filterGroup.Id}", filterGroupDto);
    }

    /// <summary>
    /// Update an existing filter group
    /// </summary>
    [HttpPut("filter-groups/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<ProductFilterGroupDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateFilterGroup(Guid id, [FromBody] UpdateFilterGroupDto dto, CancellationToken ct)
    {
        if (!await CanMutateGlobalFiltersAsync(ct))
        {
            return Forbid();
        }

        var result = await productFilterService.UpdateFilterGroup(id, dto.Name, dto.SortOrder, ct);

        if (!result.Success)
        {
            var message = result.Messages.FirstOrDefault()?.Message ?? "Failed to update filter group.";
            return message.Contains("not found", StringComparison.OrdinalIgnoreCase)
                ? NotFound(message)
                : BadRequest(message);
        }

        var updatedGroup = result.ResultObject!;
        var productCounts = await productFilterService.GetProductCountsForFiltersAsync(
            updatedGroup.Filters.Select(f => f.Id), ct);
        return Ok(MapGroupToDto(updatedGroup, productCounts));
    }

    /// <summary>
    /// Delete a filter group
    /// </summary>
    [HttpDelete("filter-groups/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogDelete)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteFilterGroup(Guid id, CancellationToken ct)
    {
        if (!await CanMutateGlobalFiltersAsync(ct))
        {
            return Forbid();
        }

        var result = await productFilterService.DeleteFilterGroup(id, ct);
        if (!result.Success)
        {
            var errorMessage = result.Messages.FirstOrDefault()?.Message;
            if (errorMessage?.Contains("not found", StringComparison.OrdinalIgnoreCase) == true)
            {
                return NotFound(errorMessage);
            }
            return BadRequest(errorMessage ?? "Failed to delete filter group.");
        }

        return NoContent();
    }

    /// <summary>
    /// Reorder filter groups
    /// </summary>
    [HttpPut("filter-groups/reorder")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> ReorderFilterGroups([FromBody] List<Guid> orderedIds, CancellationToken ct)
    {
        if (!await CanMutateGlobalFiltersAsync(ct))
        {
            return Forbid();
        }

        var result = await productFilterService.ReorderFilterGroups(orderedIds, ct);
        if (!result.Success)
        {
            return BadRequest(result.Messages.FirstOrDefault()?.Message ?? "Failed to reorder filter groups.");
        }

        return Ok();
    }

    /// <summary>
    /// Create a new filter within a group
    /// </summary>
    [HttpPost("filter-groups/{groupId:guid}/filters")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<ProductFilterDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CreateFilter(Guid groupId, [FromBody] CreateFilterDto dto, CancellationToken ct)
    {
        if (!await CanMutateGlobalFiltersAsync(ct))
        {
            return Forbid();
        }

        var result = await productFilterService.CreateFilter(new CreateFilterParameters
        {
            FilterGroupId = groupId,
            Name = dto.Name,
            HexColour = dto.HexColour,
            Image = dto.Image
        }, ct);
        if (!result.Success)
        {
            var message = result.Messages.FirstOrDefault()?.Message ?? "Failed to create filter.";
            return message.Contains("not found", StringComparison.OrdinalIgnoreCase)
                ? NotFound(message)
                : BadRequest(message);
        }

        var filter = result.ResultObject!;
        var filterDto = MapFilterToDto(filter);

        return Created($"/api/v1/filters/{filter.Id}", filterDto);
    }

    /// <summary>
    /// Get a single filter by ID
    /// </summary>
    [HttpGet("filters/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<ProductFilterDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetFilter(Guid id, CancellationToken ct)
    {
        var filter = await productFilterService.GetFilter(id, ct);
        if (filter == null)
        {
            return NotFound();
        }

        var productCounts = await productFilterService.GetProductCountsForFiltersAsync([filter.Id], ct);
        return Ok(MapFilterToDto(filter, productCounts));
    }

    /// <summary>
    /// Update a filter
    /// </summary>
    [HttpPut("filters/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<ProductFilterDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateFilter(Guid id, [FromBody] UpdateFilterDto dto, CancellationToken ct)
    {
        if (!await CanMutateGlobalFiltersAsync(ct))
        {
            return Forbid();
        }

        var result = await productFilterService.UpdateFilter(new UpdateFilterParameters
        {
            FilterId = id,
            Name = dto.Name,
            HexColour = dto.HexColour,
            Image = dto.Image,
            SortOrder = dto.SortOrder
        }, ct);

        if (!result.Success)
        {
            var message = result.Messages.FirstOrDefault()?.Message ?? "Failed to update filter.";
            return message.Contains("not found", StringComparison.OrdinalIgnoreCase)
                ? NotFound(message)
                : BadRequest(message);
        }

        var updatedFilter = result.ResultObject!;
        var productCounts = await productFilterService.GetProductCountsForFiltersAsync([updatedFilter.Id], ct);
        return Ok(MapFilterToDto(updatedFilter, productCounts));
    }

    /// <summary>
    /// Delete a filter
    /// </summary>
    [HttpDelete("filters/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogDelete)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteFilter(Guid id, CancellationToken ct)
    {
        if (!await CanMutateGlobalFiltersAsync(ct))
        {
            return Forbid();
        }

        var result = await productFilterService.DeleteFilter(id, ct);
        if (!result.Success)
        {
            var errorMessage = result.Messages.FirstOrDefault()?.Message;
            if (errorMessage?.Contains("not found", StringComparison.OrdinalIgnoreCase) == true)
            {
                return NotFound(errorMessage);
            }
            return BadRequest(errorMessage ?? "Failed to delete filter.");
        }

        return NoContent();
    }

    /// <summary>
    /// Reorder filters within a group
    /// </summary>
    [HttpPut("filter-groups/{groupId:guid}/filters/reorder")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> ReorderFilters(Guid groupId, [FromBody] List<Guid> orderedIds, CancellationToken ct)
    {
        if (!await CanMutateGlobalFiltersAsync(ct))
        {
            return Forbid();
        }

        var result = await productFilterService.ReorderFilters(groupId, orderedIds, ct);
        if (!result.Success)
        {
            return BadRequest(result.Messages.FirstOrDefault()?.Message ?? "Failed to reorder filters.");
        }

        return Ok();
    }

    /// <summary>
    /// Assign filters to a product (replaces existing assignments)
    /// </summary>
    [HttpPut("products/{productId:guid}/filters")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> AssignFiltersToProduct(Guid productId, [FromBody] AssignFiltersDto dto, CancellationToken ct)
    {
        var result = await productFilterService.AssignFiltersToProduct(productId, dto.FilterIds, ct);

        if (!result.Success)
        {
            var message = result.Messages.FirstOrDefault()?.Message ?? "Failed to assign filters.";
            return message.Contains("not found", StringComparison.OrdinalIgnoreCase)
                ? NotFound(message)
                : BadRequest(message);
        }

        return Ok();
    }

    /// <summary>
    /// Get filters assigned to a product
    /// </summary>
    [HttpGet("products/{productId:guid}/filters")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<List<ProductFilterDto>>(StatusCodes.Status200OK)]
    public async Task<List<ProductFilterDto>> GetFiltersForProduct(Guid productId, CancellationToken ct)
    {
        var filters = await productFilterService.GetFiltersForProduct(productId, ct);
        var productCounts = await productFilterService.GetProductCountsForFiltersAsync(
            filters.Select(f => f.Id), ct);
        return filters.Select(f => MapFilterToDto(f, productCounts)).ToList();
    }

    /// <summary>
    /// Get aggregated filter assignments across all variants of a product root.
    /// </summary>
    [HttpGet("products/{productRootId:guid}/variant-filters")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<ProductRootFiltersSummaryDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetProductRootFilterSummary(Guid productRootId, CancellationToken ct)
    {
        var summary = await productFilterService.GetProductRootFilterSummaryAsync(productRootId, ct);
        return summary == null ? NotFound() : Ok(summary);
    }

    /// <summary>
    /// Batch-apply or remove filters across variants of a product root without clobbering untouched per-variant filters.
    /// </summary>
    [HttpPut("products/{productRootId:guid}/variant-filters")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<ProductRootFiltersSummaryDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> BatchUpdateProductRootFilters(
        Guid productRootId,
        [FromBody] BatchUpdateProductRootFiltersDto dto,
        CancellationToken ct)
    {
        var result = await productFilterService.BatchUpdateProductRootFiltersAsync(
            new BatchUpdateProductRootFiltersParameters
            {
                ProductRootId = productRootId,
                AddFilterIds = dto.AddFilterIds ?? [],
                RemoveFilterIds = dto.RemoveFilterIds ?? [],
                VariantIds = dto.VariantIds
            },
            ct);

        if (!result.Success)
        {
            var message = result.Messages.FirstOrDefault()?.Message ?? "Failed to update filters.";
            return message.Contains("not found", StringComparison.OrdinalIgnoreCase)
                ? NotFound(message)
                : BadRequest(message);
        }

        var summary = await productFilterService.GetProductRootFilterSummaryAsync(productRootId, ct);
        return Ok(summary);
    }

    private static ProductFilterGroupDto MapGroupToDto(
        Core.Products.Models.ProductFilterGroup group,
        IReadOnlyDictionary<Guid, int>? productCounts = null)
    {
        return new ProductFilterGroupDto
        {
            Id = group.Id,
            Name = group.Name ?? "Unnamed",
            SortOrder = group.SortOrder,
            Filters = group.Filters
                .OrderBy(f => f.SortOrder)
                .Select(f => MapFilterToDto(f, productCounts))
                .ToList()
        };
    }

    private static ProductFilterDto MapFilterToDto(
        Core.Products.Models.ProductFilter filter,
        IReadOnlyDictionary<Guid, int>? productCounts = null)
    {
        var productCount = productCounts != null && productCounts.TryGetValue(filter.Id, out var count)
            ? count
            : filter.Products?.Count ?? 0;

        return new ProductFilterDto
        {
            Id = filter.Id,
            Name = filter.Name ?? "Unnamed",
            SortOrder = filter.SortOrder,
            HexColour = filter.HexColour,
            Image = filter.Image,
            FilterGroupId = filter.ProductFilterGroupId,
            ProductCount = productCount
        };
    }
}
