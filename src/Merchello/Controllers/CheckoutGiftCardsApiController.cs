using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.GiftCards.Dtos;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Filters;
using Merchello.Services;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Api.Common.Attributes;
using Umbraco.Cms.Core.Security;

namespace Merchello.Controllers;

/// <summary>
/// Storefront checkout endpoints for checking gift card balances, applying/removing gift cards,
/// and 1-click Store Credit (<see cref="GiftCardType.StoreCredit"/>) application for authenticated members.
/// Rate-limited to protect against code enumeration.
/// </summary>
[ApiController]
[Route("api/merchello/checkout/gift-cards")]
[ApiExplorerSettings(GroupName = Core.Constants.StorefrontApiName)]
[MapToApi(Core.Constants.StorefrontApiName)]
[AgentCheckoutContext]
public class CheckoutGiftCardsApiController(
    IGiftCardService giftCardService,
    ICheckoutService checkoutService,
    ICheckoutSessionService checkoutSessionService,
    IStorefrontContextService storefrontContextService,
    ICurrencyService currencyService,
    IRateLimiter rateLimiter,
    IMemberManager? memberManager = null,
    ICustomerService? customerService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    ICheckoutPaymentGuardService? paymentGuardService = null,
    ICorsPolicyProvider? corsPolicyProvider = null) : ControllerBase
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
        var (customer, isGuestOnly, hasSubscriptions) = await ResolveAuthenticatedCustomerContextAsync(basket, ct);

        // Auto-prune stale gift cards from a previous display currency or signed-out/switched member
        var (ownerPruned, ownerChanged) = CheckoutGiftCardHelper.PruneForeignAccountStoreCredit(session.AppliedGiftCards, customer?.Id);
        var matchingCurrencyCards = ownerPruned
            .Where(g => string.Equals(g.CurrencyCode, displayCtx.CurrencyCode, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (ownerChanged || matchingCurrencyCards.Count != session.AppliedGiftCards.Count)
        {
            await checkoutSessionService.SaveAppliedGiftCardsAsync(basket.Id, matchingCurrencyCards, ct);
        }

        return Ok(await BuildCheckoutResultAsync(basket, displayCtx, matchingCurrencyCards, customer, isGuestOnly, hasSubscriptions, ct));
    }

    [HttpPost("check-balance")]
    [ProducesResponseType<CheckGiftCardBalanceResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> CheckBalance([FromBody] CheckGiftCardBalanceDto dto, CancellationToken ct = default)
    {
        if (!TryAcquireRateLimit())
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
        if (!TryAcquireRateLimit())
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

        var displayTotal = basket.GetDisplayAmounts(displayCtx, currencyService).Total;
        var session = await checkoutSessionService.GetSessionAsync(basket.Id, ct);
        var (customer, isGuestOnly, hasSubscriptions) = await ResolveAuthenticatedCustomerContextAsync(basket, ct);
        var (ownerPruned, _) = CheckoutGiftCardHelper.PruneForeignAccountStoreCredit(session.AppliedGiftCards, customer?.Id);
        var appliedList = ownerPruned
            .Where(g => g.GiftCardId != check.GiftCardId.Value &&
                        string.Equals(g.CurrencyCode, presentmentCurrency, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var alreadyApplied = CheckoutGiftCardHelper.SumEffectiveCap(appliedList);
        var remainingBeforeThisCard = Math.Max(0m, currencyService.Round(displayTotal - alreadyApplied, presentmentCurrency));
        if (remainingBeforeThisCard <= 0m)
        {
            return BadRequest(new GiftCardCheckoutResultDto
            {
                Success = false,
                ErrorMessage = "Your order total is already fully covered."
            });
        }

        var explicitCap = dto.Amount.HasValue && dto.Amount.Value > 0m
            ? currencyService.Round(dto.Amount.Value, presentmentCurrency)
            : (decimal?)null;
        var requestedAmount = explicitCap.HasValue
            ? Math.Min(explicitCap.Value, check.CurrentBalance)
            : check.CurrentBalance;
        var appliedAmount = currencyService.Round(Math.Min(requestedAmount, remainingBeforeThisCard), presentmentCurrency);

        appliedList.Add(new AppliedGiftCardSessionItem
        {
            GiftCardId = check.GiftCardId.Value,
            Code = dto.Code.Trim().ToUpperInvariant(),
            Pin = string.IsNullOrWhiteSpace(dto.Pin) ? null : dto.Pin.Trim(),
            MaskedCode = check.MaskedCode ?? giftCardService.MaskCode(dto.Code),
            CurrencyCode = check.CurrencyCode ?? presentmentCurrency,
            CardType = check.CardType,
            AppliedAmount = appliedAmount,
            AvailableBalance = check.CurrentBalance,
            MaxApplyAmount = explicitCap
        });

        await checkoutSessionService.SaveAppliedGiftCardsAsync(basket.Id, appliedList, ct);
        return Ok(await BuildCheckoutResultAsync(basket, displayCtx, appliedList, customer, isGuestOnly, hasSubscriptions, ct));
    }

    /// <summary>
    /// 1-click Store Credit application for authenticated members reusing their active, PIN-free
    /// <see cref="GiftCardType.StoreCredit"/> balance in FIFO expiration order. Never accepts or exposes raw codes.
    /// </summary>
    [HttpPost("apply-store-credit")]
    [ProducesResponseType<GiftCardCheckoutResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> ApplyStoreCredit([FromBody] ApplyStoreCreditDto? dto = null, CancellationToken ct = default)
    {
        if (await StorefrontCsrfValidator.ValidateAsync(HttpContext, storeSettingsService, corsPolicyProvider, ct) is { } csrfError)
        {
            return csrfError;
        }

        if (!TryAcquireRateLimit())
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new { error = "Too many requests. Please wait a minute and try again." });
        }

        var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        if (basket == null || basket.LineItems.Count == 0)
        {
            return BadRequest(new GiftCardCheckoutResultDto { Success = false, ErrorMessage = "No items in basket." });
        }

        var (customer, isGuestOnly, hasSubscriptions) = await ResolveAuthenticatedCustomerContextAsync(basket, ct);
        if (isGuestOnly || customer == null)
        {
            return Unauthorized(new GiftCardCheckoutResultDto
            {
                Success = false,
                ErrorMessage = "Please sign in to apply your store credit."
            });
        }

        if (basket.LineItems.Any(li => li.LineItemType == LineItemType.GiftCard))
        {
            return BadRequest(new GiftCardCheckoutResultDto
            {
                Success = false,
                ErrorMessage = "Store credit cannot be used to purchase gift cards."
            });
        }

        var displayCtx = await storefrontContextService.GetDisplayContextAsync(ct);
        var presentmentCurrency = displayCtx.CurrencyCode;

        var storeCreditCards = await giftCardService.GetAvailableStoreCreditForCustomerAsync(
            customer.Id,
            presentmentCurrency,
            ct);

        if (storeCreditCards.Count == 0)
        {
            return BadRequest(new GiftCardCheckoutResultDto
            {
                Success = false,
                ErrorMessage = $"No available store credit found in {presentmentCurrency}."
            });
        }

        var displayTotal = basket.GetDisplayAmounts(displayCtx, currencyService).Total;
        var session = await checkoutSessionService.GetSessionAsync(basket.Id, ct);
        var (allocated, appliedList, allocationError) = CheckoutGiftCardHelper.AllocateStoreCreditToSession(
            session.AppliedGiftCards,
            storeCreditCards,
            customer.Id,
            displayTotal,
            presentmentCurrency,
            dto?.Amount,
            giftCardService,
            currencyService);

        if (!allocated)
        {
            return BadRequest(new GiftCardCheckoutResultDto
            {
                Success = false,
                ErrorMessage = allocationError ?? "Unable to apply store credit."
            });
        }

        await checkoutSessionService.SaveAppliedGiftCardsAsync(basket.Id, appliedList, ct);
        return Ok(await BuildCheckoutResultAsync(basket, displayCtx, appliedList, customer, isGuestOnly, hasSubscriptions, ct));
    }

    /// <summary>
    /// Removes all account-applied Store Credit cards from the active checkout session in 1 click.
    /// </summary>
    [HttpDelete("store-credit")]
    [ProducesResponseType<GiftCardCheckoutResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> RemoveStoreCredit(CancellationToken ct = default)
    {
        if (await StorefrontCsrfValidator.ValidateAsync(HttpContext, storeSettingsService, corsPolicyProvider, ct) is { } csrfError)
        {
            return csrfError;
        }

        var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        if (basket == null)
        {
            return BadRequest(new GiftCardCheckoutResultDto { Success = false, ErrorMessage = "No active basket." });
        }

        var (customer, isGuestOnly, hasSubscriptions) = await ResolveAuthenticatedCustomerContextAsync(basket, ct);
        var session = await checkoutSessionService.GetSessionAsync(basket.Id, ct);
        var updated = session.AppliedGiftCards
            .Where(g => !(g.CardType == GiftCardType.StoreCredit && g.OwnerCustomerId.HasValue))
            .ToList();
        await checkoutSessionService.SaveAppliedGiftCardsAsync(basket.Id, updated, ct);

        var displayCtx = await storefrontContextService.GetDisplayContextAsync(ct);
        return Ok(await BuildCheckoutResultAsync(basket, displayCtx, updated, customer, isGuestOnly, hasSubscriptions, ct));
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
        var (customer, isGuestOnly, hasSubscriptions) = await ResolveAuthenticatedCustomerContextAsync(basket, ct);
        return Ok(await BuildCheckoutResultAsync(basket, displayCtx, updated, customer, isGuestOnly, hasSubscriptions, ct));
    }

    private async Task<(Customer? Customer, bool IsGuestOnly, bool HasSubscriptions)> ResolveAuthenticatedCustomerContextAsync(
        Basket basket,
        CancellationToken ct)
    {
        var hasSubscriptions = paymentGuardService?.BasketHasSubscriptionProducts(basket) ?? false;
        var isGuestOnly = false;
        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
            var hasDigital = await checkoutService.BasketHasDigitalProductsAsync(
                new BasketHasDigitalProductsParameters { Basket = basket },
                ct);
            isGuestOnly = runtime.Checkout.GuestCheckoutPolicy == GuestCheckoutPolicy.GuestOnly &&
                          !hasDigital &&
                          !hasSubscriptions;
        }

        if (isGuestOnly || memberManager == null || customerService == null)
        {
            return (null, isGuestOnly, hasSubscriptions);
        }

        var member = await memberManager.GetCurrentMemberAsync();
        if (member == null)
        {
            return (null, false, hasSubscriptions);
        }

        var customer = await customerService.GetByMemberKeyAsync(member.Key, ct);
        return (customer is { IsAnonymized: false } ? customer : null, false, hasSubscriptions);
    }

    private async Task<GiftCardCheckoutResultDto> BuildCheckoutResultAsync(
        Basket basket,
        Core.Storefront.Models.StorefrontDisplayContext displayCtx,
        List<AppliedGiftCardSessionItem> applied,
        Customer? customer,
        bool isGuestOnly,
        bool hasSubscriptions,
        CancellationToken ct)
    {
        var presentmentCurrency = displayCtx.CurrencyCode;
        var displayTotal = basket.GetDisplayAmounts(displayCtx, currencyService).Total;
        var mapped = new List<AppliedGiftCardDto>(applied.Count);
        decimal displayGcTotal = 0m;
        var remainingDisplay = Math.Max(0m, displayTotal);

        foreach (var item in applied)
        {
            if (!string.Equals(item.CurrencyCode, presentmentCurrency, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // AppliedAmount and AvailableBalance are already denominated in the gift card's presentment currency.
            // Uncapped cards (MaxApplyAmount == null) automatically scale up to AvailableBalance if the basket grows.
            var cardCap = item.MaxApplyAmount is > 0m
                ? Math.Min(item.MaxApplyAmount.Value, item.AvailableBalance > 0m ? item.AvailableBalance : item.MaxApplyAmount.Value)
                : (item.AvailableBalance > 0m ? item.AvailableBalance : item.AppliedAmount);
            var effective = currencyService.Round(Math.Min(Math.Max(0m, cardCap), remainingDisplay), presentmentCurrency);
            remainingDisplay = Math.Max(0m, currencyService.Round(remainingDisplay - effective, presentmentCurrency));
            displayGcTotal = currencyService.Round(displayGcTotal + effective, presentmentCurrency);

            var dispAvail = currencyService.Round(item.AvailableBalance, presentmentCurrency);
            mapped.Add(new AppliedGiftCardDto
            {
                GiftCardId = item.GiftCardId,
                MaskedCode = item.MaskedCode,
                CurrencyCode = item.CurrencyCode,
                CardType = item.CardType,
                AppliedAmount = effective,
                FormattedAppliedAmount = currencyService.FormatWithSymbol(effective, displayCtx.CurrencySymbol, displayCtx.DecimalPlaces),
                AvailableBalance = dispAvail,
                FormattedAvailableBalance = currencyService.FormatWithSymbol(dispAvail, displayCtx.CurrencySymbol, displayCtx.DecimalPlaces)
            });
        }

        var displayRemaining = Math.Max(0m, currencyService.Round(displayTotal - displayGcTotal, presentmentCurrency));

        AvailableStoreCreditDto? availableStoreCredit = null;
        if (!isGuestOnly && customer != null)
        {
            var storeCreditCards = await giftCardService.GetAvailableStoreCreditForCustomerAsync(
                customer.Id,
                presentmentCurrency,
                ct);
            availableStoreCredit = CheckoutGiftCardHelper.BuildAvailableStoreCreditSummary(
                storeCreditCards,
                mapped,
                basket,
                displayTotal,
                displayCtx,
                currencyService,
                hasSubscriptions);
        }

        return new GiftCardCheckoutResultDto
        {
            Success = true,
            AppliedGiftCards = mapped,
            GiftCardTotal = displayGcTotal,
            FormattedGiftCardTotal = currencyService.FormatWithSymbol(displayGcTotal, displayCtx.CurrencySymbol, displayCtx.DecimalPlaces),
            RemainingBalanceDue = displayRemaining,
            FormattedRemainingBalanceDue = currencyService.FormatWithSymbol(displayRemaining, displayCtx.CurrencySymbol, displayCtx.DecimalPlaces),
            IsFullyCoveredByGiftCards = mapped.Count > 0 && displayRemaining <= 0m,
            AvailableStoreCredit = availableStoreCredit
        };
    }

    private bool TryAcquireRateLimit()
    {
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var res = rateLimiter.TryAcquire($"giftcard:{ip}", MaxAttemptsPerMinute, RateLimitWindow);
        return res.IsAllowed;
    }
}
