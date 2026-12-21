using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Search.Dtos;
using Merchello.Core.Search.Services.Interfaces;
using Merchello.Core.Search.Services.Parameters;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Merchello.Controllers;

/// <summary>
/// Backoffice API powering Umbraco's Global Search modal for Merchello entities
/// (Products/SKUs, Orders/Invoices, Customers, Discounts, and Draft Orders).
/// Enforces exact per-domain RBAC capabilities and active store scoping.
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class BackofficeSearchApiController(
    IBackofficeGlobalSearchService backofficeGlobalSearchService,
    IMerchelloCurrentUserPermissionService currentUserPermissionService) : MerchelloApiControllerBase
{
    [HttpGet("search/global")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.BackofficeGlobalSearch)]
    [ProducesResponseType<BackofficeGlobalSearchResultDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> SearchGlobal(
        [FromQuery] string? query = null,
        [FromQuery] int skip = 0,
        [FromQuery] int take = 20,
        [FromQuery] string[]? entityTypes = null,
        CancellationToken ct = default)
    {
        var canSearchProducts = currentUserPermissionService.HasPermission(MerchelloPermissions.Catalog.Read);
        var canSearchOrders = currentUserPermissionService.HasPermission(MerchelloPermissions.Orders.Read);
        var canSearchCustomers = currentUserPermissionService.HasPermission(MerchelloPermissions.Customers.Read);
        var canSearchDiscounts = currentUserPermissionService.HasPermission(MerchelloPermissions.Discounts.Read);

        var result = await backofficeGlobalSearchService.SearchAsync(new BackofficeGlobalSearchParameters
        {
            Query = query ?? string.Empty,
            Skip = skip,
            Take = take,
            EntityTypes = entityTypes,
            CanSearchProducts = canSearchProducts,
            CanSearchOrders = canSearchOrders,
            CanSearchCustomers = canSearchCustomers,
            CanSearchDiscounts = canSearchDiscounts,
            CanSearchDraftOrders = canSearchOrders
        }, ct);

        return Ok(result);
    }
}
