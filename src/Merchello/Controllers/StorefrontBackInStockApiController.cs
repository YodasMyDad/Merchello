using Merchello.Core.BackInStock.Dtos;
using Merchello.Core.BackInStock.Services.Interfaces;
using Merchello.Core.BackInStock.Services.Parameters;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Api.Common.Attributes;
using Umbraco.Cms.Core.Security;

namespace Merchello.Controllers;

/// <summary>
/// Public storefront endpoints for Back-in-Stock Waitlist ("Notify Me") subscriptions.
/// Rate-limited per IP and protected with an anti-bot honeypot field.
/// </summary>
[ApiController]
[Route("api/merchello/storefront/back-in-stock")]
[ApiExplorerSettings(GroupName = Core.Constants.StorefrontApiName)]
[MapToApi(Core.Constants.StorefrontApiName)]
public class StorefrontBackInStockApiController(
    IBackInStockService backInStockService,
    IRateLimiter rateLimiter,
    IMemberManager? memberManager = null,
    ICustomerService? customerService = null) : ControllerBase
{
    private const int MaxSubscribesPerMinutePerIp = 10;
    private const int MaxSubscribesPerHourPerIp = 40;
    private const int MaxUnsubscribesPerMinutePerIp = 20;

    [HttpGet("product/{productId:guid}/status")]
    [ProducesResponseType<BackInStockProductStatusDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetProductStatus(Guid productId, CancellationToken ct = default)
    {
        var status = await backInStockService.GetProductStatusAsync(productId, ct);
        return Ok(status);
    }

    [HttpPost("subscribe")]
    [ProducesResponseType<BackInStockSubscribeResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Subscribe([FromBody] SubscribeBackInStockDto dto, CancellationToken ct = default)
    {
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var minLimit = rateLimiter.TryAcquire($"waitlist-sub-min:{ip}", MaxSubscribesPerMinutePerIp, TimeSpan.FromMinutes(1));
        var hourLimit = rateLimiter.TryAcquire($"waitlist-sub-hr:{ip}", MaxSubscribesPerHourPerIp, TimeSpan.FromHours(1));
        if (!minLimit.IsAllowed || !hourLimit.IsAllowed)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new BackInStockSubscribeResultDto
            {
                Success = false,
                Message = "Too many waitlist requests. Please wait a moment and try again."
            });
        }

        // Silent honeypot trap: return 200 OK without persisting when bot populates hidden Website field
        if (!string.IsNullOrWhiteSpace(dto.Website))
        {
            return Ok(new BackInStockSubscribeResultDto
            {
                Success = true,
                IsWaitlistEnabled = true,
                Message = "You're on the waitlist! We'll email you as soon as this item is back in stock."
            });
        }

        var submittedEmail = dto.Email?.Trim() ?? string.Empty;
        Guid? customerId = null;
        if (memberManager != null && customerService != null)
        {
            var member = await memberManager.GetCurrentMemberAsync();
            if (member != null)
            {
                var customer = await customerService.GetByMemberKeyAsync(member.Key, ct);
                if (customer is { IsAnonymized: false } &&
                    EmailAddressMatch.IsSame(customer.Email, submittedEmail))
                {
                    customerId = customer.Id;
                }
            }
        }

        var culture = !string.IsNullOrWhiteSpace(dto.Culture)
            ? dto.Culture
            : System.Globalization.CultureInfo.CurrentUICulture.Name;

        var result = await backInStockService.SubscribeAsync(new SubscribeBackInStockParameters
        {
            ProductId = dto.ProductId,
            Email = submittedEmail,
            CustomerId = customerId,
            Culture = culture
        }, ct);

        if (!result.Success || result.ResultObject == null)
        {
            var error = result.Messages
                .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message
                ?? "Unable to subscribe to back-in-stock notifications.";
            return BadRequest(new BackInStockSubscribeResultDto
            {
                Success = false,
                IsWaitlistEnabled = result.ResultObject?.IsWaitlistEnabled ?? true,
                Message = error
            });
        }

        // Return a uniform public response so unauthenticated callers cannot enumerate existing waitlist subscribers
        return Ok(new BackInStockSubscribeResultDto
        {
            Success = true,
            IsWaitlistEnabled = result.ResultObject.IsWaitlistEnabled,
            AlreadySubscribed = false,
            Message = "You're on the waitlist! We'll email you as soon as this item is back in stock."
        });
    }

    [HttpPost("unsubscribe")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Unsubscribe([FromBody] UnsubscribeBackInStockDto dto, CancellationToken ct = default)
    {
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var limit = rateLimiter.TryAcquire($"waitlist-unsub:{ip}", MaxUnsubscribesPerMinutePerIp, TimeSpan.FromMinutes(1));
        if (!limit.IsAllowed)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new { success = false, message = "Too many requests. Please try again shortly." });
        }

        var result = await backInStockService.UnsubscribeByTokenAsync(dto.Token, ct);
        if (!result.Success)
        {
            var error = result.Messages
                .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message
                ?? "This unsubscribe link is invalid or has expired.";
            return BadRequest(new { success = false, message = error });
        }

        return Ok(new { success = true, message = "You have been unsubscribed from back-in-stock notifications." });
    }
}
