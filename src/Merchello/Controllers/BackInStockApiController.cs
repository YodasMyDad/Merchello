using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.BackInStock.Dtos;
using Merchello.Core.BackInStock.Models;
using Merchello.Core.BackInStock.Services.Interfaces;
using Merchello.Core.BackInStock.Services.Parameters;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Merchello.Controllers;

/// <summary>
/// Backoffice API for viewing and managing Back-in-Stock Waitlist subscriptions.
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class BackInStockApiController(
    IBackInStockService backInStockService) : MerchelloApiControllerBase
{
    [HttpGet("back-in-stock")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<BackInStockSubscriptionPageDto>(StatusCodes.Status200OK)]
    public async Task<BackInStockSubscriptionPageDto> GetSubscriptions(
        [FromQuery] BackInStockSubscriptionStatus? status = null,
        [FromQuery] Guid? productId = null,
        [FromQuery] Guid? productRootId = null,
        [FromQuery] string? search = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken ct = default)
    {
        return await backInStockService.QuerySubscriptionsAsync(new BackInStockQueryParameters
        {
            Status = status,
            ProductId = productId,
            ProductRootId = productRootId,
            Search = search,
            Page = page,
            PageSize = pageSize
        }, ct);
    }

    [HttpGet("back-in-stock/summary")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<BackInStockSummaryDto>(StatusCodes.Status200OK)]
    public async Task<BackInStockSummaryDto> GetSummary(CancellationToken ct = default)
    {
        return await backInStockService.GetSummaryAsync(ct);
    }

    [HttpDelete("back-in-stock/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteSubscription(Guid id, CancellationToken ct = default)
    {
        var result = await backInStockService.DeleteSubscriptionAsync(id, ct);
        if (CrudErrors(result) is { } error) return error;
        return NoContent();
    }

    [HttpPost("back-in-stock/process")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<object>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ProcessNow(CancellationToken ct = default)
    {
        var notifiedCount = await backInStockService.ProcessRestockNotificationsAsync(ct);
        return Ok(new { notifiedCount });
    }
}
