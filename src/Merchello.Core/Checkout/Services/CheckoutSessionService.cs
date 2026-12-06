using System.Text.Json;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Upsells.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Manages checkout session state in HttpContext.Session.
/// </summary>
public class CheckoutSessionService(
    IHttpContextAccessor httpContextAccessor,
    IOptions<CheckoutSettings> checkoutSettings,
    ILogger<CheckoutSessionService> logger) : ICheckoutSessionService
{
    private readonly CheckoutSettings _settings = checkoutSettings.Value;

    private const string SessionKeyPrefix = "MerchelloCheckout_";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <inheritdoc />
    public Task<CheckoutSession> GetSessionAsync(Guid basketId, CancellationToken ct = default)
    {
        var session = GetHttpSession();
        var key = GetSessionKey(basketId);

        var json = session.GetString(key);
        if (string.IsNullOrEmpty(json))
        {
            return Task.FromResult(CreateFreshSession(basketId));
        }

        var checkoutSession = JsonSerializer.Deserialize<CheckoutSession>(json, JsonOptions);
        if (checkoutSession == null)
        {
            return Task.FromResult(CreateFreshSession(basketId));
        }

        // Validate session freshness (skip for sessions without timestamps - backward compatibility)
        if (checkoutSession.CreatedAt != default && IsSessionExpired(checkoutSession))
        {
            if (_settings.LogSessionExpirations)
            {
                logger.LogWarning(
                    "Checkout session expired for basket {BasketId}. Created: {CreatedAt}, LastActivity: {LastActivity}",
                    basketId, checkoutSession.CreatedAt, checkoutSession.LastActivityAt);
            }

            // Clear expired session and return fresh
            session.Remove(key);
            return Task.FromResult(CreateFreshSession(basketId));
        }

        // Throttle sliding-expiration writes on pure reads to avoid unnecessary session lock contention
        // under concurrent checkout requests while still keeping active sessions alive.
        if (_settings.SessionSlidingTimeoutMinutes > 0)
        {
            var now = DateTime.UtcNow;
            var writeThrottle = TimeSpan.FromMinutes(Math.Min(1.0, _settings.SessionSlidingTimeoutMinutes / 2.0));
            if (checkoutSession.LastActivityAt == default || now - checkoutSession.LastActivityAt >= writeThrottle)
            {
                checkoutSession.LastActivityAt = now;
                SaveSession(basketId, checkoutSession);
            }
        }

        return Task.FromResult(checkoutSession);
    }

    private CheckoutSession CreateFreshSession(Guid basketId) => new()
    {
        BasketId = basketId,
        CurrentStep = CheckoutStep.Information,
        CreatedAt = DateTime.UtcNow,
        LastActivityAt = DateTime.UtcNow
    };

    private bool IsSessionExpired(CheckoutSession checkoutSession)
    {
        var now = DateTime.UtcNow;

        // Check absolute timeout (if enabled)
        if (_settings.SessionAbsoluteTimeoutMinutes > 0)
        {
            var absoluteExpiry = checkoutSession.CreatedAt.AddMinutes(_settings.SessionAbsoluteTimeoutMinutes);
            if (now > absoluteExpiry)
            {
                return true;
            }
        }

        // Check sliding timeout (if enabled)
        if (_settings.SessionSlidingTimeoutMinutes > 0)
        {
            var slidingExpiry = checkoutSession.LastActivityAt.AddMinutes(_settings.SessionSlidingTimeoutMinutes);
            if (now > slidingExpiry)
            {
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc />
    public async Task SaveAddressesAsync(SaveSessionAddressesParameters parameters, CancellationToken ct = default)
    {
        var checkoutSession = await GetSessionAsync(parameters.BasketId, ct);

        // Determine new shipping address
        var newShippingAddress = parameters.SameAsBilling
            ? parameters.Billing
            : (parameters.Shipping ?? parameters.Billing);

        // If shipping country changed, clear shipping selections and quotes as they may no longer be valid
        var oldShippingCountry = checkoutSession.ShippingAddress.CountryCode;
        var newShippingCountry = newShippingAddress.CountryCode;
        var oldShippingRegion = checkoutSession.ShippingAddress.CountyState?.RegionCode;
        var newShippingRegion = newShippingAddress.CountyState?.RegionCode;
        var oldShippingPostal = checkoutSession.ShippingAddress.PostalCode;
        var newShippingPostal = newShippingAddress.PostalCode;

        if (!string.Equals(oldShippingCountry, newShippingCountry, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(oldShippingRegion, newShippingRegion, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(oldShippingPostal, newShippingPostal, StringComparison.OrdinalIgnoreCase))
        {
            checkoutSession.SelectedShippingOptions.Clear();
            checkoutSession.SelectedDeliveryDates.Clear();
            checkoutSession.QuotedShippingCosts.Clear();
        }

        checkoutSession.BillingAddress = parameters.Billing;
        checkoutSession.ShippingAddress = newShippingAddress;
        checkoutSession.ShippingSameAsBilling = parameters.SameAsBilling;
        checkoutSession.AcceptsMarketing = parameters.AcceptsMarketing;

        SaveSession(parameters.BasketId, checkoutSession);
    }

    /// <inheritdoc />
    public async Task SetCurrentStepAsync(Guid basketId, CheckoutStep step, CancellationToken ct = default)
    {
        var checkoutSession = await GetSessionAsync(basketId, ct);
        checkoutSession.CurrentStep = step;
        SaveSession(basketId, checkoutSession);
    }

    /// <inheritdoc />
    public async Task SaveShippingSelectionsAsync(SaveSessionShippingSelectionsParameters parameters, CancellationToken ct = default)
    {
        var checkoutSession = await GetSessionAsync(parameters.BasketId, ct);
        checkoutSession.SelectedShippingOptions = parameters.Selections;

        if (parameters.DeliveryDates != null)
        {
            checkoutSession.SelectedDeliveryDates = parameters.DeliveryDates;
        }

        if (parameters.QuotedCosts != null)
        {
            checkoutSession.QuotedShippingCosts = parameters.QuotedCosts;
        }

        SaveSession(parameters.BasketId, checkoutSession);
    }

    /// <inheritdoc />
    public Task ClearSessionAsync(Guid basketId, CancellationToken ct = default)
    {
        var session = GetHttpSession();
        var key = GetSessionKey(basketId);
        session.Remove(key);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task SaveEmailAsync(Guid basketId, string email, CancellationToken ct = default)
    {
        var checkoutSession = await GetSessionAsync(basketId, ct);
        checkoutSession.BillingAddress.Email = email;
        SaveSession(basketId, checkoutSession);
    }

    /// <inheritdoc />
    public async Task AddUpsellImpressionsAsync(AddUpsellImpressionsParameters parameters, CancellationToken ct = default)
    {
        if (parameters.Impressions.Count == 0)
        {
            return;
        }

        var checkoutSession = await GetSessionAsync(parameters.BasketId, ct);

        foreach (var impression in parameters.Impressions)
        {
            if (impression.ProductIds.Count == 0)
            {
                continue;
            }

            var existing = checkoutSession.UpsellImpressions
                .FirstOrDefault(i => i.UpsellRuleId == impression.UpsellRuleId &&
                                     i.DisplayLocation == impression.DisplayLocation);

            if (existing == null)
            {
                checkoutSession.UpsellImpressions.Add(new UpsellImpressionRecord
                {
                    UpsellRuleId = impression.UpsellRuleId,
                    DisplayLocation = impression.DisplayLocation,
                    ProductIds = impression.ProductIds.Distinct().ToList(),
                    Timestamp = impression.Timestamp == default ? DateTime.UtcNow : impression.Timestamp
                });
                continue;
            }

            var merged = existing.ProductIds.Concat(impression.ProductIds)
                .Distinct()
                .ToList();

            existing.ProductIds = merged;
            existing.Timestamp = impression.Timestamp == default
                ? DateTime.UtcNow
                : impression.Timestamp;
        }

        SaveSession(parameters.BasketId, checkoutSession);
    }

    /// <inheritdoc />
    public async Task SetInvoiceIdAsync(Guid basketId, Guid invoiceId, CancellationToken ct = default)
    {
        var checkoutSession = await GetSessionAsync(basketId, ct);
        checkoutSession.InvoiceId = invoiceId;
        SaveSession(basketId, checkoutSession);
    }

    /// <inheritdoc />
    public async Task TrackRemovedAutoAddAsync(Guid basketId, RemovedAutoAddRecord record, CancellationToken ct = default)
    {
        var checkoutSession = await GetSessionAsync(basketId, ct);

        var alreadyTracked = checkoutSession.RemovedAutoAddUpsells
            .Any(r => r.UpsellRuleId == record.UpsellRuleId && r.ProductId == record.ProductId);

        if (!alreadyTracked)
        {
            checkoutSession.RemovedAutoAddUpsells.Add(record);
            SaveSession(basketId, checkoutSession);
        }
    }

    private const string BasketCacheKey = "merchello:Basket";

    /// <inheritdoc />
    public void CacheBasket(Basket basket)
    {
        if (httpContextAccessor.HttpContext != null)
            httpContextAccessor.HttpContext.Items[BasketCacheKey] = basket;
    }

    /// <inheritdoc />
    public Basket? GetCachedBasket()
    {
        if (httpContextAccessor.HttpContext?.Items.TryGetValue(BasketCacheKey, out var cached) == true && cached is Basket basket)
            return basket;
        return null;
    }

    private ISession GetHttpSession()
    {
        var context = httpContextAccessor.HttpContext
            ?? throw new InvalidOperationException("HttpContext is not available");
        return context.Session;
    }

    private static string GetSessionKey(Guid basketId) => $"{SessionKeyPrefix}{basketId}";

    private void SaveSession(Guid basketId, CheckoutSession checkoutSession)
    {
        checkoutSession.LastActivityAt = DateTime.UtcNow;
        var session = GetHttpSession();
        var key = GetSessionKey(basketId);
        var json = JsonSerializer.Serialize(checkoutSession, JsonOptions);
        session.SetString(key, json);
    }
}
