using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.GiftCards.Dtos;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Api.Common.Attributes;

namespace Merchello.Controllers;

/// <summary>
/// Storefront checkout endpoints for checking gift card balances and applying/removing gift cards in split-tender checkout.
/// Rate-limited to protect against code enumeration.
/// </summary>
[ApiController]
[Route("api/merchello/checkout/gift-cards")]
[ApiExplorerSettings(GroupName = Core.Constants.StorefrontApiName)]
[MapToApi(Core.Constants.StorefrontApiName)]
public class CheckoutGiftCardsApiController(
    IGiftCardService giftCardService,
    ICheckoutService checkoutService,
    ICheckoutSessionService checkoutSessionService,
    IStorefrontContextService storefrontContextService,
    ICurrencyService currencyService,
    IRateLimiter rateLimiter) : ControllerBase
{
    private static readonly TimeSpan RateLimitWindow = TimeSpan.FromMinutes(1);
    private const int MaxAttemptsPerMinute = 10;

    [HttpPost("check-balance")]
    [ProducesResponseType<CheckGiftCardBalanceResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> CheckBalance([FromBody] CheckGiftCardBalanceDto dto, CancellationToken ct = default)
    {
        if (!TryAcquireRateLimit("check"))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new { error = "Too many gift card requests. Please wait a minute and try again." });
        }

        var result = await giftCardService.CheckBalanceAsync(dto.Code, dto.Pin, ct);
        return Ok(new CheckGiftCardBalanceResultDto
        {
            IsValid = result.IsValid,
            MaskedCode = result.MaskedCode,
            CurrentBalance = result.IsValid ? result.CurrentBalance : null,
            CurrencyCode = result.IsValid ? result.CurrencyCode : null,
            ExpirationDate = result.IsValid ? result.ExpirationDate : null,
            ErrorMessage = result.ErrorMessage
        });
    }

    [HttpPost("apply")]
    [ProducesResponseType<GiftCardCheckoutResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> ApplyGiftCard([FromBody] ApplyGiftCardDto dto, CancellationToken ct = default)
    {
        if (!TryAcquireRateLimit("apply"))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new { error = "Too many gift card attempts. Please wait a minute and try again." });
        }

        var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        if (basket == null || basket.LineItems.Count == 0)
        {
            return BadRequest(new GiftCardCheckoutResultDto { Success = false, ErrorMessage = "No items in basket." });
        }

        // Prevent purchasing gift cards with a gift card
        if (basket.LineItems.Any(li => li.LineItemType == LineItemType.GiftCard))
        {
            return BadRequest(new GiftCardCheckoutResultDto
            {
                Success = false,
                ErrorMessage = "Gift cards cannot be used to purchase other gift cards."
            });
        }

        var check = await giftCardService.CheckBalanceAsync(dto.Code, dto.Pin, ct);
        if (!check.IsValid || !check.GiftCardId.HasValue)
        {
            return BadRequest(new GiftCardCheckoutResultDto
            {
                Success = false,
                ErrorMessage = check.ErrorMessage ?? "Invalid gift card."
            });
        }

        var basketCurrency = basket.Currency ?? check.CurrencyCode ?? "USD";
        if (!string.Equals(check.CurrencyCode, basketCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new GiftCardCheckoutResultDto
            {
                Success = false,
                ErrorMessage = $"Gift card currency ({check.CurrencyCode}) does not match checkout currency ({basketCurrency})."
            });
        }

        var session = await checkoutSessionService.GetSessionAsync(basket.Id, ct);
        var appliedList = session.AppliedGiftCards
            .Where(g => g.GiftCardId != check.GiftCardId.Value)
            .ToList();

        var alreadyApplied = session.GetAppliedGiftCardsTotal(check.GiftCardId.Value);
        var remainingBeforeThisCard = Math.Max(0m, currencyService.Round(basket.Total - alreadyApplied, basketCurrency));
        if (remainingBeforeThisCard <= 0m)
        {
            return BadRequest(new GiftCardCheckoutResultDto
            {
                Success = false,
                ErrorMessage = "Your order total is already fully covered."
            });
        }

        var requestedAmount = dto.Amount.HasValue && dto.Amount.Value > 0m
            ? Math.Min(dto.Amount.Value, check.CurrentBalance)
            : check.CurrentBalance;
        var appliedAmount = currencyService.Round(Math.Min(requestedAmount, remainingBeforeThisCard), basketCurrency);

        appliedList.Add(new AppliedGiftCardSessionItem
        {
            GiftCardId = check.GiftCardId.Value,
            Code = dto.Code.Trim().ToUpperInvariant(),
            Pin = string.IsNullOrWhiteSpace(dto.Pin) ? null : dto.Pin.Trim(),
            MaskedCode = check.MaskedCode ?? giftCardService.MaskCode(dto.Code),
            CurrencyCode = check.CurrencyCode ?? basketCurrency,
            AppliedAmount = appliedAmount,
            AvailableBalance = check.CurrentBalance
        });

        await checkoutSessionService.SaveAppliedGiftCardsAsync(basket.Id, appliedList, ct);
        return Ok(await BuildCheckoutResultAsync(basket.Total, basketCurrency, appliedList, ct));
    }

    [HttpDelete("{giftCardId:guid}")]
    [ProducesResponseType<GiftCardCheckoutResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> RemoveGiftCard(Guid giftCardId, CancellationToken ct = default)
    {
        var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        if (basket == null)
        {
            return BadRequest(new GiftCardCheckoutResultDto { Success = false, ErrorMessage = "No active basket." });
        }

        var session = await checkoutSessionService.GetSessionAsync(basket.Id, ct);
        var updated = session.AppliedGiftCards.Where(g => g.GiftCardId != giftCardId).ToList();
        await checkoutSessionService.SaveAppliedGiftCardsAsync(basket.Id, updated, ct);

        return Ok(await BuildCheckoutResultAsync(basket.Total, basket.Currency ?? "USD", updated, ct));
    }

    private async Task<GiftCardCheckoutResultDto> BuildCheckoutResultAsync(
        decimal basketStoreTotal,
        string storeCurrencyCode,
        List<AppliedGiftCardSessionItem> applied,
        CancellationToken ct)
    {
        var displayCtx = await storefrontContextService.GetDisplayContextAsync(ct);
        var mapped = new List<AppliedGiftCardDto>(applied.Count);
        decimal storeTotalApplied = 0m;
        var remainingStore = Math.Max(0m, basketStoreTotal);

        foreach (var item in applied)
        {
            var effective = currencyService.Round(Math.Min(item.AppliedAmount, remainingStore), storeCurrencyCode);
            remainingStore = Math.Max(0m, currencyService.Round(remainingStore - effective, storeCurrencyCode));
            storeTotalApplied += effective;

            var dispApplied = currencyService.Round(effective * displayCtx.ExchangeRate, displayCtx.CurrencyCode);
            var dispAvail = currencyService.Round(item.AvailableBalance * displayCtx.ExchangeRate, displayCtx.CurrencyCode);
            mapped.Add(new AppliedGiftCardDto
            {
                GiftCardId = item.GiftCardId,
                MaskedCode = item.MaskedCode,
                CurrencyCode = item.CurrencyCode,
                AppliedAmount = dispApplied,
                FormattedAppliedAmount = currencyService.FormatWithSymbol(dispApplied, displayCtx.CurrencySymbol, displayCtx.DecimalPlaces),
                AvailableBalance = dispAvail,
                FormattedAvailableBalance = currencyService.FormatWithSymbol(dispAvail, displayCtx.CurrencySymbol, displayCtx.DecimalPlaces)
            });
        }

        var displayTotal = currencyService.Round(basketStoreTotal * displayCtx.ExchangeRate, displayCtx.CurrencyCode);
        var displayGcTotal = currencyService.Round(storeTotalApplied * displayCtx.ExchangeRate, displayCtx.CurrencyCode);
        var displayRemaining = Math.Max(0m, currencyService.Round(displayTotal - displayGcTotal, displayCtx.CurrencyCode));

        return new GiftCardCheckoutResultDto
        {
            Success = true,
            AppliedGiftCards = mapped,
            GiftCardTotal = displayGcTotal,
            FormattedGiftCardTotal = currencyService.FormatWithSymbol(displayGcTotal, displayCtx.CurrencySymbol, displayCtx.DecimalPlaces),
            RemainingBalanceDue = displayRemaining,
            FormattedRemainingBalanceDue = currencyService.FormatWithSymbol(displayRemaining, displayCtx.CurrencySymbol, displayCtx.DecimalPlaces),
            IsFullyCoveredByGiftCards = mapped.Count > 0 && remainingStore <= 0m
        };
    }

    private bool TryAcquireRateLimit(string bucket)
    {
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var res = rateLimiter.TryAcquire($"giftcard:{bucket}:{ip}", MaxAttemptsPerMinute, RateLimitWindow);
        return res.IsAllowed;
    }
}
