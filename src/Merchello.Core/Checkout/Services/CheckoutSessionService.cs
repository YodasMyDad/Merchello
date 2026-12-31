using System.Text.Json;
using Merchello.Core.Checkout.Models;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.Services;
using Merchello.Core.Protocols.Services.Interfaces;
using Merchello.Core.Upsells.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Manages checkout session state in HttpContext.Session for browser shoppers,
/// and seamlessly persists via <see cref="IProtocolSessionStore"/> for stateless protocol requests (e.g., UCP).
/// </summary>
public class CheckoutSessionService(
    IHttpContextAccessor httpContextAccessor,
    IOptions<CheckoutSettings> checkoutSettings,
    ILogger<CheckoutSessionService> logger,
    IProtocolSessionStore? protocolSessionStore = null) : ICheckoutSessionService
{
    private readonly CheckoutSettings _settings = checkoutSettings.Value;

    private const string SessionKeyPrefix = "MerchelloCheckout_";
    private const string AgentIdentityItemKey = "Merchello.AgentIdentity";
    private const string ProtocolSessionCacheItemKey = "merchello:ProtocolCheckoutSessions";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <inheritdoc />
    public async Task<CheckoutSession> GetSessionAsync(Guid basketId, CancellationToken ct = default)
    {
        if (UseStatelessProtocolStorage())
        {
            return await GetProtocolCheckoutSessionAsync(basketId, ct);
        }

        var session = GetHttpSession();
        var key = GetSessionKey(basketId);

        var json = session.GetString(key);
        if (string.IsNullOrEmpty(json))
        {
            return CreateFreshSession(basketId);
        }

        var checkoutSession = JsonSerializer.Deserialize<CheckoutSession>(json, JsonOptions);
        if (checkoutSession == null)
        {
            return CreateFreshSession(basketId);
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
            return CreateFreshSession(basketId);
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
                SaveHttpSession(basketId, checkoutSession);
            }
        }

        return checkoutSession;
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

        // Determine new shipping address (always clone to prevent EF Core owned-entity reference sharing)
        var newBillingAddress = CloneAddress(parameters.Billing);
        var preservePickup = parameters.PreservePickupShippingAddress &&
            string.Equals(checkoutSession.FulfillmentMode, "pickup", StringComparison.OrdinalIgnoreCase) &&
            checkoutSession.SelectedPickupWarehouseId.HasValue;

        var newShippingAddress = preservePickup
            ? CloneAddress(checkoutSession.ShippingAddress)
            : parameters.SameAsBilling
                ? CloneAddress(parameters.Billing)
                : CloneAddress(parameters.Shipping ?? parameters.Billing);

        if (preservePickup)
        {
            if (!string.IsNullOrWhiteSpace(newBillingAddress.Name))
            {
                newShippingAddress.Name = newBillingAddress.Name;
            }
            if (!string.IsNullOrWhiteSpace(newBillingAddress.Email))
            {
                newShippingAddress.Email = newBillingAddress.Email;
            }
            if (!string.IsNullOrWhiteSpace(newBillingAddress.Phone))
            {
                newShippingAddress.Phone = newBillingAddress.Phone;
            }
        }

        // If shipping country changed (outside preserved pickup), clear shipping selections and quotes as they may no longer be valid
        var oldShippingCountry = checkoutSession.ShippingAddress.CountryCode;
        var newShippingCountry = newShippingAddress.CountryCode;
        var oldShippingRegion = checkoutSession.ShippingAddress.CountyState?.RegionCode;
        var newShippingRegion = newShippingAddress.CountyState?.RegionCode;
        var oldShippingPostal = checkoutSession.ShippingAddress.PostalCode;
        var newShippingPostal = newShippingAddress.PostalCode;

        if (!preservePickup &&
            (!IsSamePlace(oldShippingCountry, newShippingCountry) ||
             !IsSamePlace(oldShippingRegion, newShippingRegion) ||
             !IsSamePlace(oldShippingPostal, newShippingPostal)))
        {
            checkoutSession.SelectedShippingOptions.Clear();
            checkoutSession.SelectedDeliveryDates.Clear();
            checkoutSession.QuotedShippingCosts.Clear();
        }

        checkoutSession.BillingAddress = newBillingAddress;
        checkoutSession.ShippingAddress = newShippingAddress;
        checkoutSession.ShippingSameAsBilling = preservePickup ? false : parameters.SameAsBilling;
        if (parameters.DetailsEmail != null)
        {
            checkoutSession.DetailsEmail = parameters.DetailsEmail.Length == 0 ? null : parameters.DetailsEmail;
        }

        // A page that was loaded again does not know that the shopper chose before
        var isChoiceMadeBefore = parameters.HasExplicitMarketingPreference == false && checkoutSession.HasExplicitMarketingPreference == true;
        if (!parameters.PreserveExistingMarketingPreference && !isChoiceMadeBefore)
        {
            checkoutSession.AcceptsMarketing = parameters.AcceptsMarketing;
            checkoutSession.HasExplicitMarketingPreference = parameters.HasExplicitMarketingPreference ?? true;
            if (!string.IsNullOrWhiteSpace(parameters.MarketingConsentSource))
            {
                checkoutSession.MarketingConsentSource = parameters.MarketingConsentSource.Trim();
            }
        }
        else if (parameters.HasExplicitMarketingPreference.HasValue && !checkoutSession.HasExplicitMarketingPreference.HasValue)
        {
            checkoutSession.HasExplicitMarketingPreference = parameters.HasExplicitMarketingPreference.Value;
        }

        await SaveSessionAsync(parameters.BasketId, checkoutSession, ct);
    }

    /// <inheritdoc />
    public async Task SetCurrentStepAsync(Guid basketId, CheckoutStep step, CancellationToken ct = default)
    {
        var checkoutSession = await GetSessionAsync(basketId, ct);
        checkoutSession.CurrentStep = step;
        await SaveSessionAsync(basketId, checkoutSession, ct);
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

        await SaveSessionAsync(parameters.BasketId, checkoutSession, ct);
    }

    /// <inheritdoc />
    public async Task ClearSessionAsync(Guid basketId, CancellationToken ct = default)
    {
        if (UseStatelessProtocolStorage())
        {
            var cache = GetRequestProtocolSessionCache();
            cache?.Remove(basketId);
            return;
        }

        var session = GetHttpSession();
        var key = GetSessionKey(basketId);
        session.Remove(key);
        await Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task SaveEmailAsync(Guid basketId, string email, CancellationToken ct = default)
    {
        var checkoutSession = await GetSessionAsync(basketId, ct);
        checkoutSession.BillingAddress.Email = email;
        await SaveSessionAsync(basketId, checkoutSession, ct);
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
                                     i.DisplayLocation == impression.DisplayLocation &&
                                     i.IsAutoAdded == impression.IsAutoAdded);

            if (existing == null)
            {
                checkoutSession.UpsellImpressions.Add(new UpsellImpressionRecord
                {
                    UpsellRuleId = impression.UpsellRuleId,
                    DisplayLocation = impression.DisplayLocation,
                    IsAutoAdded = impression.IsAutoAdded,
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

        await SaveSessionAsync(parameters.BasketId, checkoutSession, ct);
    }

    /// <inheritdoc />
    public async Task SetInvoiceIdAsync(Guid basketId, Guid invoiceId, CancellationToken ct = default)
    {
        var checkoutSession = await GetSessionAsync(basketId, ct);
        checkoutSession.InvoiceId = invoiceId == Guid.Empty ? null : invoiceId;
        await SaveSessionAsync(basketId, checkoutSession, ct);
    }

    /// <inheritdoc />
    public async Task ClearInvoiceIdAsync(Guid basketId, CancellationToken ct = default)
    {
        var checkoutSession = await GetSessionAsync(basketId, ct);
        if (checkoutSession.InvoiceId == null)
        {
            return;
        }

        checkoutSession.InvoiceId = null;
        await SaveSessionAsync(basketId, checkoutSession, ct);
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
            await SaveSessionAsync(basketId, checkoutSession, ct);
        }
    }

    /// <summary>
    /// Nobody reads a new total and presses Pay again faster than this.
    /// </summary>
    private static readonly TimeSpan ReadingTime = TimeSpan.FromSeconds(1);

    /// <inheritdoc />
    public async Task SaveQuoteTotalShownAsync(Guid basketId, decimal total, CancellationToken ct = default)
    {
        var checkoutSession = await GetSessionAsync(basketId, ct);
        var now = DateTime.UtcNow;
        if (checkoutSession.QuoteTotalShown != total)
        {
            checkoutSession.QuoteTotalShown = total;
            checkoutSession.QuoteTotalReadFromUtc = null;
            await SaveSessionAsync(basketId, checkoutSession, ct);
        }
        else if (checkoutSession.QuoteTotalReadFromUtc > now)
        {
            // The page shows it now. A payment that arrived before still waits for its refusal.
            checkoutSession.QuoteTotalReadFromUtc = now;
            await SaveSessionAsync(basketId, checkoutSession, ct);
        }
    }

    /// <inheritdoc />
    public async Task SaveQuoteTotalInWalletAsync(Guid basketId, decimal total, string destination, CancellationToken ct = default)
    {
        var checkoutSession = await GetSessionAsync(basketId, ct);
        var now = DateTime.UtcNow;
        if (checkoutSession.QuoteTotalInWallet != total || checkoutSession.QuoteWalletDestination != destination)
        {
            checkoutSession.QuoteWalletReadFromUtc = null;
        }
        else if (checkoutSession.QuoteWalletReadFromUtc > now)
        {
            checkoutSession.QuoteWalletReadFromUtc = now;
        }

        checkoutSession.QuoteTotalInWallet = total;
        checkoutSession.QuoteWalletDestination = destination;
        await SaveSessionAsync(basketId, checkoutSession, ct);
    }

    /// <inheritdoc />
    public async Task SaveQuotePageShownAsync(Guid basketId, CancellationToken ct = default)
    {
        var checkoutSession = await GetSessionAsync(basketId, ct);
        if (!checkoutSession.IsQuotePageShown)
        {
            checkoutSession.IsQuotePageShown = true;
            await SaveSessionAsync(basketId, checkoutSession, ct);
        }
    }

    /// <inheritdoc />
    public async Task SaveQuoteTotalRefusedAsync(
        Guid basketId, decimal total, string? walletDestination, CancellationToken ct = default)
    {
        var checkoutSession = await GetSessionAsync(basketId, ct);
        var readFrom = DateTime.UtcNow + ReadingTime;

        // The second request of one press keeps the time of the first answer: the buyer may have pressed again since
        if (walletDestination != null)
        {
            var isNamed = checkoutSession.QuoteTotalInWallet == total && checkoutSession.QuoteWalletDestination == walletDestination;
            checkoutSession.QuoteWalletReadFromUtc = isNamed ? checkoutSession.QuoteWalletReadFromUtc ?? readFrom : readFrom;
            checkoutSession.QuoteTotalInWallet = total;
            checkoutSession.QuoteWalletDestination = walletDestination;
        }
        else
        {
            checkoutSession.QuoteTotalReadFromUtc = checkoutSession.QuoteTotalShown == total ? checkoutSession.QuoteTotalReadFromUtc ?? readFrom : readFrom;
            checkoutSession.QuoteTotalShown = total;
            checkoutSession.IsQuotePageShown = true;
        }

        await SaveSessionAsync(basketId, checkoutSession, ct);
    }

    /// <inheritdoc />
    public DateTime? PaymentArrivedAtUtc => PaymentArrival.Get(httpContextAccessor.HttpContext);

    /// <inheritdoc />
    public async Task SaveSelectedPaymentMethodAsync(
        Guid basketId,
        string? providerAlias,
        string? methodAlias,
        CancellationToken ct = default)
    {
        var checkoutSession = await GetSessionAsync(basketId, ct);
        checkoutSession.SelectedPaymentProviderAlias = string.IsNullOrWhiteSpace(providerAlias) ? null : providerAlias.Trim();
        checkoutSession.SelectedPaymentMethodAlias = string.IsNullOrWhiteSpace(methodAlias) ? null : methodAlias.Trim();
        await SaveSessionAsync(basketId, checkoutSession, ct);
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

    private bool UseStatelessProtocolStorage()
    {
        if (ProtocolExecutionContext.IsProtocolExecution)
        {
            return true;
        }

        var context = httpContextAccessor.HttpContext;
        if (context == null)
        {
            return protocolSessionStore != null;
        }

        if (context.Items.ContainsKey(AgentIdentityItemKey))
        {
            return true;
        }

        // Fall back to protocol session store if Session middleware is not configured on this endpoint
        if (protocolSessionStore != null && context.Features.Get<ISessionFeature>()?.Session == null)
        {
            return true;
        }

        return false;
    }

    private async Task<CheckoutSession> GetProtocolCheckoutSessionAsync(Guid basketId, CancellationToken ct)
    {
        var requestCache = GetRequestProtocolSessionCache();
        if (requestCache != null && requestCache.TryGetValue(basketId, out var cached))
        {
            return CloneCheckoutSession(cached);
        }

        CheckoutSession checkoutSession;
        if (protocolSessionStore != null)
        {
            var persisted = await protocolSessionStore.GetByIdAsync(basketId, ct);
            if (persisted != null)
            {
                var state = protocolSessionStore.DeserializeState(persisted);
                checkoutSession = new CheckoutSession
                {
                    BasketId = basketId,
                    CurrentStep = CheckoutStep.Information,
                    BillingAddress = CloneAddress(state.BillingAddress),
                    ShippingAddress = CloneAddress(state.ShippingAddress),
                    ShippingSameAsBilling = state.ShippingSameAsBilling,
                    AcceptsMarketing = state.AcceptsMarketing,
                    HasExplicitMarketingPreference = state.HasExplicitMarketingPreference,
                    CustomerNote = state.CustomerNote,
                    DeliveryInstructions = state.DeliveryInstructions,
                    IsGift = state.IsGift,
                    GiftMessage = state.GiftMessage,
                    FulfillmentMode = string.Equals(state.FulfillmentMode, "pickup", StringComparison.OrdinalIgnoreCase) ? "pickup" : "ship",
                    SelectedPickupWarehouseId = state.SelectedPickupWarehouseId,
                    SelectedShippingOptions = new Dictionary<Guid, string>(state.SelectedShippingOptions),
                    SelectedDeliveryDates = new Dictionary<Guid, DateTime>(state.SelectedDeliveryDates),
                    QuotedShippingCosts = new Dictionary<Guid, QuotedShippingCost>(state.QuotedShippingCosts),
                    InvoiceId = persisted.InvoiceId,
                    CreatedAt = persisted.CreatedAtUtc.UtcDateTime,
                    LastActivityAt = persisted.UpdatedAtUtc.UtcDateTime
                };
            }
            else
            {
                checkoutSession = CreateFreshSession(basketId);
            }
        }
        else
        {
            checkoutSession = CreateFreshSession(basketId);
        }

        if (requestCache != null)
        {
            requestCache[basketId] = CloneCheckoutSession(checkoutSession);
        }

        return checkoutSession;
    }

    private async Task SaveSessionAsync(Guid basketId, CheckoutSession checkoutSession, CancellationToken ct)
    {
        checkoutSession.LastActivityAt = DateTime.UtcNow;

        if (!UseStatelessProtocolStorage())
        {
            SaveHttpSession(basketId, checkoutSession);
            return;
        }

        var requestCache = GetRequestProtocolSessionCache();
        if (requestCache != null)
        {
            requestCache[basketId] = CloneCheckoutSession(checkoutSession);
        }

        if (protocolSessionStore == null)
        {
            return;
        }

        var persisted = await protocolSessionStore.GetByIdAsync(basketId, ct);
        if (persisted == null)
        {
            return;
        }

        var state = protocolSessionStore.DeserializeState(persisted);
        state.BillingAddress = checkoutSession.BillingAddress;
        state.ShippingAddress = checkoutSession.ShippingAddress;
        state.ShippingSameAsBilling = checkoutSession.ShippingSameAsBilling;
        state.AcceptsMarketing = checkoutSession.AcceptsMarketing;
        state.HasExplicitMarketingPreference = checkoutSession.HasExplicitMarketingPreference;
        state.CustomerNote = checkoutSession.CustomerNote;
        state.DeliveryInstructions = checkoutSession.DeliveryInstructions;
        state.IsGift = checkoutSession.IsGift;
        state.GiftMessage = checkoutSession.GiftMessage;
        state.FulfillmentMode = checkoutSession.FulfillmentMode;
        state.SelectedPickupWarehouseId = checkoutSession.SelectedPickupWarehouseId;
        state.SelectedShippingOptions = new Dictionary<Guid, string>(checkoutSession.SelectedShippingOptions);
        state.SelectedDeliveryDates = new Dictionary<Guid, DateTime>(checkoutSession.SelectedDeliveryDates);
        state.QuotedShippingCosts = new Dictionary<Guid, QuotedShippingCost>(checkoutSession.QuotedShippingCosts);

        persisted.InvoiceId = checkoutSession.InvoiceId ?? persisted.InvoiceId;
        persisted.StateJson = protocolSessionStore.SerializeState(state);
        await protocolSessionStore.UpsertAsync(persisted.WithoutClaim(), ct);
    }

    private Dictionary<Guid, CheckoutSession>? GetRequestProtocolSessionCache()
    {
        var context = httpContextAccessor.HttpContext;
        if (context == null)
        {
            return null;
        }

        if (context.Items.TryGetValue(ProtocolSessionCacheItemKey, out var existing) &&
            existing is Dictionary<Guid, CheckoutSession> dict)
        {
            return dict;
        }

        dict = new Dictionary<Guid, CheckoutSession>();
        context.Items[ProtocolSessionCacheItemKey] = dict;
        return dict;
    }

    private ISession GetHttpSession()
    {
        var context = httpContextAccessor.HttpContext
            ?? throw new InvalidOperationException("HttpContext is not available");
        return context.Session;
    }

    private static string GetSessionKey(Guid basketId) => $"{SessionKeyPrefix}{basketId}";

    private static Address CloneAddress(Address? source) => source == null
        ? new Address()
        : new Address
        {
            Name = source.Name,
            Company = source.Company,
            AddressOne = source.AddressOne,
            AddressTwo = source.AddressTwo,
            TownCity = source.TownCity,
            CountyState = new CountyState
            {
                Name = source.CountyState?.Name,
                RegionCode = source.CountyState?.RegionCode
            },
            PostalCode = source.PostalCode,
            Country = source.Country,
            CountryCode = source.CountryCode,
            Email = source.Email,
            Phone = source.Phone
        };

    internal static CheckoutSession CloneCheckoutSession(CheckoutSession source) => new()
    {
        BasketId = source.BasketId,
        CurrentStep = source.CurrentStep,
        BillingAddress = CloneAddress(source.BillingAddress),
        ShippingAddress = CloneAddress(source.ShippingAddress),
        ShippingSameAsBilling = source.ShippingSameAsBilling,
        DetailsEmail = source.DetailsEmail,
        AcceptsMarketing = source.AcceptsMarketing,
        HasExplicitMarketingPreference = source.HasExplicitMarketingPreference,
        MarketingConsentSource = source.MarketingConsentSource,
        SelectedShippingOptions = new Dictionary<Guid, string>(source.SelectedShippingOptions),
        SelectedDeliveryDates = new Dictionary<Guid, DateTime>(source.SelectedDeliveryDates),
        QuotedShippingCosts = new Dictionary<Guid, QuotedShippingCost>(source.QuotedShippingCosts),
        UpsellImpressions = [.. source.UpsellImpressions],
        RemovedAutoAddUpsells = [.. source.RemovedAutoAddUpsells],
        SelectedPaymentProviderAlias = source.SelectedPaymentProviderAlias,
        SelectedPaymentMethodAlias = source.SelectedPaymentMethodAlias,
        QuoteTotalShown = source.QuoteTotalShown,
        QuoteTotalReadFromUtc = source.QuoteTotalReadFromUtc,
        QuoteTotalInWallet = source.QuoteTotalInWallet,
        QuoteWalletDestination = source.QuoteWalletDestination,
        QuoteWalletReadFromUtc = source.QuoteWalletReadFromUtc,
        IsQuotePageShown = source.IsQuotePageShown,
        ActiveExpressOrderId = source.ActiveExpressOrderId,
        ActiveExpressOrderProvider = source.ActiveExpressOrderProvider,
        CustomerNote = source.CustomerNote,
        DeliveryInstructions = source.DeliveryInstructions,
        IsGift = source.IsGift,
        GiftMessage = source.GiftMessage,
        FulfillmentMode = source.FulfillmentMode,
        SelectedPickupWarehouseId = source.SelectedPickupWarehouseId,
        StashedShippingAddress = source.StashedShippingAddress != null ? CloneAddress(source.StashedShippingAddress) : null,
        StashedShippingSameAsBilling = source.StashedShippingSameAsBilling,
        AppliedGiftCards = source.AppliedGiftCards.Select(g => new AppliedGiftCardSessionItem
        {
            GiftCardId = g.GiftCardId,
            Code = g.Code,
            Pin = g.Pin,
            MaskedCode = g.MaskedCode,
            CurrencyCode = g.CurrencyCode,
            CardType = g.CardType,
            OwnerCustomerId = g.OwnerCustomerId,
            AppliedAmount = g.AppliedAmount,
            AvailableBalance = g.AvailableBalance,
            MaxApplyAmount = g.MaxApplyAmount
        }).ToList(),
        InvoiceId = source.InvoiceId,
        CreatedAt = source.CreatedAt,
        LastActivityAt = source.LastActivityAt
    };

    private void SaveHttpSession(Guid basketId, CheckoutSession checkoutSession)
    {
        checkoutSession.LastActivityAt = DateTime.UtcNow;
        var session = GetHttpSession();
        var key = GetSessionKey(basketId);
        var json = JsonSerializer.Serialize(checkoutSession, JsonOptions);
        session.SetString(key, json);
    }

    public async Task SaveAppliedGiftCardsAsync(
        Guid basketId,
        List<AppliedGiftCardSessionItem> appliedGiftCards,
        CancellationToken ct = default)
    {
        var session = await GetSessionAsync(basketId, ct);
        session.AppliedGiftCards = appliedGiftCards ?? [];
        await SaveSessionAsync(basketId, session, ct);
    }

    public async Task SaveActiveExpressOrderAsync(
        Guid basketId,
        string? orderId,
        string? providerAlias,
        CancellationToken ct = default)
    {
        var session = await GetSessionAsync(basketId, ct);
        var normalizedOrderId = string.IsNullOrWhiteSpace(orderId) ? null : orderId.Trim();
        session.ActiveExpressOrderId = normalizedOrderId;
        session.ActiveExpressOrderProvider = normalizedOrderId == null || string.IsNullOrWhiteSpace(providerAlias)
            ? null
            : providerAlias.Trim().ToLowerInvariant();
        await SaveSessionAsync(basketId, session, ct);
    }

    public async Task SaveOrderNotesAsync(
        Guid basketId,
        string? customerNote,
        string? deliveryInstructions,
        bool isGift,
        string? giftMessage,
        CancellationToken ct = default)
    {
        var session = await GetSessionAsync(basketId, ct);
        session.CustomerNote = string.IsNullOrWhiteSpace(customerNote) ? null : customerNote.Trim();
        session.DeliveryInstructions = string.IsNullOrWhiteSpace(deliveryInstructions) ? null : deliveryInstructions.Trim();
        session.IsGift = isGift;
        session.GiftMessage = isGift && !string.IsNullOrWhiteSpace(giftMessage) ? giftMessage.Trim() : null;
        await SaveSessionAsync(basketId, session, ct);
    }

    public async Task SaveFulfillmentModeAsync(
        Guid basketId,
        string fulfillmentMode,
        Guid? pickupWarehouseId,
        Address? effectiveShippingAddress = null,
        CancellationToken ct = default)
    {
        var session = await GetSessionAsync(basketId, ct);
        var normalizedMode = string.Equals(fulfillmentMode, "pickup", StringComparison.OrdinalIgnoreCase)
            ? "pickup"
            : "ship";
        var normalizedWarehouseId = normalizedMode == "pickup" && pickupWarehouseId.HasValue && pickupWarehouseId.Value != Guid.Empty
            ? pickupWarehouseId
            : null;

        var wasPickup = string.Equals(session.FulfillmentMode, "pickup", StringComparison.OrdinalIgnoreCase);
        var modeChanged = !string.Equals(session.FulfillmentMode, normalizedMode, StringComparison.OrdinalIgnoreCase) ||
            session.SelectedPickupWarehouseId != normalizedWarehouseId;

        if (normalizedMode == "pickup")
        {
            // Stash shopper's shipping address & same-as-billing preference ONLY when entering pickup from ship mode
            if (!wasPickup)
            {
                session.StashedShippingAddress = CloneAddress(session.ShippingAddress);
                session.StashedShippingSameAsBilling = session.ShippingSameAsBilling;
            }

            session.ShippingSameAsBilling = false;
            session.DeliveryInstructions = null;
        }
        else if (wasPickup)
        {
            if (session.StashedShippingSameAsBilling.HasValue)
            {
                session.ShippingSameAsBilling = session.StashedShippingSameAsBilling.Value;
            }
            else if (effectiveShippingAddress != null)
            {
                session.ShippingSameAsBilling = !BillingAddressBox.IsAnotherAddress(session.BillingAddress, effectiveShippingAddress);
            }

            if (effectiveShippingAddress == null && session.StashedShippingAddress != null)
            {
                session.ShippingAddress = CloneAddress(session.StashedShippingAddress);
            }

            session.StashedShippingAddress = null;
            session.StashedShippingSameAsBilling = null;
        }

        session.FulfillmentMode = normalizedMode;
        session.SelectedPickupWarehouseId = normalizedWarehouseId;

        if (effectiveShippingAddress != null)
        {
            session.ShippingAddress = CloneAddress(effectiveShippingAddress);
        }

        if (modeChanged)
        {
            session.SelectedShippingOptions.Clear();
            session.SelectedDeliveryDates.Clear();
            session.QuotedShippingCosts.Clear();
        }

        await SaveSessionAsync(basketId, session, ct);
    }

    /// <inheritdoc />
    public async Task RemoveShopperDetailsAsync(RemoveShopperDetailsParameters parameters, CancellationToken ct = default)
    {
        var session = await GetSessionAsync(parameters.BasketId, ct);
        var isPickup = BasketPickup.IsChosenIn(session);
        session.BillingAddress = CloneAddress(parameters.Billing);
        session.ShippingAddress = CloneAddress(parameters.Shipping);
        session.DetailsEmail = null;

        // The next shopper starts with the box ticked, like anybody
        session.ShippingSameAsBilling = !isPickup;
        session.StashedShippingAddress = isPickup && parameters.StashedShipping != null ? CloneAddress(parameters.StashedShipping) : null;
        session.StashedShippingSameAsBilling = isPickup ? true : null;
        if (!isPickup)
        {
            // Chosen for the address that is gone
            session.SelectedShippingOptions.Clear();
            session.SelectedDeliveryDates.Clear();
            session.QuotedShippingCosts.Clear();
        }

        session.AcceptsMarketing = false;
        session.HasExplicitMarketingPreference = null;
        session.MarketingConsentSource = null;
        session.CustomerNote = null;
        session.DeliveryInstructions = null;
        session.IsGift = false;
        session.GiftMessage = null;
        if (!parameters.KeepGiftCards)
        {
            session.AppliedGiftCards = [];
        }

        await SaveSessionAsync(parameters.BasketId, session, ct);
    }

    /// <inheritdoc />
    public async Task SaveDetailsEmailAsync(SaveDetailsEmailParameters parameters, CancellationToken ct = default)
    {
        var session = await GetSessionAsync(parameters.BasketId, ct);
        session.DetailsEmail = parameters.Email.Trim();
        if (parameters.IsSignIn && DetailsOwner.IsStashOfSomebodyElse(session, parameters.Email))
        {
            session.StashedShippingAddress = DetailsOwner.CreateDestinationOnly(session.StashedShippingAddress!);
        }

        await SaveSessionAsync(parameters.BasketId, session, ct);
    }

    /// <inheritdoc />
    public async Task MoveSessionAsync(MoveCheckoutSessionParameters parameters, CancellationToken ct = default)
    {
        var from = CloneCheckoutSession(await GetSessionAsync(parameters.FromBasketId, ct));
        var to = await GetSessionAsync(parameters.ToBasketId, ct);
        if (parameters.WithAddresses)
        {
            to.BillingAddress = from.BillingAddress;
            to.ShippingAddress = from.ShippingAddress;
            to.ShippingSameAsBilling = from.ShippingSameAsBilling;
            to.DetailsEmail = from.DetailsEmail;
            to.FulfillmentMode = from.FulfillmentMode;
            to.SelectedPickupWarehouseId = from.SelectedPickupWarehouseId;
            to.StashedShippingAddress = from.StashedShippingAddress;
            to.StashedShippingSameAsBilling = from.StashedShippingSameAsBilling;
            to.DeliveryInstructions = from.DeliveryInstructions;
            to.SelectedShippingOptions = from.SelectedShippingOptions;
            to.SelectedDeliveryDates = from.SelectedDeliveryDates;
            to.QuotedShippingCosts = from.QuotedShippingCosts;
        }

        if (to.HasExplicitMarketingPreference != true)
        {
            to.AcceptsMarketing = from.AcceptsMarketing;
            to.HasExplicitMarketingPreference = from.HasExplicitMarketingPreference;
            to.MarketingConsentSource = from.MarketingConsentSource;
        }

        to.CustomerNote ??= from.CustomerNote;
        if (!to.IsGift)
        {
            to.IsGift = from.IsGift;
            to.GiftMessage = from.GiftMessage;
        }

        to.AppliedGiftCards = [.. to.AppliedGiftCards.UnionBy(from.AppliedGiftCards, card => card.GiftCardId)];
        await SaveSessionAsync(parameters.ToBasketId, to, ct);
        await ClearSessionAsync(parameters.FromBasketId, ct);
    }

    /// <summary>A page can send an empty region as text, and later without a value. That is not another place.</summary>
    private static bool IsSamePlace(string? a, string? b) =>
        string.Equals(a?.Trim() ?? string.Empty, b?.Trim() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
}
