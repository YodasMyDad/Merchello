using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.GiftCards.Dtos;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Services;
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

    [HttpGet]
    [ProducesResponseType<GiftCardCheckoutResultDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAppliedGiftCards(CancellationToken ct = default)
    {
        var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        if (basket == null)
        {
            return Ok(new GiftCardCheckoutResultDto { Success = true });
        }

        var session = await checkoutSessionService.GetSessionAsync(basket.Id, ct);
        var displayCtx = await storefrontContextService.GetDisplayContextAsync(ct);

        // Auto-prune stale gift cards from a previous display currency so checkout cannot deadlock
        var matchingCurrencyCards = session.AppliedGiftCards
            .Where(g => string.Equals(g.CurrencyCode, displayCtx.CurrencyCode, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (matchingCurrencyCards.Count != session.AppliedGiftCards.Count)
        {
            await checkoutSessionService.SaveAppliedGiftCardsAsync(basket.Id, matchingCurrencyCards, ct);
        }

        return Ok(BuildCheckoutResult(basket.Total, displayCtx, matchingCurrencyCards));
    }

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

        var displayCtx = await storefrontContextService.GetDisplayContextAsync(ct);
        var presentmentCurrency = displayCtx.CurrencyCode;
        if (!string.Equals(check.CurrencyCode, presentmentCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new GiftCardCheckoutResultDto
            {
                Success = false,
                ErrorMessage = $"Gift card currency ({check.CurrencyCode}) does not match checkout currency ({presentmentCurrency})."
            });
        }

        var displayTotal = currencyService.Round(basket.Total * displayCtx.ExchangeRate, presentmentCurrency);
        var session = await checkoutSessionService.GetSessionAsync(basket.Id, ct);
        var appliedList = session.AppliedGiftCards
            .Where(g => g.GiftCardId != check.GiftCardId.Value &&
                        string.Equals(g.CurrencyCode, presentmentCurrency, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var alreadyApplied = CheckoutGiftCardHelper.SumAppliedAmount(appliedList);
        var remainingBeforeThisCard = Math.Max(0m, currencyService.Round(displayTotal - alreadyApplied, presentmentCurrency));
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
        var appliedAmount = currencyService.Round(Math.Min(requestedAmount, remainingBeforeThisCard), presentmentCurrency);

        appliedList.Add(new AppliedGiftCardSessionItem
        {
            GiftCardId = check.GiftCardId.Value,
            Code = dto.Code.Trim().ToUpperInvariant(),
            Pin = string.IsNullOrWhiteSpace(dto.Pin) ? null : dto.Pin.Trim(),
            MaskedCode = check.MaskedCode ?? giftCardService.MaskCode(dto.Code),
            CurrencyCode = check.CurrencyCode ?? presentmentCurrency,
            AppliedAmount = appliedAmount,
            AvailableBalance = check.CurrentBalance
        });

        await checkoutSessionService.SaveAppliedGiftCardsAsync(basket.Id, appliedList, ct);
        return Ok(BuildCheckoutResult(basket.Total, displayCtx, appliedList));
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

        var displayCtx = await storefrontContextService.GetDisplayContextAsync(ct);
        return Ok(BuildCheckoutResult(basket.Total, displayCtx, updated));
    }

    private GiftCardCheckoutResultDto BuildCheckoutResult(
        decimal basketStoreTotal,
        Core.Storefront.Models.StorefrontDisplayContext displayCtx,
        List<AppliedGiftCardSessionItem> applied)
    {
        var presentmentCurrency = displayCtx.CurrencyCode;
        var displayTotal = currencyService.Round(basketStoreTotal * displayCtx.ExchangeRate, presentmentCurrency);
        var mapped = new List<AppliedGiftCardDto>(applied.Count);
        decimal displayGcTotal = 0m;
        var remainingDisplay = Math.Max(0m, displayTotal);

        foreach (var item in applied)
        {
            if (!string.Equals(item.CurrencyCode, presentmentCurrency, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // AppliedAmount and AvailableBalance are already denominated in the gift card's presentment currency
            var effective = currencyService.Round(Math.Min(item.AppliedAmount, remainingDisplay), presentmentCurrency);
            remainingDisplay = Math.Max(0m, currencyService.Round(remainingDisplay - effective, presentmentCurrency));
            displayGcTotal = currencyService.Round(displayGcTotal + effective, presentmentCurrency);

            var dispAvail = currencyService.Round(item.AvailableBalance, presentmentCurrency);
            mapped.Add(new AppliedGiftCardDto
            {
                GiftCardId = item.GiftCardId,
                MaskedCode = item.MaskedCode,
                CurrencyCode = item.CurrencyCode,
                AppliedAmount = effective,
                FormattedAppliedAmount = currencyService.FormatWithSymbol(effective, displayCtx.CurrencySymbol, displayCtx.DecimalPlaces),
                AvailableBalance = dispAvail,
                FormattedAvailableBalance = currencyService.FormatWithSymbol(dispAvail, displayCtx.CurrencySymbol, displayCtx.DecimalPlaces)
            });
        }

        var displayRemaining = Math.Max(0m, currencyService.Round(displayTotal - displayGcTotal, presentmentCurrency));

        return new GiftCardCheckoutResultDto
        {
            Success = true,
            AppliedGiftCards = mapped,
            GiftCardTotal = displayGcTotal,
            FormattedGiftCardTotal = currencyService.FormatWithSymbol(displayGcTotal, displayCtx.CurrencySymbol, displayCtx.DecimalPlaces),
            RemainingBalanceDue = displayRemaining,
            FormattedRemainingBalanceDue = currencyService.FormatWithSymbol(displayRemaining, displayCtx.CurrencySymbol, displayCtx.DecimalPlaces),
            IsFullyCoveredByGiftCards = mapped.Count > 0 && displayRemaining <= 0m
        };
    }

    private bool TryAcquireRateLimit(string bucket)
    {
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var res = rateLimiter.TryAcquire($"giftcard:{bucket}:{ip}", MaxAttemptsPerMinute, RateLimitWindow);
        return res.IsAllowed;
    }
}
