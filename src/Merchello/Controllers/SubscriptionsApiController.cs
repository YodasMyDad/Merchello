using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.Locality.Extensions;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Parameters;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Merchello.Controllers;

/// <summary>
/// Backoffice API controller for recurring subscription management (P5.1).
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class SubscriptionsApiController(
    ISubscriptionService subscriptionService) : MerchelloApiControllerBase
{
    [HttpGet("subscriptions")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<SubscriptionPageDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetSubscriptions(
        [FromQuery] SubscriptionStatus? status = null,
        [FromQuery] string? providerAlias = null,
        [FromQuery] Guid? customerId = null,
        [FromQuery] string? search = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25,
        CancellationToken ct = default)
    {
        var result = await subscriptionService.QueryAsync(new SubscriptionQueryParameters
        {
            Status = status,
            PaymentProviderAlias = providerAlias,
            CustomerId = customerId,
            Search = search,
            Page = page,
            PageSize = pageSize
        }, ct);

        return Ok(result);
    }

    [HttpGet("subscriptions/metrics")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<SubscriptionMetricsDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetSubscriptionMetrics(CancellationToken ct = default)
    {
        var metrics = await subscriptionService.GetMetricsAsync(ct);
        return Ok(metrics);
    }

    [HttpGet("subscriptions/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<SubscriptionDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetSubscription(Guid id, CancellationToken ct = default)
    {
        var detail = await subscriptionService.GetDetailByIdAsync(id, ct);
        return detail == null ? NotFound() : Ok(detail);
    }

    [HttpPost("subscriptions/{id:guid}/cancel")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<SubscriptionDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<SubscriptionCancelRefusedDto>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CancelSubscription(
        Guid id,
        [FromBody] CancelSubscriptionDto? dto = null,
        CancellationToken ct = default)
    {
        var result = await subscriptionService.CancelAsync(
            id,
            dto?.CancelAtPeriodEnd ?? true,
            dto?.Reason,
            ct);
        if (result is SubscriptionCancelResult { IsProviderUnable: true })
        {
            return Conflict(new SubscriptionCancelRefusedDto
            {
                Message = result.Messages.FirstOrDefault()?.Message ?? "The payment provider did not cancel the subscription.",
                CanCancelInShop = true
            });
        }

        if (CrudError(result) is { } err) return err;

        var detail = await subscriptionService.GetDetailByIdAsync(id, ct);
        return Ok(detail);
    }

    /// <summary>
    /// Cancels a subscription that the payment provider cannot cancel, after staff stopped it there themselves.
    /// </summary>
    [HttpPost("subscriptions/{id:guid}/cancel-stopped")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<SubscriptionDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CancelStoppedSubscription(
        Guid id,
        [FromBody] CancelStoppedSubscriptionDto? dto = null,
        CancellationToken ct = default)
    {
        var result = await subscriptionService.CancelStoppedAtProviderAsync(id, dto?.Reason, ct);
        if (CrudError(result) is { } err) return err;

        var detail = await subscriptionService.GetDetailByIdAsync(id, ct);
        return Ok(detail);
    }

    [HttpPost("subscriptions/{id:guid}/pause")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<SubscriptionDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> PauseSubscription(
        Guid id,
        [FromBody] PauseSubscriptionDto? dto = null,
        CancellationToken ct = default)
    {
        var result = await subscriptionService.PauseAsync(id, dto?.ResumeAtUtc, ct);
        if (CrudError(result) is { } err) return err;

        var detail = await subscriptionService.GetDetailByIdAsync(id, ct);
        return Ok(detail);
    }

    [HttpPost("subscriptions/{id:guid}/resume")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<SubscriptionDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ResumeSubscription(Guid id, CancellationToken ct = default)
    {
        var result = await subscriptionService.ResumeAsync(id, ct);
        if (CrudError(result) is { } err) return err;

        var detail = await subscriptionService.GetDetailByIdAsync(id, ct);
        return Ok(detail);
    }

    [HttpPut("subscriptions/{id:guid}/quantity")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<SubscriptionDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<SubscriptionRenewalPriceChangeDto>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateSubscriptionQuantity(
        Guid id,
        [FromBody] UpdateSubscriptionQuantityDto dto,
        CancellationToken ct = default)
    {
        var result = await subscriptionService.UpdateQuantityAsync(
            new UpdateSubscriptionQuantityParameters
            {
                SubscriptionId = id,
                Quantity = dto.Quantity,
                ConfirmedRenewalTotal = dto.ConfirmedRenewalTotal
            },
            ct);
        if (result.RequiredConfirmation != null) return Conflict(result.RequiredConfirmation);
        if (CrudError(result) is { } err) return err;

        var detail = await subscriptionService.GetDetailByIdAsync(id, ct);
        return Ok(detail);
    }

    [HttpPost("subscriptions/{id:guid}/sync")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<SubscriptionDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SyncSubscription(Guid id, CancellationToken ct = default)
    {
        var result = await subscriptionService.SyncFromProviderAsync(id, ct);
        if (CrudError(result) is { } err) return err;

        return Ok(result.ResultObject);
    }

    [HttpPut("subscriptions/{id:guid}/shipping-address")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<SubscriptionDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<SubscriptionRenewalPriceChangeDto>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateSubscriptionShippingAddress(
        Guid id,
        [FromBody] UpdateSubscriptionShippingAddressDto dto,
        CancellationToken ct = default)
    {
        if (dto?.ShippingAddress == null) return BadRequest("Shipping address is required.");

        var result = await subscriptionService.UpdateShippingAddressAsync(
            new UpdateSubscriptionShippingAddressParameters
            {
                SubscriptionId = id,
                ShippingAddress = dto.ShippingAddress.ToAddress(),
                ConfirmedRenewalTotal = dto.ConfirmedRenewalTotal
            },
            ct);
        if (result.RequiredConfirmation != null) return Conflict(result.RequiredConfirmation);
        if (CrudError(result) is { } err) return err;

        var detail = await subscriptionService.GetDetailByIdAsync(id, ct);
        return Ok(detail);
    }

    [HttpPost("subscriptions/{id:guid}/skip")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<SubscriptionDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SkipNextDelivery(Guid id, CancellationToken ct = default)
    {
        var result = await subscriptionService.SkipNextDeliveryAsync(id, ct);
        if (CrudError(result) is { } err) return err;

        var detail = await subscriptionService.GetDetailByIdAsync(id, ct);
        return Ok(detail);
    }

    [HttpPut("subscriptions/{id:guid}/payment-method")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<SubscriptionDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> UpdateSubscriptionPaymentMethod(
        Guid id,
        [FromBody] UpdateSubscriptionPaymentMethodDto dto,
        CancellationToken ct = default)
    {
        var result = await subscriptionService.UpdatePaymentMethodAsync(id, dto.SavedPaymentMethodId, ct);
        if (CrudError(result) is { } err) return err;

        var detail = await subscriptionService.GetDetailByIdAsync(id, ct);
        return Ok(detail);
    }
}
