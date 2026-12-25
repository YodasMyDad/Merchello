using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Parameters;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Core.Security;

namespace Merchello.Controllers;

/// <summary>
/// The subscriptions of an order that were paid but not set up.
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class SubscriptionSetUpApiController(
    ISubscriptionSetUpService setUpService,
    IInvoiceService invoiceService,
    IStoreContext storeContext,
    IBackOfficeSecurityAccessor backOfficeSecurityAccessor) : MerchelloApiControllerBase
{
    [HttpGet("orders/{invoiceId:guid}/subscription-set-up")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<SubscriptionSetUpDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetSubscriptionSetUp(Guid invoiceId, CancellationToken ct = default)
    {
        if (!await IsInStoreScopeAsync(invoiceId, ct))
        {
            return NotFound();
        }

        var outstanding = await setUpService.GetOutstandingAsync(invoiceId, ct);
        return outstanding == null ? NotFound() : Ok(outstanding);
    }

    /// <summary>
    /// Sets one of them up. The customer is not charged again for the period that was paid with the order.
    /// </summary>
    [HttpPost("orders/{invoiceId:guid}/subscription-set-up")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<SubscriptionSetUpDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SetUpSubscription(
        Guid invoiceId,
        [FromBody] SetUpSubscriptionDto dto,
        CancellationToken ct = default)
    {
        if (!await IsInStoreScopeAsync(invoiceId, ct))
        {
            return NotFound();
        }

        var currentUser = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;
        var result = await setUpService.SetUpLineAsync(new SetUpSubscriptionParameters
        {
            InvoiceId = invoiceId,
            LineItemId = dto.LineItemId,
            HasCheckedProvider = dto.HasCheckedProvider,
            StaffId = currentUser?.Key,
            StaffName = currentUser?.Name ?? currentUser?.Username ?? User?.Identity?.Name
        }, ct);
        if (CrudError(result) is { } error)
        {
            return error;
        }

        return Ok(await setUpService.GetOutstandingAsync(invoiceId, ct));
    }

    private async Task<bool> IsInStoreScopeAsync(Guid invoiceId, CancellationToken ct)
    {
        var invoice = await invoiceService.GetInvoiceAsync(invoiceId, ct);
        return invoice != null && invoice.StoreId.MatchesStoreScope(storeContext);
    }
}
