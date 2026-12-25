using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.Protocols.UCP;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Merchello.Services;

/// <summary>
/// Web implementation of <see cref="IPendingDiscountCodeService"/> backed by a DataProtection-signed,
/// store-partitioned HttpOnly cookie and per-request HttpContext cache.
/// </summary>
public class PendingDiscountCodeService(
    IHttpContextAccessor httpContextAccessor,
    IDataProtectionProvider dataProtectionProvider,
    ICheckoutService checkoutService,
    ICheckoutDiscountService checkoutDiscountService,
    ICheckoutSessionService checkoutSessionService,
    IOptions<MerchelloSettings> settings,
    ILogger<PendingDiscountCodeService> logger,
    IStoreContext? storeContext = null) : IPendingDiscountCodeService
{
    private const string HttpContextItemKey = "Merchello.PendingDiscountCode";
    private const string ProtectorPurpose = "Merchello.PendingDiscount.v1";
    private const int MaxCodeLength = 100;
    private static readonly TimeSpan CookieLifetime = TimeSpan.FromDays(7);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private sealed record PendingDiscountCookiePayload(
        string Code,
        Guid? StoreId,
        DateTime ExpiresUtc);

    public bool SetPendingCode(string? code)
    {
        var normalized = NormalizeCode(code);
        var context = httpContextAccessor.HttpContext;
        if (normalized == null || context == null)
        {
            return false;
        }

        try
        {
            var expiresUtc = DateTime.UtcNow.Add(CookieLifetime);
            var payload = new PendingDiscountCookiePayload(
                normalized,
                ResolveActiveStoreId(),
                expiresUtc);

            var protector = dataProtectionProvider.CreateProtector(ResolveProtectorPurpose());
            var encrypted = protector.Protect(JsonSerializer.Serialize(payload, JsonOptions));
            var cookieName = StorefrontCookieHelper.ResolveCookieName(
                Core.Constants.Cookies.PendingDiscountCode,
                storeContext);

            context.Response.Cookies.Append(
                cookieName,
                encrypted,
                StorefrontCookieHelper.BuildAppendOptions(
                    settings.Value.Cookies,
                    context,
                    expires: new DateTimeOffset(expiresUtc, TimeSpan.Zero),
                    httpOnly: true,
                    defaultSameSite: SameSiteMode.Lax,
                    requireSecureWhenDefault: false,
                    isEssential: true));

            context.Items[HttpContextItemKey] = normalized;
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to persist pending discount code cookie.");
            return false;
        }
    }

    public string? GetPendingCode()
    {
        var context = httpContextAccessor.HttpContext;
        if (context == null)
        {
            return null;
        }

        if (context.Items.TryGetValue(HttpContextItemKey, out var cached))
        {
            return cached as string;
        }

        var cookieName = StorefrontCookieHelper.ResolveCookieName(
            Core.Constants.Cookies.PendingDiscountCode,
            storeContext);
        if (!context.Request.Cookies.TryGetValue(cookieName, out var cookieValue) ||
            string.IsNullOrWhiteSpace(cookieValue))
        {
            return null;
        }

        try
        {
            var protector = dataProtectionProvider.CreateProtector(ResolveProtectorPurpose());
            var decrypted = protector.Unprotect(cookieValue);
            var payload = JsonSerializer.Deserialize<PendingDiscountCookiePayload>(decrypted, JsonOptions);
            if (payload == null || payload.ExpiresUtc <= DateTime.UtcNow)
            {
                ClearPendingCode();
                return null;
            }

            var activeStoreId = ResolveActiveStoreId();
            if (activeStoreId.HasValue && payload.StoreId.HasValue && payload.StoreId.Value != activeStoreId.Value)
            {
                ClearPendingCode();
                return null;
            }

            if (activeStoreId.HasValue && !payload.StoreId.HasValue && storeContext is { IsDefaultStore: false })
            {
                ClearPendingCode();
                return null;
            }

            var normalized = NormalizeCode(payload.Code);
            if (normalized == null)
            {
                ClearPendingCode();
                return null;
            }

            context.Items[HttpContextItemKey] = normalized;
            return normalized;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to read pending discount code cookie; clearing.");
            ClearPendingCode();
            return null;
        }
    }

    public void ClearPendingCode()
    {
        var context = httpContextAccessor.HttpContext;
        if (context == null)
        {
            return;
        }

        // Cache explicit null sentinel so subsequent GetPendingCode() calls in the same HTTP request
        // do not re-read the still-present incoming Request.Cookies header after ClearPendingCode().
        context.Items[HttpContextItemKey] = null;
        var cookieName = StorefrontCookieHelper.ResolveCookieName(
            Core.Constants.Cookies.PendingDiscountCode,
            storeContext);
        context.Response.Cookies.Delete(
            cookieName,
            StorefrontCookieHelper.BuildDeleteOptions(
                settings.Value.Cookies,
                context,
                httpOnly: true,
                defaultSameSite: SameSiteMode.Lax,
                requireSecureWhenDefault: false));
    }

    public async Task<Basket?> TryApplyPendingCodeToBasketAsync(
        Basket basket,
        string? countryCode = null,
        CancellationToken cancellationToken = default)
    {
        var pendingCode = GetPendingCode();
        if (string.IsNullOrWhiteSpace(pendingCode))
        {
            return null;
        }

        // The checkout of an agent is not the visitor's own cart: their code waits for that.
        if (AgentBasket.IsAgentBasket(basket))
        {
            return null;
        }

        // Draft-locked baskets cannot have discounts modified.
        if (QuotedBasket.IsQuote(basket))
        {
            return null;
        }

        // Wait until at least one non-discount line item is in the basket before attempting application.
        if (basket.LineItems.All(li => li.LineItemType == Core.Accounting.Models.LineItemType.Discount))
        {
            return null;
        }

        // Already applied on this basket -> clear pending cookie so we don't retry on future requests.
        if (HasCodeApplied(basket, pendingCode))
        {
            ClearPendingCode();
            return null;
        }

        const int maxConcurrencyRetries = 3;
        var currentBasket = basket;
        for (var attempt = 0; attempt < maxConcurrencyRetries; attempt++)
        {
            if (attempt > 0)
            {
                var reloaded = await checkoutService.GetBasketByIdAsync(
                    new GetBasketByIdParameters { BasketId = basket.Id },
                    cancellationToken);
                if (reloaded == null)
                {
                    return null;
                }

                currentBasket = reloaded;
                if (HasCodeApplied(currentBasket, pendingCode))
                {
                    ClearPendingCode();
                    return currentBasket;
                }
            }

            var effectiveCountry = !string.IsNullOrWhiteSpace(countryCode)
                ? countryCode
                : currentBasket.ShippingAddress?.CountryCode;

            var applyResult = await checkoutDiscountService.ApplyDiscountCodeAsync(
                currentBasket,
                pendingCode,
                effectiveCountry,
                cancellationToken);

            if (!applyResult.Success || applyResult.ResultObject == null)
            {
                var errorMessage = applyResult.Messages
                    .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message;

                // Clear permanently invalid/expired/used-up codes so we don't keep retrying on every request.
                // Preserve the pending code when the cart simply doesn't yet meet minimum spend or item criteria.
                if (IsPermanentlyInvalidDiscountError(errorMessage))
                {
                    ClearPendingCode();
                }

                return null;
            }

            try
            {
                await checkoutService.SaveBasketAsync(
                    new SaveBasketParameters { Basket = applyResult.ResultObject },
                    cancellationToken);
                checkoutSessionService.CacheBasket(applyResult.ResultObject);
                ClearPendingCode();
                logger.LogInformation(
                    "Auto-applied pending discount code {Code} to basket {BasketId}.",
                    pendingCode,
                    applyResult.ResultObject.Id);
                return applyResult.ResultObject;
            }
            catch (DbUpdateConcurrencyException) when (attempt < maxConcurrencyRetries - 1)
            {
                logger.LogWarning(
                    "Basket {BasketId} modified concurrently while auto-applying pending discount {Code} (attempt {Attempt}).",
                    basket.Id,
                    pendingCode,
                    attempt + 1);
            }
        }

        return null;
    }

    private static bool HasCodeApplied(Basket basket, string code)
    {
        return basket.LineItems.Any(li =>
            li.LineItemType == Core.Accounting.Models.LineItemType.Discount &&
            li.ExtendedData.TryGetValue(Core.Constants.ExtendedDataKeys.DiscountCode, out var rawCode) &&
            string.Equals(rawCode.UnwrapJsonElement()?.ToString()?.Trim(), code, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsPermanentlyInvalidDiscountError(string? errorMessage)
    {
        if (string.IsNullOrWhiteSpace(errorMessage))
        {
            return false;
        }

        return errorMessage.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
               errorMessage.Contains("invalid", StringComparison.OrdinalIgnoreCase) ||
               errorMessage.Contains("expired", StringComparison.OrdinalIgnoreCase) ||
               errorMessage.Contains("disabled", StringComparison.OrdinalIgnoreCase) ||
               errorMessage.Contains("usage limit", StringComparison.OrdinalIgnoreCase) ||
               errorMessage.Contains("already used", StringComparison.OrdinalIgnoreCase) ||
               errorMessage.Contains("not yet active", StringComparison.OrdinalIgnoreCase);
    }

    internal static string? NormalizeCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        var trimmed = code.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxCodeLength)
        {
            return null;
        }

        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch))
            {
                return null;
            }
        }

        return trimmed;
    }

    private Guid? ResolveActiveStoreId() =>
        storeContext?.CurrentStoreId is { } id && id != Guid.Empty ? id : null;

    private string ResolveProtectorPurpose()
    {
        if (storeContext == null ||
            storeContext.IsDefaultStore ||
            storeContext.CurrentStoreId == Guid.Empty)
        {
            return ProtectorPurpose;
        }

        return $"{ProtectorPurpose}:{storeContext.CurrentStoreId:N}";
    }
}
