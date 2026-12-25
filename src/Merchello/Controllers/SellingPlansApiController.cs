using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Parameters;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Merchello.Controllers;

/// <summary>
/// Backoffice API controller for Subscribe &amp; Save Selling Plan Groups and product assignments (Phase 18).
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class SellingPlansApiController(
    ISellingPlanService sellingPlanService) : MerchelloApiControllerBase
{
    [HttpGet("selling-plans")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<List<SellingPlanGroupDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetSellingPlanGroups(
        [FromQuery] bool includeInactive = true,
        CancellationToken ct = default)
    {
        var groups = await sellingPlanService.GetGroupsAsync(includeInactive, ct);
        return Ok(groups);
    }

    [HttpGet("selling-plans/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<SellingPlanGroupDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetSellingPlanGroup(Guid id, CancellationToken ct = default)
    {
        var group = await sellingPlanService.GetGroupByIdAsync(id, ct);
        return group == null ? NotFound() : Ok(group);
    }

    [HttpPost("selling-plans")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<SellingPlanGroupDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateSellingPlanGroup(
        [FromBody] CreateSellingPlanGroupDto dto,
        CancellationToken ct = default)
    {
        var result = await sellingPlanService.CreateGroupAsync(dto, ct);
        if (CrudError(result) is { } err) return err;

        return CreatedAtAction(nameof(GetSellingPlanGroup), new { id = result.ResultObject!.Id }, result.ResultObject);
    }

    [HttpPut("selling-plans/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<SellingPlanGroupDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateSellingPlanGroup(
        Guid id,
        [FromBody] UpdateSellingPlanGroupDto dto,
        CancellationToken ct = default)
    {
        var result = await sellingPlanService.UpdateGroupAsync(id, dto, ct);
        if (CrudError(result) is { } err) return err;

        return Ok(result.ResultObject);
    }

    [HttpDelete("selling-plans/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteSellingPlanGroup(Guid id, CancellationToken ct = default)
    {
        var result = await sellingPlanService.DeleteGroupAsync(id, ct);
        if (CrudError(result) is { } err) return err;

        return NoContent();
    }

    [HttpGet("products/{productRootId:guid}/selling-plans")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<ProductSellingPlansDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetProductSellingPlans(
        Guid productRootId,
        CancellationToken ct = default)
    {
        var result = await sellingPlanService.GetForProductRootAsync(productRootId, activeOnly: false, ct);
        return Ok(result);
    }

    [HttpPut("products/{productRootId:guid}/selling-plans")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<ProductSellingPlansDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SaveProductSellingPlans(
        Guid productRootId,
        [FromBody] SaveProductSellingPlansDto dto,
        CancellationToken ct = default)
    {
        var result = await sellingPlanService.SetProductSellingPlanGroupsAsync(
            productRootId,
            dto?.SellingPlanGroupIds ?? [],
            ct);
        if (CrudError(result) is { } err) return err;

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Adds or removes single selling plan groups of a product. Groups that are not named stay as they are.
    /// </summary>
    [HttpPatch("products/{productRootId:guid}/selling-plans")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<ProductSellingPlansDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ChangeProductSellingPlans(
        Guid productRootId,
        [FromBody] ChangeProductSellingPlansDto dto,
        CancellationToken ct = default)
    {
        var result = await sellingPlanService.ChangeProductSellingPlanGroupsAsync(
            new ChangeProductSellingPlansParameters
            {
                ProductRootId = productRootId,
                AddSellingPlanGroupIds = dto.AddSellingPlanGroupIds ?? [],
                RemoveSellingPlanGroupIds = dto.RemoveSellingPlanGroupIds ?? []
            },
            ct);
        if (CrudError(result) is { } err) return err;

        return Ok(result.ResultObject);
    }
}
