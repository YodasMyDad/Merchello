using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Providers.Stripe;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Locking;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Tax.Services.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Security;

namespace Merchello.Services;

/// <summary>
/// Orchestrates express checkout wallets, non-mutating live wallet quotes,
/// widget order create/capture flows, and Apple Pay merchant validation.
/// </summary>
public partial class CheckoutExpressPaymentService(
    IPaymentProviderManager providerManager,
    IPaymentService paymentService,
    ISavedPaymentMethodService savedPaymentMethodService,
    IInvoiceService invoiceService,
    ICheckoutService checkoutService,
    ICheckoutSessionService checkoutSessionService,
    IBasketCalculationService basketCalculationService,
    ICustomerService customerService,
    IStorefrontContextService storefrontContextService,
    ICurrencyService currencyService,
    IExchangeRateCache exchangeRateCache,
    IMemberManager memberManager,
    AddressFactory addressFactory,
    BasketFactory basketFactory,
    LineItemFactory lineItemFactory,
    ICheckoutPaymentGuardService guardService,
    IOptions<MerchelloSettings> settings,
    IHttpContextAccessor httpContextAccessor,
    ILogger<CheckoutExpressPaymentService> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    ILineItemService? lineItemService = null,
    ITaxProviderManager? taxProviderManager = null,
    IGiftCardService? giftCardService = null,
    ITaxService? taxService = null,
    ITaxOrchestrationService? taxOrchestrationService = null,
    IWarehouseService? warehouseService = null,
    ICheckoutDiscountService? checkoutDiscountService = null,
    ISubscriptionService? subscriptionService = null,
    IStoreContext? storeContext = null,
    IAgentCheckoutPaymentStarter? agentCheckoutPaymentStarter = null) : ICheckoutExpressPaymentService
{
    private const int CompensationLockStripes = 64;
    private static readonly SemaphoreSlim[] ExpressCompensationLocks = CreateCompensationLockStripes();

    private static SemaphoreSlim[] CreateCompensationLockStripes()
    {
        var locks = new SemaphoreSlim[CompensationLockStripes];
        for (var i = 0; i < locks.Length; i++)
        {
            locks[i] = new SemaphoreSlim(1, 1);
        }

        return locks;
    }

    private static SemaphoreSlim GetCompensationLock(string transactionId)
    {
        var hash = StringComparer.Ordinal.GetHashCode(transactionId);
        return ExpressCompensationLocks[(hash & int.MaxValue) % CompensationLockStripes];
    }
    private static readonly Regex PayPalOrderIdRegex = new(
        @"^[A-Za-z0-9_-]{8,64}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private sealed record ExpressPresentmentTotals(
        decimal SubTotal,
        decimal Discount,
        decimal Shipping,
        decimal NetShippingExTax,
        decimal ShippingDiscount,
        decimal Tax,
        decimal Total);

    private HttpContext CurrentHttpContext =>
        httpContextAccessor.HttpContext ?? throw new InvalidOperationException("No active HTTP context.");

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<ExpressCheckoutMethodDto>> GetExpressCheckoutMethodsAsync(
        CancellationToken cancellationToken = default)
    {
        var methods = await providerManager.GetExpressCheckoutMethodsAsync(cancellationToken);

        return methods.Select(m => new ExpressCheckoutMethodDto
        {
            ProviderAlias = m.ProviderAlias,
            MethodAlias = m.MethodAlias,
            DisplayName = m.DisplayName,
            Icon = m.Icon,
            MethodType = m.MethodType,
            SortOrder = m.SortOrder
        }).ToList();
    }

    /// <inheritdoc />
    public async Task<CheckoutApiResult> QuoteExpressCheckoutAsync(
        ExpressQuoteRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var (result, _, _) = await QuoteExpressCheckoutInternalAsync(request, cancellationToken);
        return result;
    }

    private async Task<(CheckoutApiResult Result, decimal NetShippingExTax, decimal PayPalDiscountTotal)>
        QuoteExpressCheckoutInternalAsync(
            ExpressQuoteRequestDto request,
            CancellationToken cancellationToken = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.CountryCode))
        {
            return (CheckoutApiResult.BadRequest(new ExpressQuoteResponseDto
            {
                Success = false,
                IsShippable = false,
                ErrorCode = "INVALID_SHIPPING_ADDRESS",
                ErrorMessage = "CountryCode is required."
            }), 0m, 0m);
        }

        var sourceBasket = await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken);
        if (sourceBasket == null || sourceBasket.LineItems.Count == 0)
        {
            return (CheckoutApiResult.BadRequest(new ExpressQuoteResponseDto
            {
                Success = false,
                IsShippable = false,
                ErrorCode = "EMPTY_BASKET",
                ErrorMessage = "No items in basket."
            }), 0m, 0m);
        }

        if (guardService.BasketHasSubscriptionProducts(sourceBasket))
        {
            return (CheckoutApiResult.BadRequest(new ExpressQuoteResponseDto
            {
                Success = false,
                IsShippable = false,
                ErrorCode = "SUBSCRIPTION_NOT_SUPPORTED",
                ErrorMessage = "Express checkout is not available for subscription orders. Please complete standard checkout."
            }), 0m, 0m);
        }

        var existingSession = await checkoutSessionService.GetSessionAsync(sourceBasket.Id, cancellationToken);
        if (string.Equals(existingSession.FulfillmentMode, "pickup", StringComparison.OrdinalIgnoreCase))
        {
            return (CheckoutApiResult.BadRequest(new ExpressQuoteResponseDto
            {
                Success = false,
                IsShippable = false,
                ErrorCode = "LOCAL_PICKUP_NOT_SUPPORTED",
                ErrorMessage = "Express checkout is not available for local pickup orders. Please switch to shipping or complete standard checkout."
            }), 0m, 0m);
        }

        // Work on a detached clone so wallet address/option probes NEVER mutate tracked basket or session.
        var quoteBasket = CloneForWallet(sourceBasket);
        var normalizedCountry = request.CountryCode.Trim().ToUpperInvariant();
        var normalizedRegion = string.IsNullOrWhiteSpace(request.RegionCode)
            ? null
            : request.RegionCode.Trim().ToUpperInvariant();
        var normalizedPostal = string.IsNullOrWhiteSpace(request.PostalCode)
            ? string.Empty
            : request.PostalCode.Trim();
        var normalizedCity = string.IsNullOrWhiteSpace(request.TownCity)
            ? string.Empty
            : request.TownCity.Trim();

        // The shopper of a quoted draft order still picks how it is delivered, but pays the delivery charge of the quote
        var quotedShippingStore = QuotedBasket.GetShippingAmount(sourceBasket);

        var quoteShippingAddress = addressFactory.CreateAddress(
            name: sourceBasket.ShippingAddress.Name ?? string.Empty,
            addressOne: sourceBasket.ShippingAddress.AddressOne ?? string.Empty,
            addressTwo: sourceBasket.ShippingAddress.AddressTwo,
            townCity: normalizedCity,
            postalCode: normalizedPostal,
            countryCode: normalizedCountry,
            countyState: normalizedRegion,
            regionCode: normalizedRegion,
            phone: sourceBasket.ShippingAddress.Phone,
            email: sourceBasket.BillingAddress.Email);

        // Still priced for its own country, so that the refresh below sees that the wallet has another one
        quoteBasket.ShippingAddress = addressFactory.CreateCountryOnly(sourceBasket.ShippingAddress?.CountryCode ?? string.Empty);
        quoteBasket.BillingAddress = sourceBasket.BillingAddress;

        var currencyCtx = await storefrontContextService.GetCurrencyContextAsync(cancellationToken);
        var presentmentCurrency = currencyCtx.CurrencyCode;
        var storeCurrency = await GetEffectiveStoreCurrencyCodeAsync(cancellationToken);

        // Refresh Market / Fixed Price List pricing if express wallet selected a different country
        if (!string.Equals(normalizedCountry, sourceBasket.ShippingAddress?.CountryCode, StringComparison.OrdinalIgnoreCase))
        {
            await checkoutService.RefreshBasketMarketPricingAsync(
                quoteBasket,
                normalizedCountry,
                presentmentCurrency,
                cancellationToken);
        }

        quoteBasket.ShippingAddress = quoteShippingAddress;

        decimal? pricingRate = null;
        if (!string.Equals(presentmentCurrency, storeCurrency, StringComparison.OrdinalIgnoreCase))
        {
            var pricingQuote = await exchangeRateCache.GetRateQuoteAsync(
                presentmentCurrency, storeCurrency, cancellationToken);

            if (pricingQuote == null || pricingQuote.Rate <= 0m)
            {
                return (CheckoutApiResult.BadRequest(new ExpressQuoteResponseDto
                {
                    Success = false,
                    IsShippable = false,
                    CurrencyCode = presentmentCurrency,
                    DecimalPlaces = currencyCtx.DecimalPlaces,
                    ErrorCode = "EXCHANGE_RATE_UNAVAILABLE",
                    ErrorMessage = $"No exchange rate available for {presentmentCurrency} → {storeCurrency}."
                }), 0m, 0m);
            }

            pricingRate = pricingQuote.Rate;
        }

        decimal ConvertToPresentment(decimal storeAmount) =>
            pricingRate.HasValue
                ? currencyService.ConvertToPresentmentCurrency(storeAmount, pricingRate.Value, presentmentCurrency)
                : currencyService.Round(storeAmount, presentmentCurrency);

        var requiresShipping = guardService.BasketRequiresShipping(quoteBasket);
        Dictionary<Guid, string> effectiveSelections = [];
        List<ExpressQuoteShippingOptionDto> quoteOptions = [];
        var combinedShippingStore = 0m;
        var taxableShippingStore = 0m;
        List<OrderShipping> orderShipping = [];

        if (requiresShipping)
        {
            var ephemeralSession = new CheckoutSession
            {
                BasketId = quoteBasket.Id,
                BillingAddress = quoteBasket.BillingAddress,
                ShippingAddress = quoteShippingAddress,
                ShippingSameAsBilling = false,
                SelectedShippingOptions = request.SelectedShippingOptions != null
                    ? new Dictionary<Guid, string>(request.SelectedShippingOptions)
                    : []
            };

            var groupingResult = await checkoutService.GetOrderGroupsAsync(
                new GetOrderGroupsParameters
                {
                    Basket = quoteBasket,
                    Session = ephemeralSession
                },
                cancellationToken);

            if (!groupingResult.Success ||
                groupingResult.Groups.Count == 0 ||
                groupingResult.Groups.Any(g => g.AvailableShippingOptions.Count == 0))
            {
                var errorCode = groupingResult.StockErrors.Count > 0
                    ? "STOCK_UNAVAILABLE"
                    : "INVALID_SHIPPING_ADDRESS";
                var errorMessage = groupingResult.StockErrors.Count > 0
                    ? groupingResult.StockErrors[0]
                    : groupingResult.Errors.FirstOrDefault()
                      ?? "Unable to ship your order to this destination.";

                return (CheckoutApiResult.Ok(new ExpressQuoteResponseDto
                {
                    Success = false,
                    IsShippable = false,
                    CurrencyCode = presentmentCurrency,
                    DecimalPlaces = currencyCtx.DecimalPlaces,
                    ErrorCode = errorCode,
                    ErrorMessage = errorMessage
                }), 0m, 0m);
            }

            // Resolve per-group selections, honoring requested option(s) when valid for the destination
            var autoSelected = ShippingAutoSelector.SelectOptions(groupingResult.Groups);
            var providerRatesIncludeTaxCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

            foreach (var group in groupingResult.Groups)
            {
                string? requestedKey = null;
                if (request.SelectedShippingOptions != null &&
                    request.SelectedShippingOptions.TryGetValue(group.GroupId, out var groupRequested))
                {
                    requestedKey = groupRequested;
                }
                else if (groupingResult.Groups.Count == 1 &&
                         !string.IsNullOrWhiteSpace(request.SelectedSelectionKey))
                {
                    requestedKey = request.SelectedSelectionKey.Trim();
                }

                var selectedOption = !string.IsNullOrWhiteSpace(requestedKey)
                    ? group.AvailableShippingOptions.FirstOrDefault(o =>
                        string.Equals(o.SelectionKey, requestedKey, StringComparison.OrdinalIgnoreCase))
                    : null;

                if (selectedOption == null &&
                    existingSession.SelectedShippingOptions.TryGetValue(group.GroupId, out var sessionKey) &&
                    !Core.Shipping.Extensions.SelectionKeyExtensions.TryParseLocalPickup(sessionKey, out _))
                {
                    selectedOption = group.AvailableShippingOptions.FirstOrDefault(o =>
                        string.Equals(o.SelectionKey, sessionKey, StringComparison.OrdinalIgnoreCase));
                }

                if (selectedOption == null &&
                    autoSelected.TryGetValue(group.GroupId, out var autoKey))
                {
                    selectedOption = group.AvailableShippingOptions.FirstOrDefault(o =>
                        string.Equals(o.SelectionKey, autoKey, StringComparison.OrdinalIgnoreCase));
                }

                selectedOption ??= group.AvailableShippingOptions
                    .OrderBy(o => o.Cost)
                    .First();

                effectiveSelections[group.GroupId] = selectedOption.SelectionKey;

                var optionCostStore = Math.Max(0m, selectedOption.Cost);
                combinedShippingStore += optionCostStore;
                var isTaxable = !await basketCalculationService.DoesShippingProviderIncludeTaxAsync(
                    selectedOption.ProviderKey, providerRatesIncludeTaxCache, cancellationToken);
                if (isTaxable)
                {
                    taxableShippingStore += optionCostStore;
                }

                orderShipping.Add(new OrderShipping(optionCostStore, isTaxable));

                // Emit the selected option first so wallet sheets that default to index 0 (Stripe Express, Apple Pay)
                // always display the exact rate reflected in quote.Shipping and quote.Total.
                var orderedOptions = group.AvailableShippingOptions
                    .OrderByDescending(o => string.Equals(o.SelectionKey, selectedOption.SelectionKey, StringComparison.OrdinalIgnoreCase))
                    .ThenBy(o => o.Cost);

                foreach (var option in orderedOptions)
                {
                    var presentmentCost = ConvertToPresentment(Math.Max(0m, option.Cost));
                    quoteOptions.Add(new ExpressQuoteShippingOptionDto
                    {
                        GroupId = group.GroupId,
                        GroupName = group.GroupName,
                        SelectionKey = option.SelectionKey,
                        Name = option.Name,
                        Description = option.DeliveryTimeDescription,
                        Amount = presentmentCost,
                        AmountMinorUnits = currencyService.ToMinorUnits(presentmentCost, presentmentCurrency),
                        FormattedAmount = currencyService.FormatWithSymbol(
                            presentmentCost, currencyCtx.CurrencySymbol, currencyCtx.DecimalPlaces),
                        IsSelected = string.Equals(option.SelectionKey, selectedOption.SelectionKey, StringComparison.OrdinalIgnoreCase)
                    });
                }
            }
        }

        if (quotedShippingStore is { } quotedShipping)
        {
            combinedShippingStore = quotedShipping;
            taxableShippingStore = quotedShipping;
        }

        await checkoutService.CalculateBasketAsync(
            new CalculateBasketParameters
            {
                Basket = quoteBasket,
                CountryCode = normalizedCountry,
                RegionCode = normalizedRegion,
                ShippingAmountOverride = combinedShippingStore,
                TaxableShippingAmountOverride = taxableShippingStore,
                ShippingCharges = ToShippingCharges(orderShipping),
                ClearPaymentMethodSelection = true
            },
            cancellationToken);

        var presentmentTotals = await CalculateInvoiceParityPresentmentTotalsAsync(
            quoteBasket,
            combinedShippingStore,
            taxableShippingStore,
            normalizedCountry,
            request.RegionCode,
            presentmentCurrency,
            storeCurrency,
            pricingRate,
            cancellationToken,
            orderShipping);

        await QuoteTotalGuard.SaveInWalletAsync(quoteBasket, sourceBasket.Id, checkoutSessionService, cancellationToken);

        var quoteSession = await checkoutSessionService.GetSessionAsync(sourceBasket.Id, cancellationToken);
        var netQuoteTotal = await DeductVerifiedGiftCardsAsync(
            quoteBasket,
            quoteSession,
            presentmentTotals.Total,
            presentmentCurrency,
            cancellationToken);

        var giftCardDeduction = Math.Max(0m, currencyService.Round(presentmentTotals.Total - netQuoteTotal, presentmentCurrency));
        var nonShippingDiscount = Math.Max(0m, currencyService.Round(presentmentTotals.Discount - presentmentTotals.ShippingDiscount, presentmentCurrency));
        var payPalDiscountTotal = currencyService.Round(giftCardDeduction + nonShippingDiscount, presentmentCurrency);

        return (CheckoutApiResult.Ok(new ExpressQuoteResponseDto
        {
            Success = true,
            IsShippable = true,
            CurrencyCode = presentmentCurrency,
            DecimalPlaces = currencyCtx.DecimalPlaces,
            SubTotal = presentmentTotals.SubTotal,
            Discount = presentmentTotals.Discount,
            Tax = presentmentTotals.Tax,
            Shipping = presentmentTotals.Shipping,
            Total = netQuoteTotal,
            TotalMinorUnits = currencyService.ToMinorUnits(netQuoteTotal, presentmentCurrency),
            SelectedSelectionKey = effectiveSelections.Count == 1
                ? effectiveSelections.Values.First()
                : null,
            SelectedShippingOptions = effectiveSelections,
            ShippingOptions = quoteOptions
        }), presentmentTotals.NetShippingExTax, payPalDiscountTotal);
    }

    /// <inheritdoc />
    public async Task<CheckoutApiResult> ProcessExpressCheckoutAsync(
        ExpressCheckoutRequestDto request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.ProviderAlias))
        {
            return CheckoutApiResult.BadRequest(new ExpressCheckoutResponseDto
            {
                Success = false,
                ErrorMessage = "ProviderAlias is required."
            });
        }

        if (string.IsNullOrWhiteSpace(request.PaymentToken))
        {
            return CheckoutApiResult.BadRequest(new ExpressCheckoutResponseDto
            {
                Success = false,
                ErrorMessage = "PaymentToken is required."
            });
        }

        if (request.CustomerData == null)
        {
            // Never void or refund an unauthenticated/unbound PaymentToken before basket + session ownership is verified.
            return CheckoutApiResult.BadRequest(new ExpressCheckoutResponseDto
            {
                Success = false,
                ErrorMessage = "CustomerData is required."
            });
        }

        if (string.IsNullOrWhiteSpace(request.CustomerData.Email))
        {
            return CheckoutApiResult.BadRequest(new ExpressCheckoutResponseDto
            {
                Success = false,
                ErrorMessage = "Email address is required for checkout."
            });
        }

        Basket? basket;
        try
        {
            basket = await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken);
        }
        catch (Exception ex) when (IsPreConfirmedExpressToken(request.ProviderAlias, request.PaymentToken))
        {
            return await GiveBackTakenPaymentAsync(request, basketId: null, ex);
        }

        if (basket == null || basket.LineItems.Count == 0)
        {
            return CheckoutApiResult.BadRequest(new ExpressCheckoutResponseDto
            {
                Success = false,
                ErrorMessage = "No items in basket."
            });
        }

        // When the wallet already took the money, the payment was started with its session
        if (agentCheckoutPaymentStarter != null && !IsPreConfirmedExpressToken(request.ProviderAlias, request.PaymentToken))
        {
            if (await agentCheckoutPaymentStarter.RefuseAsync(cancellationToken) is { } refusal)
            {
                return CheckoutApiResult.BadRequest(new ExpressCheckoutResponseDto
                {
                    Success = false,
                    ErrorMessage = refusal.ErrorMessage
                });
            }

            basket = await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken) ?? basket;
        }

        // Serialize concurrent express, standard, saved-card, and direct checkout attempts per basket
        // so parallel requests cannot mint duplicate invoices or double-charge the customer.
        return await BasketCheckoutLocks.ExecuteLockedAsync(
            basket.Id,
            async () =>
            {
                try
                {
                    return await FindBrowserPaymentAsync(request, basket.Id, cancellationToken) ??
                           WarnWhenMoneyIsKept(await ProcessExpressCheckoutLockedAsync(request, basket, cancellationToken));
                }
                catch (Exception ex) when (IsPreConfirmedExpressToken(request.ProviderAlias, request.PaymentToken))
                {
                    return await GiveBackTakenPaymentAsync(request, basket.Id, ex);
                }
            },
            cancellationToken);
    }

    /// <summary>
    /// The wallet took the money in the browser, but a check before the order failed, for example because the store
    /// settings could not be read. Nothing was recorded, so the shopper gets the money back.
    /// </summary>
    /// <param name="basketId">Null when the basket could not be loaded either.</param>
    private async Task<CheckoutApiResult> GiveBackTakenPaymentAsync(
        ExpressCheckoutRequestDto request,
        Guid? basketId,
        Exception exception)
    {
        logger.LogError(
            exception,
            "Express checkout failed after {ProviderAlias} payment {TransactionId}. Giving the money back.",
            request.ProviderAlias,
            request.PaymentToken);
        try
        {
            var id = basketId ?? await FindBasketIdWithoutSettingsAsync() ??
                     throw new InvalidOperationException("The basket of the payment was not found.");
            // The lock keeps a second request with the same payment from recording it at the same time
            await BasketCheckoutLocks.ExecuteLockedAsync(id, async () =>
            {
                var basket = await checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = id }, CancellationToken.None) ??
                             throw new InvalidOperationException($"Basket {id} was not found.");
                var session = await checkoutSessionService.GetSessionAsync(id, CancellationToken.None);
                _keepsMoney |= !IsVerifiedSessionExpressToken(session, request.ProviderAlias, request.PaymentToken);
                await TryCompensateSessionBoundPreConfirmedByAliasAsync(
                    basket,
                    session,
                    request.ProviderAlias,
                    request.PaymentToken,
                    "Express checkout failed before the order was created");
            }, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _keepsMoney = true;
            logger.LogError(
                ex,
                "CRITICAL: Could not give back {ProviderAlias} payment {TransactionId}. Manual reconciliation required.",
                request.ProviderAlias,
                request.PaymentToken);
        }

        return WarnWhenMoneyIsKept(CheckoutApiResult.Ok(new ExpressCheckoutResponseDto
        {
            Success = false,
            ErrorMessage = "An error occurred processing your payment. Please try again."
        }));
    }

    /// <summary>
    /// A guest's basket is in the cookie. A basket that a member started while signed in has no cookie. Loading a basket
    /// for a given customer does not read the store settings first.
    /// </summary>
    private async Task<Guid?> FindBasketIdWithoutSettingsAsync()
    {
        var cookie = httpContextAccessor.HttpContext?.Request.Cookies[
            StorefrontCookieHelper.ResolveCookieName(Constants.Cookies.BasketId, storeContext)];
        if (Guid.TryParse(cookie, out var basketId))
        {
            return basketId;
        }

        var customerId = await CheckoutGiftCardHelper.ResolveAuthenticatedCustomerIdAsync(memberManager, customerService, CancellationToken.None);
        return customerId.HasValue
            ? (await checkoutService.GetBasket(new GetBasketParameters { CustomerId = customerId }, CancellationToken.None))?.Id
            : null;
    }

    private async Task<CheckoutApiResult> ProcessExpressCheckoutLockedAsync(
        ExpressCheckoutRequestDto request,
        Basket basket,
        CancellationToken cancellationToken,
        PrepareBrowserPayment? prepareBrowserPayment = null)
    {

        // Load session and verify constant-time ownership binding before any pre-confirmed express token
        // (e.g., Stripe pi_*) can ever be eligible for automatic compensation void/refund.
        var preCheckSession = await checkoutSessionService.GetSessionAsync(basket.Id, cancellationToken);
        var isSessionBoundPreConfirmedToken = IsVerifiedSessionExpressToken(
            preCheckSession,
            request.ProviderAlias,
            request.PaymentToken);

        // Reject express checkout early while the session is in Click & Collect (local pickup) mode
        if (string.Equals(preCheckSession.FulfillmentMode, "pickup", StringComparison.OrdinalIgnoreCase))
        {
            if (isSessionBoundPreConfirmedToken)
            {
                await TryCompensateSessionBoundPreConfirmedByAliasAsync(
                    basket,
                    preCheckSession,
                    request.ProviderAlias,
                    request.PaymentToken,
                    "Express checkout rejected while basket is in local pickup mode");
            }

            return CheckoutApiResult.BadRequest(new ExpressCheckoutResponseDto
            {
                Success = false,
                ErrorCode = "LOCAL_PICKUP_NOT_SUPPORTED",
                ErrorMessage = "Express checkout is not available for local pickup orders. Please switch to shipping or complete standard checkout."
            });
        }

        if (guardService.BasketHasSubscriptionProducts(basket))
        {
            if (isSessionBoundPreConfirmedToken)
            {
                await TryCompensateSessionBoundPreConfirmedByAliasAsync(
                    basket,
                    preCheckSession,
                    request.ProviderAlias,
                    request.PaymentToken,
                    "Express checkout rejected because basket contains subscription products");
            }

            return CheckoutApiResult.BadRequest(new ExpressCheckoutResponseDto
            {
                Success = false,
                ErrorMessage = "Express checkout is not available for subscription orders. Please complete checkout with a supported payment method."
            });
        }

        if (await checkoutService.BasketHasDigitalProductsAsync(
                new BasketHasDigitalProductsParameters { Basket = basket },
                cancellationToken))
        {
            if (!await guardService.IsAuthenticatedCustomerAsync())
            {
                if (isSessionBoundPreConfirmedToken)
                {
                    await TryCompensateSessionBoundPreConfirmedByAliasAsync(
                        basket,
                        preCheckSession,
                        request.ProviderAlias,
                        request.PaymentToken,
                        "Express checkout rejected because digital products require sign-in");
                }

                return CheckoutApiResult.BadRequest(new ExpressCheckoutResponseDto
                {
                    Success = false,
                    ErrorMessage = "An account is required to purchase digital products. Please sign in or create an account."
                });
            }
        }

        var expressConsentError = await guardService.ValidateSubscriptionAndConsentRequirementsAsync(
            basket,
            invoice: null,
            request.AcceptedTerms,
            request.AcceptedRecurringBilling,
            requireConsent: true,
            cancellationToken);
        if (expressConsentError != null)
        {
            if (isSessionBoundPreConfirmedToken)
            {
                await TryCompensateSessionBoundPreConfirmedByAliasAsync(
                    basket,
                    preCheckSession,
                    request.ProviderAlias,
                    request.PaymentToken,
                    "Express checkout rejected due to missing consent or terms acceptance");
            }

            return CheckoutApiResult.BadRequest(new ExpressCheckoutResponseDto
            {
                Success = false,
                ErrorMessage = expressConsentError
            });
        }

        var provider = await providerManager.GetProviderAsync(
            request.ProviderAlias,
            requireEnabled: true,
            cancellationToken);

        if (provider == null)
        {
            return CheckoutApiResult.BadRequest(new ExpressCheckoutResponseDto
            {
                Success = false,
                ErrorMessage = $"Payment provider '{request.ProviderAlias}' is not available."
            });
        }

        var (authorizedExpressMethod, expressMethodError) = guardService.ResolveAuthorizedStorefrontMethod(
            provider,
            request.MethodAlias,
            requireExpress: true);
        if (authorizedExpressMethod == null)
        {
            if (isSessionBoundPreConfirmedToken)
            {
                await TryCompensateSessionBoundPreConfirmedAsync(
                    provider,
                    basket,
                    preCheckSession,
                    request.ProviderAlias,
                    request.PaymentToken,
                    "Express checkout rejected due to unauthorized payment method");
            }

            return CheckoutApiResult.BadRequest(new ExpressCheckoutResponseDto
            {
                Success = false,
                ErrorMessage = expressMethodError ?? "Selected express payment method is not available in checkout."
            });
        }

        var expressRedeemedGiftCards = new List<CheckoutGiftCardHelper.RedeemedGiftCardEntry>();
        Invoice? trackedInvoice = null;
        var primaryPaymentCommitted = false;
        PaymentResult? taken = null;

        try
        {
            var billingAddress = MapExpressAddress(
                request.CustomerData.BillingAddress ?? request.CustomerData.ShippingAddress,
                request.CustomerData.Email,
                request.CustomerData.FullName,
                request.CustomerData.Phone);

            var shippingAddress = MapExpressAddress(
                request.CustomerData.ShippingAddress,
                request.CustomerData.Email,
                request.CustomerData.FullName,
                request.CustomerData.Phone);

            if (billingAddress == null)
            {
                if (isSessionBoundPreConfirmedToken)
                {
                    await TryCompensateSessionBoundPreConfirmedAsync(
                        provider,
                        basket,
                        preCheckSession,
                        request.ProviderAlias,
                        request.PaymentToken,
                        "Express checkout rejected due to missing address");
                }

                return CheckoutApiResult.BadRequest(new ExpressCheckoutResponseDto
                {
                    Success = false,
                    ErrorMessage = "No address provided. Please complete the checkout form."
                });
            }

            // Enforce explicit B2B required company field (opt-in setting).
            // Note: BillingPhoneRequired defaults to true for standard checkout forms, whereas
            // Express wallets (e.g. Stripe Express / PayPal Express / digital-only wallets) may omit phone.
            var expressRuntimeCheckout = storeSettingsService != null
                ? (await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)).Checkout
                : null;
            if (expressRuntimeCheckout != null &&
                expressRuntimeCheckout.CompanyFieldMode == CheckoutFieldRequirement.Required &&
                string.IsNullOrWhiteSpace(billingAddress.Company))
            {
                if (isSessionBoundPreConfirmedToken)
                {
                    await TryCompensateSessionBoundPreConfirmedAsync(
                        provider,
                        basket,
                        preCheckSession,
                        request.ProviderAlias,
                        request.PaymentToken,
                        "Express checkout rejected due to missing required company field");
                }

                return CheckoutApiResult.BadRequest(new ExpressCheckoutResponseDto
                {
                    Success = false,
                    ErrorMessage = "Company name is required for this store. Please complete the standard checkout form."
                });
            }

            if (shippingAddress != null && string.IsNullOrWhiteSpace(billingAddress.AddressOne))
            {
                billingAddress.AddressOne = shippingAddress.AddressOne;
                billingAddress.AddressTwo = shippingAddress.AddressTwo;
                billingAddress.TownCity = shippingAddress.TownCity;
                billingAddress.PostalCode = shippingAddress.PostalCode;
                billingAddress.CountyState = shippingAddress.CountyState;
                if (string.IsNullOrWhiteSpace(billingAddress.CountryCode))
                {
                    billingAddress.CountryCode = shippingAddress.CountryCode;
                }
            }

            var requiresShipping = guardService.BasketRequiresShipping(basket);
            var existingSession = await checkoutSessionService.GetSessionAsync(basket.Id, cancellationToken);
            if (requiresShipping &&
                string.Equals(existingSession.FulfillmentMode, "pickup", StringComparison.OrdinalIgnoreCase))
            {
                if (isSessionBoundPreConfirmedToken)
                {
                    await TryCompensateSessionBoundPreConfirmedAsync(
                        provider,
                        basket,
                        preCheckSession,
                        request.ProviderAlias,
                        request.PaymentToken,
                        "Express checkout rejected while basket is in local pickup mode");
                }

                return CheckoutApiResult.BadRequest(new ExpressCheckoutResponseDto
                {
                    Success = false,
                    ErrorCode = "LOCAL_PICKUP_NOT_SUPPORTED",
                    ErrorMessage = "Express checkout is not available for local pickup orders. Please switch to shipping or complete standard checkout."
                });
            }
            var effectiveAcceptsMarketing = request.AcceptsMarketing ?? existingSession.AcceptsMarketing;
            var hasExplicitExpressMarketing = request.AcceptsMarketing.HasValue
                ? true
                : (existingSession.HasExplicitMarketingPreference ?? false);
            var preserveExistingMarketing = !request.AcceptsMarketing.HasValue;
            var expressMarketingSource = request.AcceptsMarketing.HasValue
                ? Constants.MarketingConsentSources.ExpressCheckout
                : existingSession.MarketingConsentSource;
            Dictionary<Guid, string> shippingSelections = [];

            if (requiresShipping)
            {
                var sameAsBilling = shippingAddress == null ||
                                    request.CustomerData.BillingAddress == null ||
                                    string.IsNullOrWhiteSpace(request.CustomerData.BillingAddress.AddressOne);
                var effectiveShippingAddress = sameAsBilling ? billingAddress : (shippingAddress ?? billingAddress);

                var transientSession = new CheckoutSession
                {
                    BasketId = basket.Id,
                    BillingAddress = billingAddress,
                    ShippingAddress = effectiveShippingAddress,
                    ShippingSameAsBilling = sameAsBilling,
                    AcceptsMarketing = effectiveAcceptsMarketing,
                    HasExplicitMarketingPreference = hasExplicitExpressMarketing,
                    MarketingConsentSource = expressMarketingSource,
                    CurrentStep = CheckoutStep.Shipping
                };

                var groupingResult = await checkoutService.GetOrderGroupsAsync(
                    new GetOrderGroupsParameters
                    {
                        Basket = basket,
                        Session = transientSession
                    },
                    cancellationToken);

                var hasUnshippableGroup = groupingResult.Groups.Any(g => g.AvailableShippingOptions.Count == 0);
                if (!groupingResult.Success || groupingResult.Groups.Count == 0 || hasUnshippableGroup)
                {
                    string errorMessage;
                    string? errorCode = null;

                    if (groupingResult.StockErrors.Count > 0)
                    {
                        errorMessage = groupingResult.StockErrors.Count == 1
                            ? groupingResult.StockErrors[0]
                            : "Some items in your basket are currently out of stock.";
                        errorCode = "STOCK_UNAVAILABLE";
                    }
                    else
                    {
                        var nonStockErrors = groupingResult.Errors
                            .Where(e => !groupingResult.StockErrors.Contains(e))
                            .ToList();

                        errorMessage = nonStockErrors.Count > 0
                            ? string.Join(" ", nonStockErrors)
                            : hasUnshippableGroup
                                ? "We cannot ship to your selected address. Please choose a different shipping address."
                                : "Unable to calculate shipping for your address. Please try a different address or use standard checkout.";
                    }

                    logger.LogWarning(
                        "Express checkout: Order grouping failed for basket {BasketId}. Stock errors: {StockErrorCount}, Other errors: {OtherErrorCount}, Empty option groups: {HasUnshippableGroup}. Address not persisted.",
                        basket.Id,
                        groupingResult.StockErrors.Count,
                        groupingResult.Errors.Count - groupingResult.StockErrors.Count,
                        hasUnshippableGroup);

                    if (isSessionBoundPreConfirmedToken)
                    {
                        await TryCompensateSessionBoundPreConfirmedAsync(
                            provider,
                            basket,
                            preCheckSession,
                            request.ProviderAlias,
                            request.PaymentToken,
                            "Express checkout rejected due to shipping/stock grouping failure");
                    }

                    return CheckoutApiResult.BadRequest(new ExpressCheckoutResponseDto
                    {
                        Success = false,
                        ErrorMessage = errorMessage,
                        ErrorCode = errorCode
                    });
                }

                var requestedShippingKey = request.ProviderData != null &&
                                           request.ProviderData.TryGetValue("selectedShippingKey", out var rawSelectedKey) &&
                                           !string.IsNullOrWhiteSpace(rawSelectedKey)
                    ? rawSelectedKey.Trim()
                    : null;

                if (!string.IsNullOrWhiteSpace(requestedShippingKey))
                {
                    var autoSelections = ShippingAutoSelector.SelectOptions(groupingResult.Groups);
                    shippingSelections = new Dictionary<Guid, string>();
                    foreach (var group in groupingResult.Groups)
                    {
                        var matched = group.AvailableShippingOptions.FirstOrDefault(o =>
                            string.Equals(o.SelectionKey, requestedShippingKey, StringComparison.OrdinalIgnoreCase));
                        if (matched != null)
                        {
                            shippingSelections[group.GroupId] = matched.SelectionKey;
                        }
                        else if (existingSession.SelectedShippingOptions.TryGetValue(group.GroupId, out var existingKey) &&
                                 group.AvailableShippingOptions.Any(o => string.Equals(o.SelectionKey, existingKey, StringComparison.OrdinalIgnoreCase)))
                        {
                            shippingSelections[group.GroupId] = existingKey;
                        }
                        else if (autoSelections.TryGetValue(group.GroupId, out var autoKey))
                        {
                            shippingSelections[group.GroupId] = autoKey;
                        }
                    }
                }
                else if (existingSession.SelectedShippingOptions.Count > 0 &&
                         existingSession.SelectedShippingOptions.Values.All(v =>
                             !Core.Shipping.Extensions.SelectionKeyExtensions.TryParseLocalPickup(v, out _)))
                {
                    var allExistingValid = groupingResult.Groups.All(group =>
                        existingSession.SelectedShippingOptions.TryGetValue(group.GroupId, out var existingKey) &&
                        group.AvailableShippingOptions.Any(o => string.Equals(o.SelectionKey, existingKey, StringComparison.OrdinalIgnoreCase)));

                    if (allExistingValid && existingSession.SelectedShippingOptions.Count == groupingResult.Groups.Count)
                    {
                        shippingSelections = new Dictionary<Guid, string>(existingSession.SelectedShippingOptions);
                        logger.LogInformation(
                            "Express checkout: Using {Count} existing shipping selections from session for basket {BasketId}",
                            shippingSelections.Count,
                            basket.Id);
                    }
                    else
                    {
                        logger.LogInformation(
                            "Express checkout: Existing shipping selections are invalid or incomplete for wallet destination on basket {BasketId}. Auto-selecting.",
                            basket.Id);
                        shippingSelections = ShippingAutoSelector.SelectOptions(groupingResult.Groups);
                    }
                }
                else
                {
                    shippingSelections = ShippingAutoSelector.SelectOptions(groupingResult.Groups);

                    logger.LogInformation(
                        "Express checkout: Auto-selected cheapest shipping for {Count} groups, basket {BasketId}",
                        shippingSelections.Count,
                        basket.Id);
                }

                if (shippingSelections.Count != groupingResult.Groups.Count)
                {
                    logger.LogWarning(
                        "Express checkout: No shipping options available for basket {BasketId}. Address not persisted.",
                        basket.Id);

                    if (isSessionBoundPreConfirmedToken)
                    {
                        await TryCompensateSessionBoundPreConfirmedAsync(
                            provider,
                            basket,
                            preCheckSession,
                            request.ProviderAlias,
                            request.PaymentToken,
                            "Express checkout rejected because no shipping methods were available");
                    }

                    return CheckoutApiResult.BadRequest(new ExpressCheckoutResponseDto
                    {
                        Success = false,
                        ErrorMessage = "No shipping methods available for your location."
                    });
                }

                await checkoutSessionService.SaveAddressesAsync(new SaveSessionAddressesParameters
                {
                    BasketId = basket.Id,
                    Billing = billingAddress,
                    Shipping = sameAsBilling ? null : shippingAddress,
                    SameAsBilling = sameAsBilling,
                    AcceptsMarketing = effectiveAcceptsMarketing,
                    PreserveExistingMarketingPreference = preserveExistingMarketing,
                    HasExplicitMarketingPreference = hasExplicitExpressMarketing,
                    MarketingConsentSource = expressMarketingSource
                }, cancellationToken);

                await checkoutSessionService.SaveShippingSelectionsAsync(new SaveSessionShippingSelectionsParameters
                {
                    BasketId = basket.Id,
                    Selections = shippingSelections
                }, cancellationToken);

                logger.LogInformation(
                    "Express checkout: Shipping selections saved for {GroupCount} groups, combined total: {Total}",
                    shippingSelections.Count,
                    ShippingAutoSelector.CalculateCombinedTotal(groupingResult.Groups, shippingSelections));
            }
            else
            {
                await checkoutSessionService.SaveAddressesAsync(new SaveSessionAddressesParameters
                {
                    BasketId = basket.Id,
                    Billing = billingAddress,
                    Shipping = billingAddress,
                    SameAsBilling = true,
                    AcceptsMarketing = effectiveAcceptsMarketing,
                    PreserveExistingMarketingPreference = preserveExistingMarketing,
                    HasExplicitMarketingPreference = hasExplicitExpressMarketing,
                    MarketingConsentSource = expressMarketingSource
                }, cancellationToken);
            }

            var session = await checkoutSessionService.GetSessionAsync(basket.Id, cancellationToken);

            var expectedShippingTotal = requiresShipping
                ? basket.Shipping
                : 0m;
            var expectedTaxableShippingTotal = expectedShippingTotal;
            if (requiresShipping)
            {
                var updatedGrouping = await checkoutService.GetOrderGroupsAsync(
                    new GetOrderGroupsParameters
                    {
                        Basket = basket,
                        Session = session
                    },
                    cancellationToken);

                if (updatedGrouping.Success && updatedGrouping.Groups.Count > 0)
                {
                    expectedShippingTotal = ShippingAutoSelector.CalculateCombinedTotal(updatedGrouping.Groups, shippingSelections);
                    expectedTaxableShippingTotal = await CalculateTaxableShippingStoreTotalAsync(
                        updatedGrouping.Groups,
                        shippingSelections,
                        cancellationToken);
                }
            }

            if (QuotedBasket.GetShippingAmount(basket) is { } quotedShippingTotal)
            {
                expectedShippingTotal = quotedShippingTotal;
                expectedTaxableShippingTotal = quotedShippingTotal;
            }

            // Sync basket display currency with active storefront currency context before invoice lookup/creation
            var expressCurrencyCtx = await storefrontContextService.GetCurrencyContextAsync(cancellationToken);
            if (expressCurrencyCtx != null && !string.IsNullOrWhiteSpace(expressCurrencyCtx.CurrencyCode))
            {
                basket = await checkoutService.EnsureBasketCurrencyAsync(new EnsureBasketCurrencyParameters
                {
                    Basket = basket,
                    CurrencyCode = expressCurrencyCtx.CurrencyCode,
                    CurrencySymbol = expressCurrencyCtx.CurrencySymbol
                }, cancellationToken);
            }

            // Clear any previously selected standard payment method/fee so Express never inherits a standard method fee
            var hadStandardPaymentSelection = !string.IsNullOrWhiteSpace(session.SelectedPaymentProviderAlias) ||
                                              !string.IsNullOrWhiteSpace(session.SelectedPaymentMethodAlias) ||
                                              basket.PaymentFee is > 0m ||
                                              basket.LineItems.Any(li => li.LineItemType == LineItemType.PaymentFee);
            if (hadStandardPaymentSelection)
            {
                session.SelectedPaymentProviderAlias = null;
                session.SelectedPaymentMethodAlias = null;
                await checkoutSessionService.SaveSelectedPaymentMethodAsync(basket.Id, null, null, cancellationToken);
            }

            var shippingCountryChanged = !string.Equals(
                basket.ShippingAddress?.CountryCode,
                session.ShippingAddress?.CountryCode,
                StringComparison.OrdinalIgnoreCase);
            if (shippingCountryChanged && !string.IsNullOrWhiteSpace(session.ShippingAddress?.CountryCode))
            {
                await checkoutService.RefreshBasketMarketPricingAsync(
                    basket,
                    session.ShippingAddress.CountryCode,
                    expressCurrencyCtx?.CurrencyCode ?? basket.Currency,
                    cancellationToken);
            }

            var basketAddressOrShippingChanged =
                shippingCountryChanged ||
                hadStandardPaymentSelection ||
                !guardService.AddressesMatch(basket.BillingAddress, session.BillingAddress) ||
                !guardService.AddressesMatch(basket.ShippingAddress, session.ShippingAddress) ||
                basket.Shipping != expectedShippingTotal;

            if (basketAddressOrShippingChanged)
            {
                if (session.BillingAddress != null)
                {
                    basket.BillingAddress = session.BillingAddress;
                }
                if (session.ShippingAddress != null)
                {
                    basket.ShippingAddress = session.ShippingAddress;
                }
                await checkoutService.CalculateBasketAsync(new CalculateBasketParameters
                {
                    Basket = basket,
                    CountryCode = basket.ShippingAddress?.CountryCode,
                    RegionCode = basket.ShippingAddress?.CountyState?.RegionCode,
                    ShippingAmountOverride = expectedShippingTotal,
                    TaxableShippingAmountOverride = expectedTaxableShippingTotal,
                    ClearPaymentMethodSelection = true
                }, cancellationToken);
                basket.DateUpdated = DateTime.UtcNow;
                await SaveUnlessPaidAsync(basket, cancellationToken);
            }

            // Guard against concurrent double-submissions where an earlier request already settled this basket
            var existingSettledExpress = await invoiceService.GetPaidInvoiceForBasketAsync(basket.Id, cancellationToken);
            if (existingSettledExpress != null && guardService.ValidateInvoicePayable(existingSettledExpress) != null)
            {
                logger.LogInformation(
                    "Express checkout: Basket {BasketId} already has settled invoice {InvoiceId}. Returning existing confirmation.",
                    basket.Id,
                    existingSettledExpress.Id);

                var settledCt = CancellationToken.None;
                primaryPaymentCommitted = true;
                await checkoutSessionService.SaveActiveExpressOrderAsync(basket.Id, null, null, settledCt);
                await invoiceService.PublishDeferredInvoiceNotificationsAsync(existingSettledExpress.Id, settledCt);
                guardService.SetConfirmationToken(existingSettledExpress.Id);
                guardService.ClearBasketCookieAndSession(existingSettledExpress.BasketId);

                var settledPayment = existingSettledExpress.Payments?
                    .Where(p => p.PaymentSuccess && p.PaymentType == PaymentType.Payment)
                    .OrderByDescending(p => p.DateCreated)
                    .FirstOrDefault();

                return CheckoutApiResult.Ok(new ExpressCheckoutResponseDto
                {
                    Success = true,
                    InvoiceId = existingSettledExpress.Id,
                    PaymentId = settledPayment?.Id,
                    TransactionId = settledPayment?.TransactionId,
                    RedirectUrl = StoreRoutingHelper.BuildCheckoutUrl(httpContextAccessor.HttpContext, $"confirmation/{existingSettledExpress.Id}"),
                    Status = "completed"
                });
            }

            if (await QuoteTotalGuard.GetChangeAsync(
                    basket, session, checkoutSessionService, currencyService, cancellationToken, isWallet: true) is { } totalChange)
            {
                if (isSessionBoundPreConfirmedToken &&
                    !await TryCompensateSessionBoundPreConfirmedAsync(
                        provider,
                        basket,
                        preCheckSession,
                        request.ProviderAlias,
                        request.PaymentToken,
                        "Express checkout rejected because the wallet did not show the total of the quote"))
                {
                    return CheckoutApiResult.Ok(new ExpressCheckoutResponseDto
                    {
                        Success = false,
                        ErrorMessage = $"Your order total is now {QuoteTotalGuard.FormatTotal(basket, currencyService)}. {UnconfirmedPaymentResults.Message}",
                        ErrorCode = "PAYMENT_UNCONFIRMED"
                    });
                }

                return CheckoutApiResult.Ok(new ExpressCheckoutResponseDto
                {
                    Success = false,
                    ErrorMessage = totalChange,
                    ErrorMessageKey = QuoteTotalGuard.MessageKey,
                    FormattedTotal = QuoteTotalGuard.FormatTotal(basket, currencyService),
                    Total = QuotedBasket.GetTerms(basket)?.Payable?.Total,
                    Currency = QuotedBasket.GetTerms(basket)?.CurrencyCode
                });
            }

            var existingInvoice = await invoiceService.GetUnpaidInvoiceForBasketAsync(basket.Id, cancellationToken);
            Invoice invoice;
            if (existingInvoice != null && guardService.ExpressInvoiceMatchesSession(existingInvoice, session, expectedShippingTotal, basket.Currency))
            {
                logger.LogInformation(
                    "Express checkout: Reusing existing unpaid invoice {InvoiceId} for basket {BasketId}",
                    existingInvoice.Id,
                    basket.Id);
                invoice = existingInvoice;
            }
            else
            {
                var createResult = await invoiceService.CreateOrderFromBasketAsync(basket, session, source: null, cancellationToken, suppressNotifications: true);
                if (!createResult.Success || createResult.ResultObject == null)
                {
                    var errorMsg = createResult.Messages.FirstOrDefault()?.Message ?? "Failed to create invoice";
                    logger.LogError("Express checkout invoice creation failed for basket {BasketId}: {Error}", basket.Id, errorMsg);

                    if (isSessionBoundPreConfirmedToken)
                    {
                        await TryCompensateSessionBoundPreConfirmedAsync(
                            provider,
                            basket,
                            preCheckSession,
                            request.ProviderAlias,
                            request.PaymentToken,
                            "Express checkout invoice creation failed");
                    }

                    return CheckoutApiResult.Ok(new ExpressCheckoutResponseDto { Success = false, ErrorMessage = errorMsg });
                }

                invoice = createResult.ResultObject;
                logger.LogInformation(
                    "Express checkout: Invoice {InvoiceId} created from basket {BasketId} for {Email}",
                    invoice.Id,
                    basket.Id,
                    request.CustomerData.Email);
            }

            await checkoutSessionService.SetInvoiceIdAsync(basket.Id, invoice.Id, cancellationToken);
            trackedInvoice = invoice;

            // Express pricing never carries a standard method fee and the session selection was cleared above, so record
            // the express provider/method on the invoice: invoice-id payment paths then cannot pay it with another method.
            await StampExpressPaymentMethodAsync(invoice, request.ProviderAlias, authorizedExpressMethod.Alias, cancellationToken);

            if (prepareBrowserPayment != null)
            {
                return await prepareBrowserPayment(basket, session, invoice, provider, authorizedExpressMethod);
            }

            // Serialize gift-card redemption, payable guard, gateway charge, and payment recording per invoice
            // so Express Checkout cannot race with standard /process-payment, saved-card checkout, or webhooks.
            ExpressCheckoutResponseDto? completed = null;
            var expressResult = await InvoicePaymentLocks.ExecuteLockedAsync(invoice.Id, async () =>
            {
            var freshExpressInvoice = await invoiceService.GetInvoiceAsync(invoice.Id, cancellationToken) ?? invoice;
            var expressPayableError = guardService.ValidateInvoicePayable(freshExpressInvoice);
            if (expressPayableError != null)
            {
                logger.LogWarning("Express checkout blocked for invoice {InvoiceId}: {Reason}", freshExpressInvoice.Id, expressPayableError);

                var alreadyRecordedForToken = !string.IsNullOrWhiteSpace(request.PaymentToken) &&
                    freshExpressInvoice.Payments?.Any(p =>
                        p.PaymentSuccess &&
                        p.PaymentType == PaymentType.Payment &&
                        string.Equals(p.TransactionId, request.PaymentToken, StringComparison.Ordinal)) == true;

                if (isSessionBoundPreConfirmedToken && !alreadyRecordedForToken)
                {
                    await TryCompensateSessionBoundPreConfirmedAsync(
                        provider,
                        basket,
                        preCheckSession,
                        request.ProviderAlias,
                        request.PaymentToken,
                        "Express checkout blocked because invoice is no longer payable",
                        invoiceId: freshExpressInvoice.Id);
                }

                return CheckoutApiResult.Ok(new ExpressCheckoutResponseDto
                {
                    Success = false,
                    InvoiceId = freshExpressInvoice.Id,
                    ErrorMessage = expressPayableError
                });
            }

            invoice = freshExpressInvoice;
            trackedInvoice = invoice;

            var expressChargeAmount = invoice.Total;
            if (giftCardService != null && session.AppliedGiftCards.Count > 0)
            {
                var authCustomerId = await CheckoutGiftCardHelper.ResolveAuthenticatedCustomerIdAsync(memberManager, customerService, cancellationToken);
                var gcOutcome = await CheckoutGiftCardHelper.RedeemSessionGiftCardsForInvoiceAsync(
                    giftCardService,
                    paymentService,
                    invoice,
                    session,
                    expressRedeemedGiftCards,
                    authCustomerId,
                    cancellationToken).UnlessCancelledAsync(invoiceService, invoice.Id);
                if (!gcOutcome.Success)
                {
                    await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                        giftCardService,
                        paymentService,
                        logger,
                        invoice.Id,
                        expressRedeemedGiftCards,
                        CancellationToken.None);

                    if (isSessionBoundPreConfirmedToken &&
                        !await TryCompensateSessionBoundPreConfirmedAsync(
                            provider,
                            basket,
                            preCheckSession,
                            request.ProviderAlias,
                            request.PaymentToken,
                            "Express checkout gift card redemption failed",
                            invoiceId: invoice.Id))
                    {
                        return CheckoutApiResult.Ok(new ExpressCheckoutResponseDto
                        {
                            Success = false,
                            InvoiceId = invoice.Id,
                            ErrorMessage = UnconfirmedPaymentResults.Message,
                            ErrorCode = "PAYMENT_UNCONFIRMED"
                        });
                    }

                    return CheckoutApiResult.Ok(new ExpressCheckoutResponseDto
                    {
                        Success = false,
                        InvoiceId = invoice.Id,
                        ErrorMessage = gcOutcome.ErrorMessage ?? "Gift card redemption failed."
                    });
                }

                expressChargeAmount = gcOutcome.RemainingBalanceDue;
                if (expressChargeAmount <= 0m)
                {
                    if (isSessionBoundPreConfirmedToken)
                    {
                        await TryCompensateSessionBoundPreConfirmedAsync(
                            provider,
                            basket,
                            preCheckSession,
                            request.ProviderAlias,
                            request.PaymentToken,
                            "Express checkout order was already 100% covered by gift cards",
                            invoiceId: invoice.Id);
                    }

                    primaryPaymentCommitted = true;
                    await checkoutSessionService.SaveActiveExpressOrderAsync(basket.Id, null, null, CancellationToken.None);
                    await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoice.Id, CancellationToken.None);
                    guardService.SetConfirmationToken(invoice.Id);
                    guardService.ClearBasketCookieAndSession(invoice.BasketId);

                    return CheckoutApiResult.Ok(new ExpressCheckoutResponseDto
                    {
                        Success = true,
                        InvoiceId = invoice.Id,
                        RedirectUrl = StoreRoutingHelper.BuildCheckoutUrl(httpContextAccessor.HttpContext, $"confirmation/{invoice.Id}")
                    });
                }
            }

            var expressIdempotencyKey = ExpressPaymentKeys.GetKey(basket.Id, request.ProviderAlias, request.MethodAlias, request.PaymentToken);

            // Stripe took the money already, for an amount that it compares itself
            if (!IsPreConfirmedExpressToken(request.ProviderAlias, request.PaymentToken) &&
                WalletTotalGuard.GetNewTotal(
                    expressChargeAmount,
                    invoice.CurrencyCode,
                    invoice.CurrencySymbol,
                    request.ApprovedTotal,
                    request.ApprovedCurrency,
                    currencyService) is { } newTotal)
            {
                if (giftCardService != null && expressRedeemedGiftCards.Count > 0)
                {
                    await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                        giftCardService,
                        paymentService,
                        logger,
                        invoice.Id,
                        expressRedeemedGiftCards,
                        CancellationToken.None);
                }

                return CheckoutApiResult.Ok(new ExpressCheckoutResponseDto
                {
                    Success = false,
                    InvoiceId = invoice.Id,
                    ErrorMessage = QuoteTotalGuard.CreateMessage(newTotal),
                    ErrorMessageKey = QuoteTotalGuard.MessageKey,
                    FormattedTotal = newTotal,
                    Total = expressChargeAmount,
                    Currency = invoice.CurrencyCode
                });
            }

            // Save that this payment is being made before the gateway hears about it
            var attempts = (paymentService as PaymentService)?.Attempts;
            var claim = attempts == null
                ? null
                : await attempts.StartAsync(
                    new PaymentAttemptRequest { InvoiceId = invoice.Id, ProviderAlias = request.ProviderAlias, Key = expressIdempotencyKey },
                    cancellationToken);
            if (claim?.Refusal is { } refusal)
            {
                // Another payment for this order is not finished. Its gift cards stay with it.
                if (isSessionBoundPreConfirmedToken)
                {
                    await TryCompensateSessionBoundPreConfirmedAsync(
                        provider,
                        basket,
                        preCheckSession,
                        request.ProviderAlias,
                        request.PaymentToken,
                        "Express checkout blocked because another payment for the order is not finished",
                        invoiceId: invoice.Id);
                }

                return CheckoutApiResult.Ok(new ExpressCheckoutResponseDto
                {
                    Success = false,
                    InvoiceId = invoice.Id,
                    ErrorMessage = refusal.ErrorMessage
                });
            }

            // The gateway repeats its first answer for this key, instead of charging again
            var providerData = guardService.MergeInvoiceIdIntoProviderData(request.ProviderData, claim?.GatewayInvoiceId ?? invoice.Id);
            providerData[ExpressPaymentKeys.ProviderDataKey] = ExpressPaymentKeys.GetGatewayKey(expressIdempotencyKey, claim);
            var expressRequest = new ExpressCheckoutRequest
            {
                BasketId = basket.Id,
                MethodAlias = request.MethodAlias ?? request.ProviderAlias,
                PaymentToken = request.PaymentToken,
                Amount = expressChargeAmount,
                Currency = invoice.CurrencyCode,
                CustomerData = new ExpressCheckoutCustomerData
                {
                    Email = request.CustomerData.Email,
                    Phone = request.CustomerData.Phone,
                    FullName = request.CustomerData.FullName,
                    ShippingAddress = MapDtoToExpressAddress(request.CustomerData.ShippingAddress),
                    BillingAddress = request.CustomerData.BillingAddress != null
                        ? MapDtoToExpressAddress(request.CustomerData.BillingAddress)
                        : null
                },
                ProviderData = providerData
            };

            var result = await GatewayCallBudget.RunAsync(
                token => provider.Provider.ProcessExpressCheckoutAsync(expressRequest, token),
                message => ExpressCheckoutResult.TransientFailure(message),
                logger,
                $"Express checkout payment for invoice {invoice.Id} via {request.ProviderAlias}");
            if (claim != null)
            {
                var interpreted = await attempts!.FinishAsync(claim, new PaymentResult
                {
                    Success = result.Success,
                    Status = result.Status,
                    TransactionId = result.TransactionId,
                    GatewayReference = ExpressPaymentKeys.GetGatewayReference(result, request.ProviderAlias, request.PaymentToken),
                    ErrorMessage = result.ErrorMessage,
                    ErrorCode = result.ErrorCode,
                    IsTransientFailure = result.IsTransientFailure,
                    IsDefinitive = result.IsDefinitive
                }, expressRequest.WasSentWithoutKey);
                result.Success = interpreted.Success;
                result.Status = interpreted.Status;
                result.IsTransientFailure = interpreted.IsTransientFailure;
                result.ErrorMessage = interpreted.ErrorMessage;
                result.ErrorCode = interpreted.ErrorCode;
            }

            if (result is { Success: false, IsTransientFailure: true })
            {
                // Wallet payments confirmed in the browser aren't linked to the invoice yet, so no webhook could settle
                // them later: cancel those and release the gift cards. Anything else may still settle, so keep the holds.
                if (isSessionBoundPreConfirmedToken)
                {
                    await TryCompensateSessionBoundPreConfirmedAsync(
                        provider,
                        basket,
                        preCheckSession,
                        request.ProviderAlias,
                        request.PaymentToken,
                        "Express checkout payment could not be confirmed",
                        invoiceId: invoice.Id);

                    if (giftCardService != null && expressRedeemedGiftCards.Count > 0)
                    {
                        await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                            giftCardService,
                            paymentService,
                            logger,
                            invoice.Id,
                            expressRedeemedGiftCards,
                            CancellationToken.None);
                    }
                }

                return CheckoutApiResult.Ok(new ExpressCheckoutResponseDto
                {
                    Success = false,
                    InvoiceId = invoice.Id,
                    ErrorMessage = UnconfirmedPaymentResults.Message,
                    ErrorCode = "PAYMENT_UNCONFIRMED"
                });
            }

            if (!result.Success)
            {
                if (giftCardService != null && expressRedeemedGiftCards.Count > 0)
                {
                    await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                        giftCardService,
                        paymentService,
                        logger,
                        invoice.Id,
                        expressRedeemedGiftCards,
                        CancellationToken.None);
                }

                if (string.Equals(result.ErrorCode, "amount_mismatch", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(result.ErrorCode, "currency_mismatch", StringComparison.OrdinalIgnoreCase))
                {
                    var compensationTxId = !string.IsNullOrWhiteSpace(result.TransactionId)
                        ? result.TransactionId
                        : (isSessionBoundPreConfirmedToken ? request.PaymentToken : null);

                    if (!string.IsNullOrWhiteSpace(compensationTxId))
                    {
                        if (IsPreConfirmedExpressToken(request.ProviderAlias, compensationTxId))
                        {
                            if (isSessionBoundPreConfirmedToken)
                            {
                                await TryCompensateSessionBoundPreConfirmedAsync(
                                    provider,
                                    basket,
                                    preCheckSession,
                                    request.ProviderAlias,
                                    compensationTxId,
                                    $"Express checkout rejected ({result.ErrorCode})",
                                    invoiceId: invoice.Id);
                            }
                        }
                        else
                        {
                            await TryCompensateFailedExpressPaymentAsync(
                                provider,
                                compensationTxId,
                                $"Express checkout rejected ({result.ErrorCode})",
                                basketId: basket.Id,
                                invoiceId: invoice.Id);
                        }
                    }
                }

                logger.LogWarning(
                    "Express checkout payment failed for invoice {InvoiceId}: {Error}",
                    invoice.Id,
                    result.ErrorMessage);

                return CheckoutApiResult.Ok(new ExpressCheckoutResponseDto
                {
                    Success = false,
                    ErrorMessage = result.ErrorMessage,
                    ErrorCode = result.ErrorCode
                });
            }

            if (result.Status != PaymentResultStatus.Completed &&
                result.Status != PaymentResultStatus.Authorized)
            {
                if (result.Status != PaymentResultStatus.Pending &&
                    giftCardService != null &&
                    expressRedeemedGiftCards.Count > 0)
                {
                    await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                        giftCardService,
                        paymentService,
                        logger,
                        invoice.Id,
                        expressRedeemedGiftCards,
                        CancellationToken.None);
                }

                logger.LogInformation(
                    "Express checkout payment for invoice {InvoiceId} returned non-settled status {Status}; deferring payment recording until webhook confirmation.",
                    invoice.Id,
                    result.Status);

                return CheckoutApiResult.Ok(new ExpressCheckoutResponseDto
                {
                    Success = false,
                    InvoiceId = invoice.Id,
                    ErrorMessage = result.ErrorMessage ?? "Your payment is still processing. Please wait for confirmation.",
                    ErrorCode = result.Status == PaymentResultStatus.Pending ? "PAYMENT_PENDING" : result.ErrorCode
                });
            }

            var transactionId = result.TransactionId;
            if (string.IsNullOrEmpty(transactionId))
            {
                transactionId = ExpressPaymentKeys.GetFallbackTransactionId(invoice.Id, request.ProviderAlias, request.MethodAlias, request.PaymentToken);
            }

            taken = PaymentResult.Completed(transactionId, result.Amount);

            // Money has been charged/authorized at the provider: never let caller disconnect abort recording or notifications.
            var postExpressCt = CancellationToken.None;
            var hasExpressSettlement = !string.IsNullOrWhiteSpace(result.SettlementCurrency) ||
                                       result.SettlementExchangeRate.HasValue ||
                                       result.SettlementAmount.HasValue;
            var paymentResult = await paymentService.RecordPaymentAsync(
                new RecordPaymentParameters
                {
                    InvoiceId = invoice.Id,
                    ProviderAlias = request.ProviderAlias,
                    MethodAlias = authorizedExpressMethod.Alias,
                    MethodDisplayName = authorizedExpressMethod.DisplayName,
                    Amount = result.Amount,
                    CurrencyCode = invoice.CurrencyCode,
                    TransactionId = transactionId,
                    GatewayReference = result.GatewayReference,
                    IdempotencyKey = expressIdempotencyKey,
                    SettlementCurrencyCode = result.SettlementCurrency,
                    SettlementExchangeRate = result.SettlementExchangeRate,
                    SettlementAmount = result.SettlementAmount,
                    SettlementExchangeRateSource = hasExpressSettlement ? request.ProviderAlias : null,
                    RiskScore = result.RiskScore,
                    RiskScoreSource = result.RiskScoreSource,
                    CaptureStatus = result.Status == PaymentResultStatus.Authorized
                        ? PaymentCaptureStatus.Authorized
                        : PaymentCaptureStatus.Captured
                },
                postExpressCt);

            if (!paymentResult.Success || paymentResult.ResultObject == null)
            {
                if (giftCardService != null && expressRedeemedGiftCards.Count > 0)
                {
                    await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                        giftCardService,
                        paymentService,
                        logger,
                        invoice.Id,
                        expressRedeemedGiftCards,
                        CancellationToken.None);
                }

                taken = null; // Handled here
                if (attempts != null)
                {
                    await attempts.MarkUnsavedAsync(
                        invoice.Id,
                        request.ProviderAlias,
                        expressIdempotencyKey,
                        PaymentResult.Completed(transactionId, result.Amount));
                }

                // Best-effort compensation if the gateway charged an unrecorded transaction (replays and unowned intents are skipped inside helper)
                var gatewayTxId = !string.IsNullOrWhiteSpace(result.TransactionId)
                    ? result.TransactionId
                    : (isSessionBoundPreConfirmedToken ? request.PaymentToken : null);
                if (!string.IsNullOrWhiteSpace(gatewayTxId))
                {
                    if (IsPreConfirmedExpressToken(request.ProviderAlias, gatewayTxId))
                    {
                        if (isSessionBoundPreConfirmedToken)
                        {
                            await TryCompensateSessionBoundPreConfirmedAsync(
                                provider,
                                basket,
                                preCheckSession,
                                request.ProviderAlias,
                                gatewayTxId,
                                "Express checkout payment recording failed",
                                isAuthorizedOnly: result.Status == PaymentResultStatus.Authorized,
                                invoiceId: invoice.Id);
                        }
                    }
                    else
                    {
                        await TryCompensateFailedExpressPaymentAsync(
                            provider,
                            gatewayTxId,
                            "Express checkout payment recording failed",
                            isAuthorizedOnly: result.Status == PaymentResultStatus.Authorized,
                            basketId: basket.Id,
                            invoiceId: invoice.Id);
                    }
                }

                logger.LogError(
                    "Failed to record payment for invoice {InvoiceId}: {Error}",
                    invoice.Id,
                    paymentResult.Messages.FirstOrDefault()?.Message ?? "Unknown error");

                return CheckoutApiResult.Ok(new ExpressCheckoutResponseDto
                {
                    Success = false,
                    ErrorMessage = "Payment was processed but failed to record. Please contact support."
                });
            }

            var payment = paymentResult.ResultObject;
            if (payment.InvoiceId != invoice.Id)
            {
                if (giftCardService != null && expressRedeemedGiftCards.Count > 0)
                {
                    await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                        giftCardService,
                        paymentService,
                        logger,
                        invoice.Id,
                        expressRedeemedGiftCards,
                        CancellationToken.None);
                }

                logger.LogError(
                    "Recorded express payment {PaymentId} belongs to invoice {ActualInvoiceId} rather than expected invoice {ExpectedInvoiceId}.",
                    payment.Id,
                    payment.InvoiceId,
                    invoice.Id);

                return CheckoutApiResult.Ok(new ExpressCheckoutResponseDto
                {
                    Success = false,
                    InvoiceId = invoice.Id,
                    ErrorMessage = "Payment could not be verified for this order. Please contact support."
                });
            }

            var (isExpressSettledOrAuthorized, postExpressPaymentStatus) = await IsExpressInvoiceCoveredAsync(
                invoice,
                expressChargeAmount,
                payment,
                postExpressCt);
            if (!isExpressSettledOrAuthorized)
            {
                if (giftCardService != null && expressRedeemedGiftCards.Count > 0)
                {
                    await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                        giftCardService,
                        paymentService,
                        logger,
                        invoice.Id,
                        expressRedeemedGiftCards,
                        CancellationToken.None);
                }

                logger.LogWarning(
                    "Express checkout payment {PaymentId} for invoice {InvoiceId} did not settle full invoice total (Status={Status}, Recorded={Amount}, InvoiceTotal={InvoiceTotal}).",
                    payment.Id,
                    invoice.Id,
                    postExpressPaymentStatus,
                    payment.Amount,
                    invoice.Total);

                return CheckoutApiResult.Ok(new ExpressCheckoutResponseDto
                {
                    Success = false,
                    InvoiceId = invoice.Id,
                    ErrorMessage = "Payment did not cover the order total. Please contact support."
                });
            }

            primaryPaymentCommitted = true;

            logger.LogInformation(
                "Express checkout completed for invoice {InvoiceId}, PaymentId: {PaymentId}, TransactionId: {TransactionId}",
                invoice.Id,
                payment.Id,
                transactionId);

            await checkoutSessionService.SaveActiveExpressOrderAsync(basket.Id, null, null, postExpressCt);
            await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoice.Id, postExpressCt);
            guardService.SetConfirmationToken(invoice.Id);
            guardService.ClearBasketCookieAndSession(invoice.BasketId);

            completed = new ExpressCheckoutResponseDto
            {
                Success = true,
                InvoiceId = invoice.Id,
                PaymentId = payment.Id,
                TransactionId = transactionId,
                Status = result.Status switch
                {
                    PaymentResultStatus.Completed => "completed",
                    PaymentResultStatus.Authorized => "authorized",
                    PaymentResultStatus.Pending => "pending",
                    _ => "unknown"
                }
            };
            return CheckoutApiResult.Ok(completed);
            }, cancellationToken);

            if (completed != null)
            {
                // Not while the invoice is locked: the offers have their own lock, and ending them needs the invoice
                string redirectUrl;
                try
                {
                    redirectUrl = await guardService.ResolvePostPurchaseRedirectAsync(
                        invoice.Id,
                        request.ProviderAlias,
                        null,
                        CancellationToken.None);
                }
                catch (Exception ppEx)
                {
                    logger.LogWarning(ppEx, "Failed to resolve post-purchase redirect after express checkout for invoice {InvoiceId}. Falling back to confirmation.", invoice.Id);
                    redirectUrl = StoreRoutingHelper.BuildCheckoutUrl(httpContextAccessor.HttpContext, $"confirmation/{invoice.Id}");
                }

                completed.RedirectUrl = redirectUrl;
                completed.HasPostPurchaseOffers = IsPostPurchaseRedirect(redirectUrl);
            }

            return expressResult;
        }
        catch (Exception ex)
        {
            if (primaryPaymentCommitted && trackedInvoice != null)
            {
                // The order is paid, only the work after it failed
                logger.LogError(ex, "Express checkout for invoice {InvoiceId} is paid, but could not be finished.", trackedInvoice.Id);
                guardService.SetConfirmationToken(trackedInvoice.Id);
                return CheckoutApiResult.Ok(new ExpressCheckoutResponseDto
                {
                    Success = true,
                    InvoiceId = trackedInvoice.Id,
                    TransactionId = taken?.TransactionId,
                    RedirectUrl = StoreRoutingHelper.BuildCheckoutUrl(httpContextAccessor.HttpContext, $"confirmation/{trackedInvoice.Id}"),
                    Status = "completed"
                });
            }

            if (!primaryPaymentCommitted)
            {
                if (giftCardService != null && trackedInvoice != null && expressRedeemedGiftCards.Count > 0)
                {
                    await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                        giftCardService,
                        paymentService,
                        logger,
                        trackedInvoice.Id,
                        expressRedeemedGiftCards,
                        CancellationToken.None);
                }

                if (isSessionBoundPreConfirmedToken)
                {
                    await TryCompensateSessionBoundPreConfirmedAsync(
                        provider,
                        basket,
                        preCheckSession,
                        request.ProviderAlias,
                        request.PaymentToken,
                        "Express checkout failed with unexpected exception",
                        invoiceId: trackedInvoice?.Id);
                }
                else if (taken != null)
                {
                    if (trackedInvoice != null && (paymentService as PaymentService)?.Attempts is { } attempts)
                    {
                        await attempts.MarkUnsavedAsync(
                            trackedInvoice.Id,
                            request.ProviderAlias,
                            ExpressPaymentKeys.GetKey(basket.Id, request.ProviderAlias, request.MethodAlias, request.PaymentToken),
                            taken);
                    }

                    await TryCompensateFailedExpressPaymentAsync(
                        provider,
                        taken.TransactionId,
                        "Express checkout failed after the wallet was charged",
                        basketId: basket.Id,
                        invoiceId: trackedInvoice?.Id);
                }
                else if (IsPreConfirmedExpressToken(request.ProviderAlias, request.PaymentToken))
                {
                    _keepsMoney = true; // This session cannot prove that the payment is its own, so it cannot give it back
                }
            }

            logger.LogError(ex, "Express checkout failed for basket {BasketId}", basket.Id);

            return CheckoutApiResult.Ok(new ExpressCheckoutResponseDto
            {
                Success = false,
                ErrorMessage = "An error occurred processing your payment. Please try again."
            });
        }
    }

    /// <inheritdoc />
    public async Task<ExpressCheckoutConfigDto> GetExpressCheckoutConfigAsync(
        CancellationToken cancellationToken = default)
    {
        var methods = await providerManager.GetExpressCheckoutMethodsAsync(cancellationToken);
        var basket = await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken);

        var expressLayout = await GetEffectiveExpressCheckoutLayoutAsync(cancellationToken);

        if (basket == null ||
            !basket.LineItems.Any(li => li.ProductId.HasValue || li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.GiftCard) ||
            guardService.BasketHasSubscriptionProducts(basket))
        {
            var emptyCurrency = basket?.Currency ?? await GetEffectiveStoreCurrencyCodeAsync(cancellationToken);
            return new ExpressCheckoutConfigDto { Currency = emptyCurrency, Layout = expressLayout, Methods = [] };
        }

        var displayContext = await storefrontContextService.GetDisplayContextAsync(cancellationToken);
        var countryCode = displayContext.TaxCountryCode;

        var existingSession = await checkoutSessionService.GetSessionAsync(basket.Id, cancellationToken);
        var shippingAddress = string.IsNullOrEmpty(existingSession.ShippingAddress.CountryCode)
            ? addressFactory.CreateCountryOnly(countryCode)
            : existingSession.ShippingAddress;

        var estimatedShipping = 0m;
        var taxableShipping = 0m;
        List<OrderShipping> orderShipping = [];
        var tempSession = new CheckoutSession
        {
            BasketId = basket.Id,
            ShippingAddress = shippingAddress,
            SelectedShippingOptions = existingSession.SelectedShippingOptions
        };

        var groupingResult = await checkoutService.GetOrderGroupsAsync(
            new GetOrderGroupsParameters
            {
                Basket = basket,
                Session = tempSession
            },
            cancellationToken);
        if (groupingResult.Success && groupingResult.Groups.Count > 0)
        {
            var shippingSelections = existingSession.SelectedShippingOptions.Count > 0
                ? existingSession.SelectedShippingOptions
                : ShippingAutoSelector.SelectOptions(groupingResult.Groups);

            estimatedShipping = ShippingAutoSelector.CalculateCombinedTotal(
                groupingResult.Groups,
                shippingSelections);
            orderShipping = await GetOrderShippingAsync(groupingResult.Groups, shippingSelections, cancellationToken);
            taxableShipping = orderShipping.Where(x => x.IsTaxable).Sum(x => x.Cost);
        }

        var currencyCtx = await storefrontContextService.GetCurrencyContextAsync(cancellationToken);
        if (currencyCtx != null && !string.IsNullOrWhiteSpace(currencyCtx.CurrencyCode))
        {
            basket = await checkoutService.EnsureBasketCurrencyAsync(new EnsureBasketCurrencyParameters
            {
                Basket = basket,
                CurrencyCode = currencyCtx.CurrencyCode,
                CurrencySymbol = currencyCtx.CurrencySymbol
            }, cancellationToken);
        }

        var resolvedCountryCode = shippingAddress.CountryCode ?? countryCode;
        var resolvedRegionCode = shippingAddress.CountyState?.RegionCode;

        await checkoutService.CalculateBasketAsync(
            new CalculateBasketParameters
            {
                Basket = basket,
                CountryCode = resolvedCountryCode,
                RegionCode = resolvedRegionCode,
                ShippingAmountOverride = estimatedShipping,
                TaxableShippingAmountOverride = taxableShipping,
                ShippingCharges = ToShippingCharges(orderShipping),
                ClearPaymentMethodSelection = true
            },
            cancellationToken);

        var amounts = await GetPresentmentAmountsAsync(
            basket,
            cancellationToken,
            fallbackShippingCountryCode: resolvedCountryCode,
            fallbackShippingRegionCode: resolvedRegionCode,
            orderShipping);

        var netExpressAmount = await DeductVerifiedGiftCardsAsync(
            basket,
            existingSession,
            amounts.Total,
            amounts.Currency,
            cancellationToken);

        var requiresShipping = guardService.BasketRequiresShipping(basket);
        var allowedShippingCountries = requiresShipping
            ? await GetAllowedShippingCountryCodesAsync(cancellationToken)
            : null;
        var config = new ExpressCheckoutConfigDto
        {
            Currency = amounts.Currency,
            Amount = netExpressAmount,
            SubTotal = amounts.SubTotal,
            Shipping = amounts.Shipping,
            Tax = amounts.Tax,
            DecimalPlaces = amounts.DecimalPlaces,
            CountryCode = resolvedCountryCode,
            RequiresShipping = requiresShipping,
            IsDigitalOnly = !requiresShipping,
            Layout = expressLayout,
            AllowedShippingCountries = allowedShippingCountries,
            Methods = []
        };

        if (netExpressAmount > 0m)
        {
            await PopulateMethodConfigsAsync(config, methods, cancellationToken);
        }

        return config;
    }

    /// <inheritdoc />
    public async Task<ExpressCheckoutConfigDto> BuildExpressConfigFromBasketAsync(
        Basket basket,
        CancellationToken ct = default)
    {
        var methods = await providerManager.GetExpressCheckoutMethodsAsync(ct);
        var expressLayout = await GetEffectiveExpressCheckoutLayoutAsync(ct);

        if (methods.Count == 0 ||
            !basket.LineItems.Any(li => li.ProductId.HasValue || li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.GiftCard) ||
            guardService.BasketHasSubscriptionProducts(basket))
        {
            var emptyCurrency = basket.Currency ?? await GetEffectiveStoreCurrencyCodeAsync(ct);
            return new ExpressCheckoutConfigDto { Currency = emptyCurrency, Layout = expressLayout, Methods = [] };
        }

        var session = await checkoutSessionService.GetSessionAsync(basket.Id, ct);
        var amounts = await GetPresentmentAmountsAsync(
            await WithoutPaymentFeeAsync(basket, ct),
            ct,
            orderShipping: await GetForeignOrderShippingAsync(basket, session, ct));
        var netExpressAmount = session != null
            ? await DeductVerifiedGiftCardsAsync(
                basket,
                session,
                amounts.Total,
                amounts.Currency,
                ct)
            : amounts.Total;

        var resolvedCountryCode = !string.IsNullOrWhiteSpace(session?.ShippingAddress?.CountryCode)
            ? session.ShippingAddress.CountryCode
            : (!string.IsNullOrWhiteSpace(basket.ShippingAddress?.CountryCode)
                ? basket.ShippingAddress.CountryCode
                : (await storefrontContextService.GetDisplayContextAsync(ct))?.TaxCountryCode
                  ?? settings.Value.DefaultShippingCountry
                  ?? Constants.FallbackCountryCode);
        var requiresShipping = guardService.BasketRequiresShipping(basket);
        var allowedShippingCountries = requiresShipping
            ? await GetAllowedShippingCountryCodesAsync(ct)
            : null;

        var config = new ExpressCheckoutConfigDto
        {
            Currency = amounts.Currency,
            Amount = netExpressAmount,
            SubTotal = amounts.SubTotal,
            Shipping = amounts.Shipping,
            Tax = amounts.Tax,
            DecimalPlaces = amounts.DecimalPlaces,
            CountryCode = resolvedCountryCode,
            RequiresShipping = requiresShipping,
            IsDigitalOnly = !requiresShipping,
            Layout = expressLayout,
            AllowedShippingCountries = allowedShippingCountries,
            Methods = []
        };

        if (netExpressAmount > 0m)
        {
            await PopulateMethodConfigsAsync(config, methods, ct);
        }

        return config;
    }

    private async Task<List<string>?> GetAllowedShippingCountryCodesAsync(CancellationToken ct)
    {
        var countries = await checkoutService.GetAvailableCountriesAsync(
            new GetAvailableShippingCountriesParameters(),
            ct);
        if (countries is not { Count: > 0 })
        {
            return null;
        }

        var codes = countries
            .Select(c => c.Code?.Trim().ToUpperInvariant())
            .Where(c => !string.IsNullOrWhiteSpace(c) && c!.Length == 2 && c.All(char.IsAsciiLetter))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
            .Cast<string>()
            .ToList();

        return codes.Count > 0 ? codes : null;
    }

    /// <inheritdoc />
    public async Task<CheckoutApiResult> CreateExpressPaymentIntentAsync(
        ExpressPaymentIntentRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var initialBasket = await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken);

        if (initialBasket == null || initialBasket.LineItems.Count == 0)
        {
            return CheckoutApiResult.BadRequest(new ExpressPaymentIntentResponseDto
            {
                Success = false,
                ErrorMessage = "No items in basket."
            });
        }

        return await BasketCheckoutLocks.ExecuteLockedAsync(
            initialBasket.Id,
            () => CreateExpressPaymentIntentLockedAsync(request, initialBasket.Id, cancellationToken),
            cancellationToken);
    }

    private async Task<CheckoutApiResult> CreateExpressPaymentIntentLockedAsync(
        ExpressPaymentIntentRequestDto request,
        Guid lockedBasketId,
        CancellationToken cancellationToken)
    {
        var basket = await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken);
        if (basket == null || basket.LineItems.Count == 0 || basket.Id != lockedBasketId)
        {
            return CheckoutApiResult.BadRequest(new ExpressPaymentIntentResponseDto
            {
                Success = false,
                ErrorMessage = "No items in basket."
            });
        }

        var existingSettledExpress = await invoiceService.GetPaidInvoiceForBasketAsync(basket.Id, cancellationToken);
        if (existingSettledExpress != null && guardService.ValidateInvoicePayable(existingSettledExpress) != null)
        {
            return CheckoutApiResult.BadRequest(new ExpressPaymentIntentResponseDto
            {
                Success = false,
                ErrorMessage = "This order has already been completed."
            });
        }

        var existingUnpaidForBasket = await invoiceService.GetUnpaidInvoiceForBasketAsync(basket.Id, cancellationToken);
        if (existingUnpaidForBasket?.Payments != null &&
            existingUnpaidForBasket.Payments.Any(p =>
                p.PaymentSuccess &&
                p.PaymentType == PaymentType.Payment &&
                p.CaptureStatus != PaymentCaptureStatus.Voided))
        {
            return CheckoutApiResult.BadRequest(new ExpressPaymentIntentResponseDto
            {
                Success = false,
                ErrorMessage = "A payment is already in progress for this order."
            });
        }

        if (request.CustomerData is { } customer)
        {
            return await CreateIntentForOrderAsync(request, customer, basket, cancellationToken);
        }

        if (await checkoutService.BasketHasDigitalProductsAsync(
                new BasketHasDigitalProductsParameters { Basket = basket },
                cancellationToken))
        {
            if (!await guardService.IsAuthenticatedCustomerAsync())
            {
                return CheckoutApiResult.BadRequest(new ExpressPaymentIntentResponseDto
                {
                    Success = false,
                    ErrorMessage = "An account is required to purchase digital products. Please sign in or create an account."
                });
            }
        }

        if (guardService.BasketHasSubscriptionProducts(basket))
        {
            return CheckoutApiResult.BadRequest(new ExpressPaymentIntentResponseDto
            {
                Success = false,
                ErrorMessage = "Express checkout is not available for subscription orders. Please complete checkout with a supported payment method."
            });
        }

        var intentSubError = await guardService.ValidateSubscriptionAndConsentRequirementsAsync(
            basket,
            invoice: null,
            acceptedTerms: request.AcceptedTerms,
            acceptedRecurringBilling: request.AcceptedRecurringBilling,
            requireConsent: true,
            cancellationToken);
        if (intentSubError != null)
        {
            return CheckoutApiResult.BadRequest(new ExpressPaymentIntentResponseDto
            {
                Success = false,
                ErrorMessage = intentSubError
            });
        }

        var provider = await providerManager.GetProviderAsync(
            request.ProviderAlias,
            requireEnabled: true,
            cancellationToken);

        if (provider == null)
        {
            return CheckoutApiResult.BadRequest(new ExpressPaymentIntentResponseDto
            {
                Success = false,
                ErrorMessage = $"Payment provider '{request.ProviderAlias}' is not available."
            });
        }

        var (authorizedMethod, methodAuthError) = guardService.ResolveAuthorizedStorefrontMethod(
            provider,
            request.MethodAlias,
            requireExpress: true);
        if (authorizedMethod == null)
        {
            return CheckoutApiResult.BadRequest(new ExpressPaymentIntentResponseDto
            {
                Success = false,
                ErrorMessage = methodAuthError ?? "Selected express payment method is not available in checkout."
            });
        }

        var displayContext = await storefrontContextService.GetDisplayContextAsync(cancellationToken);
        var countryCode = !string.IsNullOrWhiteSpace(request.CountryCode)
            ? request.CountryCode.Trim().ToUpperInvariant()
            : displayContext.TaxCountryCode;

        var existingSession = await checkoutSessionService.GetSessionAsync(basket.Id, cancellationToken);
        Address shippingAddress;
        if (!string.IsNullOrWhiteSpace(request.CountryCode))
        {
            shippingAddress = addressFactory.CreateCountryOnly(countryCode);
            if (!string.IsNullOrWhiteSpace(request.RegionCode))
            {
                shippingAddress.CountyState = new CountyState { RegionCode = request.RegionCode.Trim() };
            }
            if (!string.IsNullOrWhiteSpace(request.PostalCode))
            {
                shippingAddress.PostalCode = request.PostalCode.Trim();
            }
        }
        else
        {
            shippingAddress = string.IsNullOrEmpty(existingSession.ShippingAddress.CountryCode)
                ? addressFactory.CreateCountryOnly(countryCode)
                : existingSession.ShippingAddress;
        }

        var estimatedShipping = 0m;
        var taxableShipping = 0m;
        List<OrderShipping> orderShipping = [];
        var tempSession = new CheckoutSession
        {
            BasketId = basket.Id,
            ShippingAddress = shippingAddress,
            SelectedShippingOptions = existingSession.SelectedShippingOptions
        };

        var groupingResult = await checkoutService.GetOrderGroupsAsync(
            new GetOrderGroupsParameters
            {
                Basket = basket,
                Session = tempSession
            },
            cancellationToken);
        var hasPhysicalItems = guardService.BasketRequiresShipping(basket);
        if (hasPhysicalItems &&
            (!groupingResult.Success ||
             groupingResult.Groups.Count == 0 ||
             groupingResult.Groups.Any(g => g.AvailableShippingOptions.Count == 0)))
        {
            var errorMessage = groupingResult.Errors.Count > 0
                ? string.Join(" ", groupingResult.Errors)
                : "We cannot ship to your selected address. Please choose a different shipping address.";
            logger.LogWarning(
                "CreateExpressPaymentIntent rejected for basket {BasketId} to {Country}/{Region}: {Error}",
                basket.Id,
                shippingAddress.CountryCode,
                shippingAddress.CountyState?.RegionCode,
                errorMessage);

            return CheckoutApiResult.BadRequest(new ExpressPaymentIntentResponseDto
            {
                Success = false,
                ErrorMessage = errorMessage
            });
        }

        if (groupingResult.Success && groupingResult.Groups.Count > 0)
        {
            Dictionary<Guid, string> shippingSelections;
            var autoSelections = ShippingAutoSelector.SelectOptions(groupingResult.Groups);
            if (!string.IsNullOrWhiteSpace(request.SelectedShippingKey))
            {
                shippingSelections = new Dictionary<Guid, string>();
                foreach (var group in groupingResult.Groups)
                {
                    var matched = group.AvailableShippingOptions.FirstOrDefault(o =>
                        string.Equals(o.SelectionKey, request.SelectedShippingKey, StringComparison.OrdinalIgnoreCase));
                    if (matched != null)
                    {
                        shippingSelections[group.GroupId] = matched.SelectionKey;
                    }
                    else if (existingSession.SelectedShippingOptions.TryGetValue(group.GroupId, out var existingKey) &&
                             group.AvailableShippingOptions.Any(o => string.Equals(o.SelectionKey, existingKey, StringComparison.OrdinalIgnoreCase)))
                    {
                        shippingSelections[group.GroupId] = existingKey;
                    }
                    else if (autoSelections.TryGetValue(group.GroupId, out var autoKey))
                    {
                        shippingSelections[group.GroupId] = autoKey;
                    }
                }
            }
            else
            {
                var allExistingValid = existingSession.SelectedShippingOptions.Count == groupingResult.Groups.Count &&
                    groupingResult.Groups.All(group =>
                        existingSession.SelectedShippingOptions.TryGetValue(group.GroupId, out var existingKey) &&
                        group.AvailableShippingOptions.Any(o => string.Equals(o.SelectionKey, existingKey, StringComparison.OrdinalIgnoreCase)));

                shippingSelections = allExistingValid
                    ? new Dictionary<Guid, string>(existingSession.SelectedShippingOptions)
                    : autoSelections;
            }

            estimatedShipping = ShippingAutoSelector.CalculateCombinedTotal(
                groupingResult.Groups,
                shippingSelections);
            orderShipping = await GetOrderShippingAsync(groupingResult.Groups, shippingSelections, cancellationToken);
            taxableShipping = orderShipping.Where(x => x.IsTaxable).Sum(x => x.Cost);
        }

        var currencyCtx2 = await storefrontContextService.GetCurrencyContextAsync(cancellationToken);
        if (currencyCtx2 != null && !string.IsNullOrWhiteSpace(currencyCtx2.CurrencyCode))
        {
            basket = await checkoutService.EnsureBasketCurrencyAsync(new EnsureBasketCurrencyParameters
            {
                Basket = basket,
                CurrencyCode = currencyCtx2.CurrencyCode,
                CurrencySymbol = currencyCtx2.CurrencySymbol
            }, cancellationToken);
        }

        var resolvedIntentCountry = shippingAddress.CountryCode ?? countryCode;
        if (!string.IsNullOrWhiteSpace(resolvedIntentCountry) &&
            !string.Equals(resolvedIntentCountry, basket.ShippingAddress?.CountryCode, StringComparison.OrdinalIgnoreCase))
        {
            await checkoutService.RefreshBasketMarketPricingAsync(
                basket,
                resolvedIntentCountry,
                currencyCtx2?.CurrencyCode ?? basket.Currency,
                cancellationToken);
        }

        await checkoutService.CalculateBasketAsync(
            new CalculateBasketParameters
            {
                Basket = basket,
                CountryCode = resolvedIntentCountry,
                RegionCode = shippingAddress.CountyState?.RegionCode,
                ShippingAmountOverride = estimatedShipping,
                TaxableShippingAmountOverride = taxableShipping,
                ShippingCharges = ToShippingCharges(orderShipping),
                ClearPaymentMethodSelection = true
            },
            cancellationToken);

        var storeCurrency = await GetEffectiveStoreCurrencyCodeAsync(cancellationToken);
        var presentmentCurrency = !string.IsNullOrWhiteSpace(currencyCtx2?.CurrencyCode)
            ? currencyCtx2.CurrencyCode
            : (!string.IsNullOrWhiteSpace(basket.Currency) ? basket.Currency : storeCurrency);
        decimal? pricingRate = null;

        if (!string.Equals(presentmentCurrency, storeCurrency, StringComparison.OrdinalIgnoreCase))
        {
            var pricingQuote = await exchangeRateCache.GetRateQuoteAsync(
                presentmentCurrency, storeCurrency, cancellationToken);

            if (pricingQuote == null || pricingQuote.Rate <= 0m)
            {
                return CheckoutApiResult.BadRequest(new ExpressPaymentIntentResponseDto
                {
                    Success = false,
                    ErrorMessage = $"No exchange rate available: {presentmentCurrency} → {storeCurrency}"
                });
            }

            pricingRate = pricingQuote.Rate;
        }

        var intentTotals = await CalculateInvoiceParityPresentmentTotalsAsync(
            basket,
            estimatedShipping,
            taxableShipping,
            shippingAddress.CountryCode ?? countryCode,
            shippingAddress.CountyState?.RegionCode,
            presentmentCurrency,
            storeCurrency,
            pricingRate,
            cancellationToken,
            orderShipping);
        var total = intentTotals.Total;

        // Deduct any verified session gift card coverage in presentment currency before creating the express intent
        var intentChargeAmount = await DeductVerifiedGiftCardsAsync(
            basket,
            existingSession,
            total,
            presentmentCurrency,
            cancellationToken);
        if (intentChargeAmount <= 0m && existingSession.AppliedGiftCards.Count > 0)
        {
            return CheckoutApiResult.BadRequest(new ExpressPaymentIntentResponseDto
            {
                Success = false,
                ErrorMessage = "Your order is fully covered by gift cards. Complete the order directly without a payment gateway."
            });
        }

        if (RefuseHigherTotal(request, intentChargeAmount, presentmentCurrency, currencyCtx2?.CurrencySymbol ?? basket.CurrencySymbol) is { } higherTotal)
        {
            return higherTotal;
        }

        var sessionResult = await CreateIntentAsync(
            request, provider, request.MethodAlias, basket.Id, Guid.Empty, intentChargeAmount, presentmentCurrency, cancellationToken);

        if (!sessionResult.Success)
        {
            return CheckoutApiResult.BadRequest(new ExpressPaymentIntentResponseDto
            {
                Success = false,
                ErrorMessage = sessionResult.ErrorMessage ?? "Failed to create payment session."
            });
        }

        await checkoutSessionService.SaveActiveExpressOrderAsync(
            basket.Id,
            sessionResult.SessionId,
            provider.Metadata.Alias,
            cancellationToken);

        return CreateIntentResponse(sessionResult, intentChargeAmount, presentmentCurrency, invoiceId: null);
    }

    /// <inheritdoc />
    public async Task<CheckoutApiResult> CreateWidgetOrderAsync(
        string providerAlias,
        CreateWidgetOrderDto request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var provider = await providerManager.GetProviderAsync(
                providerAlias,
                requireEnabled: true,
                cancellationToken);

            if (provider == null)
            {
                return CheckoutApiResult.Ok(new CreateWidgetOrderResultDto
                {
                    Success = false,
                    ErrorMessage = $"Payment provider '{providerAlias}' is not available."
                });
            }

            var (authorizedWidgetMethod, widgetMethodError) = guardService.ResolveAuthorizedStorefrontMethod(provider, request.MethodAlias);
            if (authorizedWidgetMethod == null)
            {
                return CheckoutApiResult.Ok(new CreateWidgetOrderResultDto
                {
                    Success = false,
                    ErrorMessage = widgetMethodError ?? "Selected payment method is not available in checkout."
                });
            }

            var basket = await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken);

            if (basket == null || basket.LineItems.Count == 0)
            {
                return CheckoutApiResult.Ok(new CreateWidgetOrderResultDto
                {
                    Success = false,
                    ErrorMessage = "No items in basket."
                });
            }

            var result = await BasketCheckoutLocks.ExecuteLockedAsync(
                basket.Id,
                () => CreateWidgetOrderLockedAsync(providerAlias, request, provider, authorizedWidgetMethod, basket, cancellationToken),
                cancellationToken);
            await OrderTotalGuard.RefreshBasketAsync(result, checkoutService, checkoutSessionService, cancellationToken);
            return result;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Widget create-order ({Provider}) failed", providerAlias);

            return CheckoutApiResult.Ok(new CreateWidgetOrderResultDto
            {
                Success = false,
                ErrorMessage = $"An error occurred creating the {providerAlias} order."
            });
        }
    }

    /// <summary>
    /// Saves the basket before a payment. One that was paid meanwhile is gone: the caller then answers with its paid order.
    /// </summary>
    private async Task SaveUnlessPaidAsync(Basket basket, CancellationToken cancellationToken)
    {
        try
        {
            await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket }, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            if (await invoiceService.GetPaidInvoiceForBasketAsync(basket.Id, cancellationToken) == null)
            {
                throw;
            }
        }
    }

    private async Task<CheckoutApiResult> CreateWidgetOrderLockedAsync(
        string providerAlias,
        CreateWidgetOrderDto request,
        RegisteredPaymentProvider provider,
        PaymentMethodDefinition authorizedWidgetMethod,
        Basket basket,
        CancellationToken cancellationToken)
    {

            var isWidgetSubscription = guardService.BasketHasSubscriptionProducts(basket);
            if (isWidgetSubscription)
            {
                if (!guardService.ProviderSupportsSubscriptions(provider) || !authorizedWidgetMethod.SupportsSubscriptions)
                {
                    return CheckoutApiResult.Ok(new CreateWidgetOrderResultDto
                    {
                        Success = false,
                        ErrorMessage = "The selected payment method does not support recurring subscriptions. Please choose a supported payment method."
                    });
                }

                var widgetSubProviderError = await guardService.ValidateSubscriptionProviderForProductsAsync(provider, basket, invoice: null, cancellationToken);
                if (widgetSubProviderError != null)
                {
                    return CheckoutApiResult.Ok(new CreateWidgetOrderResultDto
                    {
                        Success = false,
                        ErrorMessage = widgetSubProviderError
                    });
                }
            }

            var isGuestOnlyWidget = await guardService.IsGuestOnlyCheckoutAsync(basket: basket, cancellationToken: cancellationToken);
            var shouldSavePaymentMethod = !isGuestOnlyWidget
                && (request.SavePaymentMethod || isWidgetSubscription)
                && provider.Metadata.SupportsVaultedPayments
                && provider.Setting?.IsVaultingEnabled == true;

            if (shouldSavePaymentMethod && await memberManager.GetCurrentMemberAsync() == null)
            {
                shouldSavePaymentMethod = false;
            }

            var session = await checkoutSessionService.GetSessionAsync(basket.Id, cancellationToken);

            if (await checkoutService.BasketHasDigitalProductsAsync(
                    new BasketHasDigitalProductsParameters { Basket = basket },
                    cancellationToken))
            {
                if (!await guardService.IsAuthenticatedCustomerAsync())
                {
                    return CheckoutApiResult.Ok(new CreateWidgetOrderResultDto
                    {
                        Success = false,
                        ErrorMessage = "An account is required to purchase digital products. Please sign in or create an account."
                    });
                }
            }

            var createWidgetSubError = await guardService.ValidateSubscriptionAndConsentRequirementsAsync(
                basket,
                invoice: null,
                acceptedTerms: request.AcceptedTerms,
                acceptedRecurringBilling: request.AcceptedRecurringBilling,
                requireConsent: false,
                cancellationToken);
            if (createWidgetSubError != null)
            {
                return CheckoutApiResult.Ok(new CreateWidgetOrderResultDto
                {
                    Success = false,
                    ErrorMessage = createWidgetSubError
                });
            }

            if (string.IsNullOrWhiteSpace(session.BillingAddress.Name) &&
                !string.IsNullOrWhiteSpace(basket.BillingAddress.Name))
            {
                session.BillingAddress = basket.BillingAddress;
                session.ShippingAddress = basket.ShippingAddress;
            }

            var sessionValidation = await guardService.ValidateCheckoutSessionAsync(session, cancellationToken);
            if (!sessionValidation.IsValid)
            {
                return CheckoutApiResult.Ok(new CreateWidgetOrderResultDto
                {
                    Success = false,
                    ErrorMessage = sessionValidation.ErrorMessage ?? "Please complete the checkout information step first."
                });
            }

            if (guardService.BasketRequiresShipping(basket) && session.SelectedShippingOptions.Count == 0)
            {
                return CheckoutApiResult.Ok(new CreateWidgetOrderResultDto
                {
                    Success = false,
                    ErrorMessage = "Please select a shipping method before continuing."
                });
            }

            var widgetCurrencyCtx = await storefrontContextService.GetCurrencyContextAsync(cancellationToken);
            if (widgetCurrencyCtx != null && !string.IsNullOrWhiteSpace(widgetCurrencyCtx.CurrencyCode))
            {
                basket = await checkoutService.EnsureBasketCurrencyAsync(new EnsureBasketCurrencyParameters
                {
                    Basket = basket,
                    CurrencyCode = widgetCurrencyCtx.CurrencyCode,
                    CurrencySymbol = widgetCurrencyCtx.CurrencySymbol
                }, cancellationToken);
            }

            // Ensure server-side payment fee and payment-method discounts reflect the submitted widget provider/method
            var widgetMethodAlias = authorizedWidgetMethod.Alias;
            if (!string.Equals(session.SelectedPaymentProviderAlias, providerAlias, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(session.SelectedPaymentMethodAlias, widgetMethodAlias, StringComparison.OrdinalIgnoreCase))
            {
                session.SelectedPaymentProviderAlias = providerAlias;
                session.SelectedPaymentMethodAlias = widgetMethodAlias;
                await checkoutSessionService.SaveSelectedPaymentMethodAsync(
                    basket.Id,
                    providerAlias,
                    widgetMethodAlias,
                    cancellationToken);

                var widgetShippingOverride = basket.Shipping > 0m || !guardService.BasketRequiresShipping(basket)
                    ? basket.Shipping
                    : (decimal?)null;
                var widgetCalcCountry = session.ShippingAddress.CountryCode ?? basket.ShippingAddress.CountryCode;
                var widgetCalcRegion = session.ShippingAddress.CountyState?.RegionCode ?? basket.ShippingAddress.CountyState?.RegionCode;

                await checkoutService.CalculateBasketAsync(new CalculateBasketParameters
                {
                    Basket = basket,
                    CountryCode = widgetCalcCountry,
                    RegionCode = widgetCalcRegion,
                    ShippingAmountOverride = widgetShippingOverride,
                    SelectedPaymentProviderAlias = providerAlias,
                    SelectedPaymentMethodAlias = widgetMethodAlias
                }, cancellationToken);

                if (checkoutDiscountService != null)
                {
                    await checkoutDiscountService.RefreshPromotionalDiscountsAsync(
                        basket,
                        widgetCalcCountry,
                        cancellationToken);

                    await checkoutService.CalculateBasketAsync(new CalculateBasketParameters
                    {
                        Basket = basket,
                        CountryCode = widgetCalcCountry,
                        RegionCode = widgetCalcRegion,
                        ShippingAmountOverride = widgetShippingOverride,
                        SelectedPaymentProviderAlias = providerAlias,
                        SelectedPaymentMethodAlias = widgetMethodAlias
                    }, cancellationToken);
                }

                basket.DateUpdated = DateTime.UtcNow;
                await SaveUnlessPaidAsync(basket, cancellationToken);
            }

            var existingSettledWidget = await invoiceService.GetPaidInvoiceForBasketAsync(basket.Id, cancellationToken);
            if (existingSettledWidget != null && guardService.ValidateInvoicePayable(existingSettledWidget) != null)
            {
                return CheckoutApiResult.Ok(new CreateWidgetOrderResultDto
                {
                    Success = false,
                    InvoiceId = existingSettledWidget.Id,
                    ErrorMessage = "This order has already been completed."
                });
            }

            if (await QuoteTotalGuard.GetChangeAsync(basket, session, checkoutSessionService, currencyService, cancellationToken) is { } totalChange)
            {
                return CheckoutApiResult.Ok(new CreateWidgetOrderResultDto
                {
                    Success = false,
                    ErrorMessage = totalChange,
                    ErrorMessageKey = QuoteTotalGuard.MessageKey,
                    FormattedTotal = QuoteTotalGuard.FormatTotal(basket, currencyService)
                });
            }

            var existingInvoice = CheckoutInvoicePricingParityHelper.ForThisBuyer(
                await invoiceService.GetUnpaidInvoiceForBasketAsync(basket.Id, cancellationToken), basket, session);
            if (existingInvoice != null &&
                guardService.ValidateInvoicePaymentMethodParity(existingInvoice, providerAlias, widgetMethodAlias) != null)
            {
                existingInvoice = null;
            }
            Invoice invoice;
            if (existingInvoice != null)
            {
                logger.LogInformation(
                    "Widget create-order ({Provider}): Reusing existing unpaid invoice {InvoiceId} for basket {BasketId}",
                    providerAlias,
                    existingInvoice.Id,
                    basket.Id);
                invoice = existingInvoice;
            }
            else
            {
                var createResult = await invoiceService.CreateOrderFromBasketAsync(basket, session, source: null, cancellationToken, suppressNotifications: true);
                if (!createResult.Success || createResult.ResultObject == null)
                {
                    var errorMsg = createResult.Messages.FirstOrDefault()?.Message ?? "Failed to create invoice";
                    logger.LogError("Widget create-order ({Provider}) invoice creation failed for basket {BasketId}: {Error}", providerAlias, basket.Id, errorMsg);
                    return CheckoutApiResult.Ok(new CreateWidgetOrderResultDto { Success = false, ErrorMessage = errorMsg });
                }

                invoice = createResult.ResultObject;
                logger.LogInformation(
                    "Widget create-order ({Provider}): Invoice {InvoiceId} created from basket {BasketId}",
                    providerAlias,
                    invoice.Id,
                    basket.Id);
            }

            await checkoutSessionService.SetInvoiceIdAsync(basket.Id, invoice.Id, cancellationToken);

            if (OrderTotalGuard.GetNewTotal(
                    invoice, basket, request.OrderTotalShown, request.OrderCurrencyShown, currencyService) is { } newTotal)
            {
                return CheckoutApiResult.Ok(new CreateWidgetOrderResultDto
                {
                    Success = false,
                    InvoiceId = invoice.Id,
                    ErrorMessage = QuoteTotalGuard.CreateMessage(newTotal),
                    ErrorMessageKey = QuoteTotalGuard.MessageKey,
                    OrderTotal = invoice.Total,
                    OrderCurrency = invoice.CurrencyCode,
                    FormattedTotal = newTotal
                });
            }

            // Only now is it known whose order it is
            var ownCustomerId = isGuestOnlyWidget
                ? null
                : await SignedInBuyer.FindOwnCustomerIdAsync(memberManager, customerService, invoice, cancellationToken);
            if (ownCustomerId == null && !isWidgetSubscription)
            {
                shouldSavePaymentMethod = false;
            }

            decimal? widgetAmountOverride = null;
            IReadOnlyList<CheckoutGiftCardHelper.GiftCardCoverage> giftCardCoverage = [];
            if (giftCardService != null && session.AppliedGiftCards.Count > 0)
            {
                var authCustomerId = await CheckoutGiftCardHelper.ResolveAuthenticatedCustomerIdAsync(memberManager, customerService, cancellationToken);
                giftCardCoverage = await CheckoutGiftCardHelper.EstimateVerifiedCoverageAsync(
                    giftCardService,
                    invoice,
                    session,
                    authCustomerId,
                    cancellationToken);
                var verifiedCoverage = giftCardCoverage.Sum(c => c.Amount);
                if (verifiedCoverage > 0m)
                {
                    var remainingAfterGc = Math.Max(0m, invoice.Total - verifiedCoverage);
                    if (remainingAfterGc <= 0m)
                    {
                        var isZeroBalanceWidgetSubscription = guardService.InvoiceHasSubscriptionProducts(invoice);
                        if (!isZeroBalanceWidgetSubscription || !shouldSavePaymentMethod)
                        {
                            return CheckoutApiResult.Ok(new CreateWidgetOrderResultDto
                            {
                                Success = false,
                                InvoiceId = invoice.Id,
                                ErrorMessage = "Your order is fully covered by gift cards. Complete the order directly without a payment gateway."
                            });
                        }

                        widgetAmountOverride = 0m;
                    }
                    else
                    {
                        widgetAmountOverride = remainingAfterGc;
                    }
                }
            }

            await CheckoutGiftCardHelper.SaveCoverageAsync(invoiceService, invoice, giftCardCoverage, cancellationToken);

            var effectiveWidgetAmount = widgetAmountOverride ?? invoice.Total;
            if (effectiveWidgetAmount <= 0m && isWidgetSubscription && shouldSavePaymentMethod)
            {
                var zeroTrialConsentError = await guardService.ValidateSubscriptionAndConsentRequirementsAsync(
                    basket,
                    invoice,
                    acceptedTerms: request.AcceptedTerms,
                    acceptedRecurringBilling: request.AcceptedRecurringBilling,
                    requireConsent: true,
                    cancellationToken);
                if (zeroTrialConsentError != null)
                {
                    return CheckoutApiResult.Ok(new CreateWidgetOrderResultDto
                    {
                        Success = false,
                        InvoiceId = invoice.Id,
                        ErrorMessage = zeroTrialConsentError
                    });
                }
            }

            var baseUrl = $"{CurrentHttpContext.Request.Scheme}://{CurrentHttpContext.Request.Host}";
            var defaultReturnPath = StoreRoutingHelper.BuildCheckoutUrl(httpContextAccessor.HttpContext, "return");
            var defaultCancelPath = StoreRoutingHelper.BuildCheckoutUrl(httpContextAccessor.HttpContext, "cancel");
            var methodAlias = request.MethodAlias ?? providerAlias;
            var result = await paymentService.CreatePaymentSessionAsync(
                new CreatePaymentSessionParameters
                {
                    InvoiceId = invoice.Id,
                    ProviderAlias = providerAlias,
                    MethodAlias = methodAlias,
                    ReturnUrl = await ResolveAbsoluteHttpUrlAsync(request.ReturnUrl, $"{baseUrl}{defaultReturnPath}", cancellationToken),
                    CancelUrl = await ResolveAbsoluteHttpUrlAsync(request.CancelUrl, $"{baseUrl}{defaultCancelPath}", cancellationToken),
                    SavePaymentMethod = shouldSavePaymentMethod,
                    SignedInCustomerId = ownCustomerId,
                    CustomerEmail = session.BillingAddress.Email,
                    CustomerName = session.BillingAddress.Name,
                    AmountOverride = widgetAmountOverride
                },
                cancellationToken);

            if (!result.Success)
            {
                logger.LogWarning(
                    "Widget create-order ({Provider}) failed for invoice {InvoiceId}: {Error}",
                    providerAlias,
                    invoice.Id,
                    result.ErrorMessage);

                return CheckoutApiResult.Ok(new CreateWidgetOrderResultDto
                {
                    Success = false,
                    ErrorMessage = result.ErrorMessage ?? $"Failed to create {providerAlias} order."
                });
            }

            // Handle redirect-based $0 trial vault setup (e.g., PayPal Vault Setup Token redirect)
            if (result.IntegrationType == PaymentIntegrationType.Redirect ||
                (result.SdkConfiguration == null && !string.IsNullOrWhiteSpace(result.RedirectUrl)))
            {
                var redirectConsentError = await guardService.ValidateSubscriptionAndConsentRequirementsAsync(
                    basket,
                    invoice,
                    acceptedTerms: request.AcceptedTerms,
                    acceptedRecurringBilling: request.AcceptedRecurringBilling,
                    requireConsent: true,
                    cancellationToken);
                if (redirectConsentError != null)
                {
                    return CheckoutApiResult.Ok(new CreateWidgetOrderResultDto
                    {
                        Success = false,
                        InvoiceId = invoice.Id,
                        ErrorMessage = redirectConsentError
                    });
                }

                logger.LogInformation(
                    "Widget create-order ({Provider}) switched to redirect vault setup for invoice {InvoiceId}",
                    providerAlias,
                    invoice.Id);

                return CheckoutApiResult.Ok(new CreateWidgetOrderResultDto
                {
                    Success = true,
                    OrderId = result.SessionId,
                    InvoiceId = invoice.Id,
                    RedirectUrl = result.RedirectUrl
                });
            }

            if (result.SdkConfiguration == null)
            {
                logger.LogWarning(
                    "Widget create-order ({Provider}) failed for invoice {InvoiceId}: missing SDK configuration",
                    providerAlias,
                    invoice.Id);

                return CheckoutApiResult.Ok(new CreateWidgetOrderResultDto
                {
                    Success = false,
                    ErrorMessage = result.ErrorMessage ?? $"Failed to create {providerAlias} order."
                });
            }

            var orderId = result.SdkConfiguration.TryGetValue("orderId", out var orderIdObj)
                ? orderIdObj?.ToString()
                : result.SessionId;

            if (string.IsNullOrEmpty(orderId))
            {
                return CheckoutApiResult.Ok(new CreateWidgetOrderResultDto
                {
                    Success = false,
                    ErrorMessage = $"Failed to get {providerAlias} order ID."
                });
            }

            logger.LogInformation(
                "Widget order ({Provider}) {OrderId} created for invoice {InvoiceId}",
                providerAlias,
                orderId,
                invoice.Id);

            return CheckoutApiResult.Ok(new CreateWidgetOrderResultDto
            {
                Success = true,
                OrderId = orderId,
                InvoiceId = invoice.Id,
                SdkConfiguration = result.SdkConfiguration
            });
    }

    /// <inheritdoc />
    public async Task<CheckoutApiResult> CaptureWidgetOrderAsync(
        string providerAlias,
        CaptureWidgetOrderDto request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.OrderId))
        {
            return CheckoutApiResult.Ok(new CaptureWidgetOrderResultDto
            {
                Success = false,
                ErrorMessage = "OrderId is required."
            });
        }

        try
        {
            var provider = await providerManager.GetProviderAsync(
                providerAlias,
                requireEnabled: true,
                cancellationToken);

            if (provider == null)
            {
                return CheckoutApiResult.Ok(new CaptureWidgetOrderResultDto
                {
                    Success = false,
                    ErrorMessage = $"Payment provider '{providerAlias}' is not available."
                });
            }

            var (authorizedCaptureMethod, captureMethodError) = guardService.ResolveAuthorizedStorefrontMethod(provider, request.MethodAlias);
            if (authorizedCaptureMethod == null)
            {
                return CheckoutApiResult.Ok(new CaptureWidgetOrderResultDto
                {
                    Success = false,
                    ErrorMessage = captureMethodError ?? "Selected payment method is not available in checkout."
                });
            }

            var currentBasket = await checkoutService.GetBasket(
                new GetBasketParameters(),
                cancellationToken);
            CheckoutSession? currentSession = null;

            var methodAlias = authorizedCaptureMethod.Alias;
            var vaultingEnabled = provider.Metadata.SupportsVaultedPayments
                && provider.Setting?.IsVaultingEnabled == true;
            var isGuestOnlyCapture = await guardService.IsGuestOnlyCheckoutAsync(basket: currentBasket, cancellationToken: cancellationToken);
            var shouldSavePaymentMethod = !isGuestOnlyCapture && request.SavePaymentMethod && vaultingEnabled;

            Guid? customerId = null;
            if (shouldSavePaymentMethod)
            {
                var member = await memberManager.GetCurrentMemberAsync();
                if (member != null)
                {
                    var customer = await customerService.GetByMemberKeyAsync(member.Key, cancellationToken);
                    customerId = customer?.Id;
                }

                if (!customerId.HasValue)
                {
                    shouldSavePaymentMethod = false;
                    logger.LogDebug("SavePaymentMethod requested but customer not found. Skipping vault.");
                }
            }

            var resolvedInvoiceId = request.InvoiceId.HasValue && request.InvoiceId.Value != Guid.Empty
                ? request.InvoiceId.Value
                : (Guid?)null;

            if (!resolvedInvoiceId.HasValue && currentBasket != null)
            {
                currentSession = await checkoutSessionService.GetSessionAsync(currentBasket.Id, cancellationToken);
                if (currentSession.InvoiceId.HasValue && currentSession.InvoiceId.Value != Guid.Empty)
                {
                    resolvedInvoiceId = currentSession.InvoiceId.Value;
                }
            }

            if (!resolvedInvoiceId.HasValue)
            {
                return CheckoutApiResult.Ok(new CaptureWidgetOrderResultDto
                {
                    Success = false,
                    ErrorMessage = "InvoiceId is required."
                });
            }

            var invoice = await invoiceService.GetInvoiceAsync(resolvedInvoiceId.Value, cancellationToken);

            if (invoice == null)
            {
                return CheckoutApiResult.Ok(new CaptureWidgetOrderResultDto
                {
                    Success = false,
                    ErrorMessage = "Invoice not found."
                });
            }

            var capturePayableError = guardService.ValidateInvoicePayable(invoice);
            if (capturePayableError != null)
            {
                logger.LogWarning("CaptureWidgetOrder ({Provider}) blocked for invoice {InvoiceId}: {Reason}", providerAlias, invoice.Id, capturePayableError);
                return CheckoutApiResult.Ok(new CaptureWidgetOrderResultDto
                {
                    Success = false,
                    ErrorMessage = capturePayableError
                });
            }

            var widgetConsentError = await guardService.ValidateSubscriptionAndConsentRequirementsAsync(
                currentBasket,
                invoice,
                request.AcceptedTerms,
                request.AcceptedRecurringBilling,
                requireConsent: true,
                cancellationToken);
            if (widgetConsentError != null)
            {
                return CheckoutApiResult.Ok(new CaptureWidgetOrderResultDto
                {
                    Success = false,
                    ErrorMessage = widgetConsentError
                });
            }

            var ownership = await guardService.ValidateInvoiceCheckoutOwnershipAsync(
                invoice,
                resolvedInvoiceId.Value,
                $"CaptureWidgetOrder:{providerAlias}",
                currentBasket,
                session: currentSession,
                cancellationToken);
            if (!ownership.IsAuthorized)
            {
                return CheckoutApiResult.Ok(new CaptureWidgetOrderResultDto
                {
                    Success = false,
                    ErrorMessage = ownership.ErrorMessage
                });
            }

            var captureMethodParityError = guardService.ValidateInvoicePaymentMethodParity(
                invoice,
                providerAlias,
                methodAlias);
            if (captureMethodParityError != null)
            {
                return CheckoutApiResult.Ok(new CaptureWidgetOrderResultDto
                {
                    Success = false,
                    InvoiceId = invoice.Id,
                    ErrorMessage = captureMethodParityError
                });
            }

            var isCaptureSubscription = guardService.BasketHasSubscriptionProducts(currentBasket) ||
                                        guardService.InvoiceHasSubscriptionProducts(invoice);
            if (isCaptureSubscription)
            {
                if (!guardService.ProviderSupportsSubscriptions(provider) || !authorizedCaptureMethod.SupportsSubscriptions)
                {
                    return CheckoutApiResult.Ok(new CaptureWidgetOrderResultDto
                    {
                        Success = false,
                        InvoiceId = invoice.Id,
                        ErrorMessage = "The selected payment method does not support recurring subscriptions. Please choose a supported payment method."
                    });
                }

                var captureSubProviderError = await guardService.ValidateSubscriptionProviderForProductsAsync(provider, currentBasket, invoice, cancellationToken);
                if (captureSubProviderError != null)
                {
                    return CheckoutApiResult.Ok(new CaptureWidgetOrderResultDto
                    {
                        Success = false,
                        InvoiceId = invoice.Id,
                        ErrorMessage = captureSubProviderError
                    });
                }
            }

            // Auto-enable vaulting when capturing a widget order containing subscription products
            var isKeptForOrder = false;
            if (!shouldSavePaymentMethod &&
                vaultingEnabled &&
                isCaptureSubscription)
            {
                var subMember = await memberManager.GetCurrentMemberAsync();
                if (subMember != null)
                {
                    var subCustomer = await customerService.GetByMemberKeyAsync(subMember.Key, cancellationToken);
                    customerId = subCustomer?.Id;
                    isKeptForOrder = subCustomer == null;
                    shouldSavePaymentMethod = true;
                }
            }

            if (currentSession == null && currentBasket != null)
            {
                currentSession = await checkoutSessionService.GetSessionAsync(currentBasket.Id, cancellationToken);
            }

            var widgetRedeemedGiftCards = new List<CheckoutGiftCardHelper.RedeemedGiftCardEntry>();
            var widgetChargeAmount = invoice.Total;
            if (giftCardService != null && currentSession != null && currentSession.AppliedGiftCards.Count > 0)
            {
                var authCustomerId = customerId ?? await CheckoutGiftCardHelper.ResolveAuthenticatedCustomerIdAsync(memberManager, customerService, cancellationToken);
                var gcOutcome = await CheckoutGiftCardHelper.RedeemSessionGiftCardsForInvoiceAsync(
                    giftCardService,
                    paymentService,
                    invoice,
                    currentSession,
                    widgetRedeemedGiftCards,
                    authCustomerId,
                    cancellationToken).UnlessCancelledAsync(invoiceService, invoice.Id);
                if (!gcOutcome.Success)
                {
                    await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                        giftCardService,
                        paymentService,
                        logger,
                        invoice.Id,
                        widgetRedeemedGiftCards,
                        CancellationToken.None);
                    return CheckoutApiResult.Ok(new CaptureWidgetOrderResultDto
                    {
                        Success = false,
                        InvoiceId = invoice.Id,
                        ErrorMessage = gcOutcome.ErrorMessage ?? "Gift card redemption failed."
                    });
                }

                widgetChargeAmount = gcOutcome.RemainingBalanceDue;
                if (widgetChargeAmount <= 0m)
                {
                    if (isCaptureSubscription)
                    {
                        await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                            giftCardService,
                            paymentService,
                            logger,
                            invoice.Id,
                            widgetRedeemedGiftCards,
                            CancellationToken.None);
                        return CheckoutApiResult.Ok(new CaptureWidgetOrderResultDto
                        {
                            Success = false,
                            InvoiceId = invoice.Id,
                            ErrorMessage = "Subscription orders require a payment method on file for recurring billing."
                        });
                    }

                    await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoice.Id, CancellationToken.None);
                    guardService.SetConfirmationToken(invoice.Id);
                    guardService.ClearBasketCookieAndSession(invoice.BasketId);

                    return CheckoutApiResult.Ok(new CaptureWidgetOrderResultDto
                    {
                        Success = true,
                        InvoiceId = invoice.Id,
                        PaymentId = widgetRedeemedGiftCards.FirstOrDefault()?.PaymentId,
                        TransactionId = $"gc-full-{invoice.Id:N}",
                        RedirectUrl = StoreRoutingHelper.BuildCheckoutUrl(httpContextAccessor.HttpContext, $"confirmation/{invoice.Id}"),
                        HasPostPurchaseOffers = false
                    });
                }
            }

            var processRequest = new ProcessPaymentRequest
            {
                InvoiceId = invoice.Id,
                ProviderAlias = providerAlias,
                MethodAlias = methodAlias,
                SessionId = request.OrderId,
                Amount = widgetChargeAmount,
                CustomerId = OrderPaymentMethod.GetGatewayCustomerId(customerId, invoice.Id, isKeptForOrder),
                CurrencyCode = invoice.CurrencyCode,
                CustomerEmail = invoice.BillingAddress?.Email,
                CustomerName = invoice.BillingAddress?.Name,
                PaymentMethodToken = request.PaymentMethodToken,
                FormData = request.FormData,
                IdempotencyKey = request.IdempotencyKey,
                SavePaymentMethod = shouldSavePaymentMethod,
                SetAsDefaultMethod = request.SetAsDefaultMethod
            };

            var preparedPendingVault = shouldSavePaymentMethod && customerId.HasValue;
            if (preparedPendingVault)
            {
                await guardService.PreparePendingVaultForPostPurchaseAsync(
                    invoice.Id,
                    providerAlias,
                    cancellationToken);
            }

            var primaryWidgetPaymentCommitted = false;
            try
            {
            var result = await paymentService.ProcessPaymentAsync(processRequest, cancellationToken);

            if (!result.Success || result.ResultObject == null)
            {
                var actionRequired = result.ResultObject?.PaymentResult?.ActionRequired;
                if (result.ResultObject?.PaymentResult?.Status == PaymentResultStatus.RequiresAction && actionRequired != null)
                {
                    var actionUrl = actionRequired.RedirectUrl ?? actionRequired.ChallengeUrl;
                    if (string.IsNullOrWhiteSpace(actionUrl) && giftCardService != null && widgetRedeemedGiftCards.Count > 0)
                    {
                        await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                            giftCardService,
                            paymentService,
                            logger,
                            invoice.Id,
                            widgetRedeemedGiftCards,
                            CancellationToken.None);
                    }

                    return CheckoutApiResult.Ok(new CaptureWidgetOrderResultDto
                    {
                        Success = false,
                        InvoiceId = invoice.Id,
                        RequiresAction = true,
                        ActionUrl = actionUrl,
                        Status = "requires_action",
                        ErrorMessage = result.ResultObject.PaymentResult.ErrorMessage ?? "Additional authentication is required."
                    });
                }

                // Another payment for this order is not finished. Its gift cards stay with it.
                if (UnconfirmedPaymentResults.WasNotSent(result.ResultObject))
                {
                    return CheckoutApiResult.Ok(new CaptureWidgetOrderResultDto
                    {
                        Success = false,
                        InvoiceId = invoice.Id,
                        Status = UnconfirmedPaymentResults.NotChargedStatus,
                        ErrorMessage = result.ResultObject!.PaymentResult!.ErrorMessage
                    });
                }

                if (UnconfirmedPaymentResults.IsUnconfirmed(result.ResultObject))
                {
                    return CheckoutApiResult.Ok(new CaptureWidgetOrderResultDto
                    {
                        Success = false,
                        InvoiceId = invoice.Id,
                        Status = UnconfirmedPaymentResults.Status,
                        ErrorMessage = UnconfirmedPaymentResults.Message
                    });
                }

                if (giftCardService != null && widgetRedeemedGiftCards.Count > 0)
                {
                    await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                        giftCardService,
                        paymentService,
                        logger,
                        invoice.Id,
                        widgetRedeemedGiftCards,
                        CancellationToken.None);
                }

                var errorMessage = result.Messages
                    .Where(m => m.ResultMessageType == Core.Shared.Models.Enums.ResultMessageType.Error)
                    .Select(m => m.Message)
                    .FirstOrDefault() ?? "Payment capture failed.";

                logger.LogWarning(
                    "Widget capture ({Provider}) failed for order {OrderId}, invoice {InvoiceId}: {Error}",
                    providerAlias,
                    request.OrderId,
                    invoice.Id,
                    errorMessage);

                return CheckoutApiResult.Ok(new CaptureWidgetOrderResultDto
                {
                    Success = false,
                    Status = "failed",
                    ErrorMessage = errorMessage
                });
            }

            var payment = result.ResultObject;
            var postWidgetCt = CancellationToken.None;

            // Async widget providers (e.g., Shop Pay PROCESSING receipt) return Pending while the provider
            // finalizes settlement and delivers the authoritative webhook (orders/paid).
            // Do NOT fail or reverse redeemed gift cards; route to /checkout/return to await settlement.
            if (payment.PaymentResult?.Status == PaymentResultStatus.Pending)
            {
                primaryWidgetPaymentCommitted = true;
                var pendingReturnUrl = StoreRoutingHelper.BuildCheckoutUrl(
                    httpContextAccessor.HttpContext,
                    $"return?invoiceId={invoice.Id}&provider={Uri.EscapeDataString(providerAlias)}&transactionId={Uri.EscapeDataString(payment.PaymentResult.TransactionId ?? request.OrderId)}");

                logger.LogInformation(
                    "Widget order ({Provider}) {OrderId} accepted asynchronously (Pending) for invoice {InvoiceId}, TransactionId: {TransactionId}",
                    providerAlias,
                    request.OrderId,
                    invoice.Id,
                    payment.PaymentResult.TransactionId);

                return CheckoutApiResult.Ok(new CaptureWidgetOrderResultDto
                {
                    Success = true,
                    IsPending = true,
                    Status = "pending",
                    InvoiceId = invoice.Id,
                    TransactionId = payment.PaymentResult.TransactionId ?? request.OrderId,
                    RedirectUrl = pendingReturnUrl
                });
            }

            var (isWidgetCovered, postCaptureStatus) = await IsExpressInvoiceCoveredAsync(
                invoice,
                widgetChargeAmount,
                payment,
                postWidgetCt);
            if (!isWidgetCovered)
            {
                if (giftCardService != null && widgetRedeemedGiftCards.Count > 0)
                {
                    await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                        giftCardService,
                        paymentService,
                        logger,
                        invoice.Id,
                        widgetRedeemedGiftCards,
                        CancellationToken.None);
                }

                logger.LogWarning(
                    "Widget capture ({Provider}) for invoice {InvoiceId} did not settle full invoice total (Status={Status}, Captured={Amount}, InvoiceTotal={InvoiceTotal}).",
                    providerAlias,
                    invoice.Id,
                    postCaptureStatus,
                    payment.Amount,
                    invoice.Total);

                return CheckoutApiResult.Ok(new CaptureWidgetOrderResultDto
                {
                    Success = false,
                    InvoiceId = invoice.Id,
                    ErrorMessage = "Captured payment amount did not match the order total. Please contact support."
                });
            }

            primaryWidgetPaymentCommitted = true;

            logger.LogInformation(
                "Widget order ({Provider}) {OrderId} captured for invoice {InvoiceId}, PaymentId: {PaymentId}, TransactionId: {TransactionId}",
                providerAlias,
                request.OrderId,
                invoice.Id,
                payment.Id,
                payment.TransactionId);

            await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoice.Id, postWidgetCt);

            var paymentMethodSaved = false;
            Guid? savedPaymentMethodId = null;
            if (shouldSavePaymentMethod
                && customerId.HasValue
                && payment.PaymentResult?.VaultedMethodDetails is { Success: true } vaultDetails)
            {
                try
                {
                    var saveResult = await savedPaymentMethodService.SaveFromCheckoutAsync(
                        new SavePaymentMethodFromCheckoutParameters
                        {
                            CustomerId = customerId.Value,
                            ProviderAlias = providerAlias,
                            ProviderMethodId = vaultDetails.ProviderMethodId!,
                            ProviderCustomerId = vaultDetails.ProviderCustomerId,
                            MethodType = vaultDetails.MethodType,
                            CardBrand = vaultDetails.CardBrand,
                            Last4 = vaultDetails.Last4,
                            ExpiryMonth = vaultDetails.ExpiryMonth,
                            ExpiryYear = vaultDetails.ExpiryYear,
                            BillingName = invoice.BillingAddress?.Name,
                            BillingEmail = invoice.BillingAddress?.Email,
                            SetAsDefault = request.SetAsDefaultMethod,
                            IpAddress = CurrentHttpContext.Connection.RemoteIpAddress?.ToString(),
                            ExtendedData = vaultDetails.ExtendedData
                        },
                        postWidgetCt);

                    if (saveResult.Success)
                    {
                        paymentMethodSaved = true;
                        savedPaymentMethodId = saveResult.ResultObject?.Id;
                        logger.LogInformation(
                            "Payment method saved for customer {CustomerId} with provider {Provider}",
                            customerId.Value,
                            providerAlias);

                        if (isCaptureSubscription && savedPaymentMethodId.HasValue && subscriptionService != null)
                        {
                            try
                            {
                                await subscriptionService.LinkSavedPaymentMethodForInvoiceAsync(
                                    invoice.Id,
                                    savedPaymentMethodId.Value,
                                    vaultDetails.ProviderCustomerId,
                                    postWidgetCt);
                            }
                            catch (Exception linkEx)
                            {
                                logger.LogWarning(
                                    linkEx,
                                    "Failed to backfill SavedPaymentMethodId {SavedPaymentMethodId} onto subscriptions for widget invoice {InvoiceId}.",
                                    savedPaymentMethodId.Value,
                                    invoice.Id);
                            }
                        }
                    }
                    else
                    {
                        logger.LogWarning(
                            "Failed to save payment method after checkout for customer {CustomerId}: {Error}",
                            customerId.Value,
                            saveResult.Messages.FirstOrDefault()?.Message);
                    }
                }
                catch (Exception vaultEx)
                {
                    logger.LogWarning(
                        vaultEx,
                        "Exception saving payment method after widget capture for customer {CustomerId}. Payment remains committed.",
                        customerId.Value);
                }
            }
            else if (shouldSavePaymentMethod && !isKeptForOrder)
            {
                logger.LogDebug(
                    "SavePaymentMethod requested for provider {Provider}, but no vault details were returned.",
                    providerAlias);
            }

            guardService.SetConfirmationToken(invoice.Id);
            guardService.ClearBasketCookieAndSession(invoice.BasketId);

            string redirectUrl;
            if (preparedPendingVault && !savedPaymentMethodId.HasValue)
            {
                await guardService.ClearPendingVaultForPostPurchaseAsync(
                    invoice.Id,
                    releaseProvisionalHold: true,
                    CancellationToken.None);
                preparedPendingVault = false;
                redirectUrl = StoreRoutingHelper.BuildCheckoutUrl(httpContextAccessor.HttpContext, $"confirmation/{invoice.Id}");
            }
            else
            {
                try
                {
                    redirectUrl = await guardService.ResolvePostPurchaseRedirectAsync(
                        invoice.Id,
                        providerAlias,
                        savedPaymentMethodId,
                        postWidgetCt);
                }
                catch (Exception ppEx)
                {
                    logger.LogWarning(ppEx, "Failed to resolve post-purchase redirect after widget capture for invoice {InvoiceId}. Falling back to confirmation.", invoice.Id);
                    redirectUrl = StoreRoutingHelper.BuildCheckoutUrl(httpContextAccessor.HttpContext, $"confirmation/{invoice.Id}");
                }
            }

            return CheckoutApiResult.Ok(new CaptureWidgetOrderResultDto
            {
                Success = true,
                InvoiceId = invoice.Id,
                PaymentId = payment.Id,
                TransactionId = payment.TransactionId,
                RedirectUrl = redirectUrl,
                HasPostPurchaseOffers = IsPostPurchaseRedirect(redirectUrl),
                PaymentMethodSaved = paymentMethodSaved
            });
            }
            catch
            {
                if (!primaryWidgetPaymentCommitted && giftCardService != null && widgetRedeemedGiftCards.Count > 0)
                {
                    await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                        giftCardService,
                        paymentService,
                        logger,
                        invoice.Id,
                        widgetRedeemedGiftCards,
                        CancellationToken.None);
                }

                throw;
            }
            finally
            {
                if (preparedPendingVault)
                {
                    await guardService.ClearPendingVaultForPostPurchaseAsync(
                        invoice.Id,
                        releaseProvisionalHold: true,
                        CancellationToken.None);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Widget capture-order ({Provider}) failed for order {OrderId}", providerAlias, request.OrderId);

            return CheckoutApiResult.Ok(new CaptureWidgetOrderResultDto
            {
                Success = false,
                ErrorMessage = $"An error occurred capturing the {providerAlias} order."
            });
        }
    }

    /// <inheritdoc />
    public async Task<CheckoutApiResult> ValidateWorldPayApplePayMerchantAsync(
        ApplePayValidationRequestDto request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.ValidationUrl))
        {
            return CheckoutApiResult.BadRequest(new { success = false, error = "ValidationUrl is required." });
        }

        if (!Uri.TryCreate(request.ValidationUrl, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !IsAllowedApplePayValidationHost(uri.Host))
        {
            logger.LogWarning("Apple Pay validation rejected: invalid URL {Url}", request.ValidationUrl);
            return CheckoutApiResult.BadRequest(new { success = false, error = "Invalid validation URL." });
        }

        var provider = await providerManager.GetProviderAsync("worldpay", requireEnabled: true, cancellationToken);
        if (provider == null)
        {
            return CheckoutApiResult.BadRequest(new { success = false, error = "WorldPay provider is not available." });
        }

        if (provider.Provider is not global::Merchello.Core.Payments.Providers.WorldPay.WorldPayPaymentProvider worldPayProvider)
        {
            return CheckoutApiResult.BadRequest(new { success = false, error = "Invalid provider type." });
        }

        var displayName = request.DisplayName;
        if (string.IsNullOrWhiteSpace(displayName))
        {
            var runtimeSettings = storeSettingsService != null
                ? await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)
                : null;
            displayName = runtimeSettings?.Merchello.Store.Name
                ?? settings.Value.Store.Name
                ?? "Store";
        }

        var merchantSession = await worldPayProvider.ValidateApplePayMerchantAsync(
            request.ValidationUrl,
            displayName,
            cancellationToken);

        if (merchantSession == null)
        {
            logger.LogWarning("Apple Pay merchant validation failed for URL: {Url}", request.ValidationUrl);
            return CheckoutApiResult.BadRequest(new { success = false, error = "Merchant validation failed." });
        }

        return CheckoutApiResult.Ok(merchantSession);
    }

    /// <inheritdoc />
    public async Task<CheckoutApiResult> PatchPayPalExpressOrderAsync(
        PatchPayPalExpressOrderDto request,
        CancellationToken cancellationToken = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.OrderId))
        {
            return CheckoutApiResult.BadRequest(new ExpressQuoteResponseDto
            {
                Success = false,
                IsShippable = false,
                ErrorCode = "INVALID_ORDER_ID",
                ErrorMessage = "OrderId is required."
            });
        }

        var trimmedOrderId = request.OrderId.Trim();
        if (!PayPalOrderIdRegex.IsMatch(trimmedOrderId))
        {
            return CheckoutApiResult.BadRequest(new ExpressQuoteResponseDto
            {
                Success = false,
                IsShippable = false,
                ErrorCode = "INVALID_ORDER_ID",
                ErrorMessage = "OrderId format is invalid."
            });
        }

        if (string.IsNullOrWhiteSpace(request.CountryCode))
        {
            return CheckoutApiResult.BadRequest(new ExpressQuoteResponseDto
            {
                Success = false,
                IsShippable = false,
                ErrorCode = "INVALID_SHIPPING_ADDRESS",
                ErrorMessage = "CountryCode is required."
            });
        }

        // Enforce strict session binding so a caller can only patch the PayPal Express order created in their own session
        var currentBasket = await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken);
        if (currentBasket == null || currentBasket.LineItems.Count == 0)
        {
            return CheckoutApiResult.Forbidden(new ExpressQuoteResponseDto
            {
                Success = false,
                IsShippable = false,
                ErrorCode = "UNAUTHORIZED_ORDER_ID",
                ErrorMessage = "Order is not bound to the current checkout session."
            });
        }

        var currentSession = await checkoutSessionService.GetSessionAsync(currentBasket.Id, cancellationToken);
        if (currentSession == null ||
            !string.Equals(currentSession.ActiveExpressOrderProvider, "paypal", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(currentSession.ActiveExpressOrderId) ||
            !FixedTimeEqualsExact(currentSession.ActiveExpressOrderId.Trim(), trimmedOrderId))
        {
            logger.LogWarning(
                "Rejected PayPal express order patch for order {OrderId} on basket {BasketId}: session is bound to provider '{BoundProvider}' and order '{BoundOrderId}'.",
                trimmedOrderId,
                currentBasket.Id,
                currentSession?.ActiveExpressOrderProvider ?? "none",
                currentSession?.ActiveExpressOrderId ?? "none");
            return CheckoutApiResult.Forbidden(new ExpressQuoteResponseDto
            {
                Success = false,
                IsShippable = false,
                ErrorCode = "UNAUTHORIZED_ORDER_ID",
                ErrorMessage = "Order is not bound to the current checkout session."
            });
        }

        // Always recalculate shipping, tax, and totals server-side so the client never dictates prices
        var (quoteResult, netShippingExTax, payPalDiscountTotal) = await QuoteExpressCheckoutInternalAsync(
            new ExpressQuoteRequestDto
            {
                CountryCode = request.CountryCode,
                RegionCode = request.RegionCode,
                PostalCode = request.PostalCode,
                TownCity = request.TownCity,
                SelectedSelectionKey = request.SelectedSelectionKey,
                SelectedShippingOptions = request.SelectedShippingOptions,
                ProviderAlias = "paypal"
            },
            cancellationToken);

        if (quoteResult.StatusCode >= 400 ||
            quoteResult.Payload is not ExpressQuoteResponseDto quote ||
            !quote.Success ||
            !quote.IsShippable)
        {
            return quoteResult;
        }

        var provider = await providerManager.GetProviderAsync("paypal", requireEnabled: true, cancellationToken);
        if (provider?.Provider is not global::Merchello.Core.Payments.Providers.PayPal.PayPalPaymentProvider payPalProvider)
        {
            return CheckoutApiResult.BadRequest(new ExpressQuoteResponseDto
            {
                Success = false,
                IsShippable = false,
                CurrencyCode = quote.CurrencyCode,
                DecimalPlaces = quote.DecimalPlaces,
                ErrorCode = "PROVIDER_UNAVAILABLE",
                ErrorMessage = "PayPal provider is not available."
            });
        }

        var (patched, patchError) = await payPalProvider.PatchExpressOrderAsync(
            trimmedOrderId,
            quote.Total,
            quote.CurrencyCode,
            netShippingExTax,
            quote.Tax,
            quote.ShippingOptions,
            payPalDiscountTotal > 0m ? payPalDiscountTotal : null,
            cancellationToken);

        if (!patched)
        {
            return CheckoutApiResult.BadRequest(new ExpressQuoteResponseDto
            {
                Success = false,
                IsShippable = quote.IsShippable,
                CurrencyCode = quote.CurrencyCode,
                DecimalPlaces = quote.DecimalPlaces,
                ErrorCode = "PATCH_FAILED",
                ErrorMessage = patchError ?? "Unable to update PayPal order for this shipping destination."
            });
        }

        return CheckoutApiResult.Ok(quote);
    }

    private static bool FixedTimeEqualsExact(string expected, string actual)
    {
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var actualBytes = Encoding.UTF8.GetBytes(actual);
        return expectedBytes.Length == actualBytes.Length &&
               CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }

    private static bool IsAllowedApplePayValidationHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        // Official Apple Pay Web merchant validation domains (https://developer.apple.com/documentation/apple_pay_on_the_web/setting_up_your_server)
        return host.Equals("apple-pay-gateway.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("cn-apple-pay-gateway.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("apple-pay-gateway-nc-pod1.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("apple-pay-gateway-nc-pod2.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("apple-pay-gateway-nc-pod3.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("apple-pay-gateway-nc-pod4.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("apple-pay-gateway-nc-pod5.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("apple-pay-gateway-pr-pod1.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("apple-pay-gateway-pr-pod2.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("apple-pay-gateway-pr-pod3.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("apple-pay-gateway-pr-pod4.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("apple-pay-gateway-pr-pod5.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("cn-apple-pay-gateway-sh-pod1.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("cn-apple-pay-gateway-sh-pod2.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("cn-apple-pay-gateway-sh-pod3.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("cn-apple-pay-gateway-tj-pod1.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("cn-apple-pay-gateway-tj-pod2.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("cn-apple-pay-gateway-tj-pod3.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("apple-pay-gateway-cert.apple.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("cn-apple-pay-gateway-cert.apple.com", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string> GetEffectiveStoreCurrencyCodeAsync(CancellationToken cancellationToken)
    {
        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(runtime?.Merchello?.StoreCurrencyCode))
            {
                return runtime.Merchello.StoreCurrencyCode;
            }
        }

        return settings.Value.StoreCurrencyCode;
    }

    private async Task<string> GetEffectiveExpressCheckoutLayoutAsync(CancellationToken cancellationToken)
    {
        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
            if (runtime?.Checkout != null && Enum.IsDefined(runtime.Checkout.ExpressCheckoutLayout))
            {
                return runtime.Checkout.ExpressCheckoutLayout.ToString();
            }
        }

        return nameof(ExpressCheckoutLayout.Auto);
    }

    private async Task<(decimal Total, decimal SubTotal, decimal Shipping, decimal Tax, string Currency, int DecimalPlaces)>
        GetPresentmentAmountsAsync(
            Basket basket,
            CancellationToken cancellationToken,
            string? fallbackShippingCountryCode = null,
            string? fallbackShippingRegionCode = null,
            IReadOnlyList<OrderShipping>? orderShipping = null)
    {
        var currencyCtx = await storefrontContextService.GetCurrencyContextAsync(cancellationToken);
        var presentmentCurrency = currencyCtx.CurrencyCode;
        var storeCurrency = await GetEffectiveStoreCurrencyCodeAsync(cancellationToken);

        decimal? pricingRate = null;
        if (!string.Equals(presentmentCurrency, storeCurrency, StringComparison.OrdinalIgnoreCase))
        {
            var pricingQuote = await exchangeRateCache.GetRateQuoteAsync(
                presentmentCurrency, storeCurrency, cancellationToken);

            if (pricingQuote == null || pricingQuote.Rate <= 0m)
            {
                throw new InvalidOperationException(
                    $"No exchange rate available for express checkout: {presentmentCurrency} → {storeCurrency}");
            }

            pricingRate = pricingQuote.Rate;
        }

        var (rawShippingStore, taxableShippingStore) = GetStoreShipping(basket);
        var shippingCountryCode = !string.IsNullOrWhiteSpace(basket.ShippingAddress?.CountryCode)
            ? basket.ShippingAddress.CountryCode
            : fallbackShippingCountryCode;
        var shippingRegionCode = !string.IsNullOrWhiteSpace(basket.ShippingAddress?.CountyState?.RegionCode)
            ? basket.ShippingAddress.CountyState.RegionCode
            : fallbackShippingRegionCode;

        var parityTotals = await CalculateInvoiceParityPresentmentTotalsAsync(
            basket,
            rawShippingStore,
            taxableShippingStore,
            shippingCountryCode,
            shippingRegionCode,
            presentmentCurrency,
            storeCurrency,
            pricingRate,
            cancellationToken,
            orderShipping);

        return (parityTotals.Total, parityTotals.SubTotal, parityTotals.Shipping, parityTotals.Tax, presentmentCurrency, currencyCtx.DecimalPlaces);
    }

    private static (decimal Shipping, decimal TaxableShipping) GetStoreShipping(Basket basket)
    {
        var protectedData = basket.GetProtectedExtendedData();
        var shipping = protectedData.TryGetValue(Constants.ExtendedDataKeys.RawQuotedShippingAmount, out var rawShipStr) &&
                       decimal.TryParse(rawShipStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedRawShip)
            ? Math.Max(0m, parsedRawShip)
            : basket.Shipping;
        var taxableShipping = protectedData.TryGetValue(Constants.ExtendedDataKeys.RawQuotedTaxableShippingAmount, out var rawTaxShipStr) &&
                              decimal.TryParse(rawTaxShipStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedRawTaxShip)
            ? Math.Clamp(parsedRawTaxShip, 0m, shipping)
            : Math.Clamp(basket.TaxableShipping ?? shipping, 0m, shipping);
        return (shipping, taxableShipping);
    }

    private Basket CloneForWallet(Basket source)
    {
        var basket = basketFactory.CloneForQuote(source, lineItemFactory);
        basket.PricesIncludeTax = source.PricesIncludeTax;
        basket.MarketId = source.MarketId;
        basket.Culture = source.Culture;
        basket.StoreId = source.StoreId;
        basket.ProtectedExtendedDataJson = source.ProtectedExtendedDataJson;
        basket.PaymentFee = null;
        return basket;
    }

    /// <summary>
    /// The fee of the payment method that is chosen on the page is not charged when the shopper pays with a wallet.
    /// </summary>
    private async Task<Basket> WithoutPaymentFeeAsync(Basket source, CancellationToken cancellationToken)
    {
        if (source.PaymentFee is not > 0m)
        {
            return source;
        }

        var basket = CloneForWallet(source);
        basket.BillingAddress = source.BillingAddress;
        basket.ShippingAddress = source.ShippingAddress;
        var (shipping, taxableShipping) = GetStoreShipping(source);
        await checkoutService.CalculateBasketAsync(
            new CalculateBasketParameters
            {
                Basket = basket,
                CountryCode = source.ShippingAddress?.CountryCode,
                RegionCode = source.ShippingAddress?.CountyState?.RegionCode,
                ShippingAmountOverride = shipping,
                TaxableShippingAmountOverride = taxableShipping,
                ClearPaymentMethodSelection = true
            },
            cancellationToken);
        return basket;
    }

    private async Task<decimal> CalculateTaxableShippingStoreTotalAsync(
        IReadOnlyCollection<Core.Checkout.Strategies.Models.OrderGroup> groups,
        IReadOnlyDictionary<Guid, string> shippingSelections,
        CancellationToken cancellationToken) =>
        (await GetOrderShippingAsync(groups, shippingSelections, cancellationToken)).Where(x => x.IsTaxable).Sum(x => x.Cost);

    /// <summary>
    /// The delivery of one order, in the store currency.
    /// </summary>
    private readonly record struct OrderShipping(decimal Cost, bool IsTaxable);

    private static List<ShippingCharge> ToShippingCharges(IEnumerable<OrderShipping> shipping) =>
        shipping.Select(x => new ShippingCharge(x.Cost, RatesIncludeTax: !x.IsTaxable)).ToList();

    /// <summary>
    /// The deliveries of a basket, when they are converted one by one for its orders. Null when that makes no difference.
    /// </summary>
    private async Task<List<OrderShipping>?> GetForeignOrderShippingAsync(Basket basket, CheckoutSession? session, CancellationToken cancellationToken)
    {
        if (session is not { SelectedShippingOptions.Count: > 1 } ||
            string.Equals(
                (await storefrontContextService.GetCurrencyContextAsync(cancellationToken)).CurrencyCode,
                await GetEffectiveStoreCurrencyCodeAsync(cancellationToken),
                StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var grouping = await checkoutService.GetOrderGroupsAsync(new GetOrderGroupsParameters { Basket = basket, Session = session }, cancellationToken);
        return grouping.Success ? await GetOrderShippingAsync(grouping.Groups, session.SelectedShippingOptions, cancellationToken) : null;
    }

    private async Task<List<OrderShipping>> GetOrderShippingAsync(
        IReadOnlyCollection<Core.Checkout.Strategies.Models.OrderGroup> groups,
        IReadOnlyDictionary<Guid, string> shippingSelections,
        CancellationToken cancellationToken)
    {
        var providerRatesIncludeTaxCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        List<OrderShipping> shipping = [];

        foreach (var group in groups)
        {
            if (!shippingSelections.TryGetValue(group.GroupId, out var selectionKey))
            {
                continue;
            }

            var selected = group.AvailableShippingOptions.FirstOrDefault(o =>
                string.Equals(o.SelectionKey, selectionKey, StringComparison.OrdinalIgnoreCase));
            if (selected == null || selected.Cost <= 0m)
            {
                continue;
            }

            shipping.Add(new OrderShipping(
                selected.Cost,
                IsTaxable: !await basketCalculationService.DoesShippingProviderIncludeTaxAsync(
                    selected.ProviderKey,
                    providerRatesIncludeTaxCache,
                    cancellationToken)));
        }

        return shipping;
    }

    /// <summary>
    /// Computes presentment-currency totals using the exact per-line-item conversion, pricing flags,
    /// tax exemption, gross VAT handling, and rounding mode that InvoiceService.CreateOrderFromBasketAsync uses,
    /// preventing multi-currency drift between express quotes, PaymentIntents, and finalized invoices.
    /// </summary>
    private async Task<ExpressPresentmentTotals>
        CalculateInvoiceParityPresentmentTotalsAsync(
            Basket basket,
            decimal shippingStore,
            decimal taxableShippingStore,
            string? shippingCountryCode,
            string? shippingRegionCode,
            string presentmentCurrency,
            string storeCurrency,
            decimal? pricingRate,
            CancellationToken cancellationToken,
            IReadOnlyList<OrderShipping>? orderShipping = null)
    {
        if (QuotedBasket.GetTerms(basket) is { Payable: { } payable } quote &&
            string.Equals(quote.CurrencyCode, presentmentCurrency, StringComparison.OrdinalIgnoreCase))
        {
            // Every caller has just calculated the basket, a quote to the penny as its invoice
            return new ExpressPresentmentTotals(
                payable.SubTotal,
                payable.Discount,
                payable.Shipping,
                quote.ShippingPricesIncludeTax && payable.ShippingTaxRate is > 0m and var rate
                    ? currencyService.Round(payable.Shipping / (1m + (rate / 100m)), presentmentCurrency)
                    : payable.Shipping,
                ShippingDiscount: 0m,
                payable.Tax,
                payable.Total);
        }

        if (QuotedBasket.GetShippingAmount(basket) is { } quotedShipping)
        {
            shippingStore = quotedShipping;
            taxableShippingStore = quotedShipping;
            orderShipping = null;
        }

        // The basket was just calculated in the shopper's currency too, with the answer of the tax provider
        if (pricingRate is > 0m && GetStoreShipping(basket).Shipping == shippingStore &&
            OrderCurrencyTotals.InOrderCurrency(basket, presentmentCurrency, pricingRate.Value, currencyService) is { } calculated)
        {
            basket = calculated;
            storeCurrency = presentmentCurrency;
        }

        if (string.Equals(presentmentCurrency, storeCurrency, StringComparison.OrdinalIgnoreCase) ||
            pricingRate is null or <= 0m)
        {
            var rawShippingDiscount = basket.LineItems
                .Where(li => li.LineItemType == LineItemType.Discount && li.IsShippingDiscount())
                .Sum(li => Math.Abs(li.Amount));
            var sameCurrencyShippingDiscount = basket.Shipping > 0m && rawShippingDiscount > 0m
                ? currencyService.Round(Math.Min(rawShippingDiscount, basket.Shipping), presentmentCurrency)
                : 0m;
            var sameCurrencyNetShipping = sameCurrencyShippingDiscount > 0m
                ? Math.Max(0m, currencyService.Round(basket.Shipping - sameCurrencyShippingDiscount, presentmentCurrency))
                : basket.Shipping;
            var sameCurrencyNetShippingExTax = sameCurrencyNetShipping;

            var sameCurrencySettings = (storeSettingsService != null
                ? (await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken))?.Merchello
                : null) ?? settings.Value;
            var sameCurrencyShippingPricesIncludeTax =
                InvoiceTaxShippingHelper.ResolveBasketShippingPricesIncludeTax(basket, sameCurrencySettings);
            if (sameCurrencyShippingPricesIncludeTax &&
                !basket.IsTaxExempt &&
                sameCurrencyNetShipping > 0m)
            {
                decimal? shipRate = basket.EffectiveShippingTaxRate;
                if ((!shipRate.HasValue || shipRate.Value <= 0m) &&
                    taxProviderManager != null &&
                    !string.IsNullOrWhiteSpace(shippingCountryCode))
                {
                    var shipTaxCfg = await taxProviderManager.GetShippingTaxConfigurationAsync(
                        shippingCountryCode,
                        shippingRegionCode,
                        cancellationToken);
                    if (shipTaxCfg is { Mode: ShippingTaxMode.FixedRate, Rate: > 0m })
                    {
                        shipRate = shipTaxCfg.Rate;
                    }
                }

                if (shipRate is > 0m)
                {
                    sameCurrencyNetShippingExTax = currencyService.Round(
                        sameCurrencyNetShipping / (1m + (shipRate.Value / 100m)),
                        presentmentCurrency);
                }
            }

            return new ExpressPresentmentTotals(
                basket.SubTotal,
                basket.Discount,
                basket.Shipping,
                sameCurrencyNetShippingExTax,
                sameCurrencyShippingDiscount,
                basket.Tax,
                basket.Total);
        }

        if (lineItemService == null)
        {
            var fallbackSubTotal = currencyService.ConvertToPresentmentCurrency(basket.SubTotal, pricingRate.Value, presentmentCurrency);
            var fallbackDiscount = currencyService.ConvertToPresentmentCurrency(basket.Discount, pricingRate.Value, presentmentCurrency);
            var fallbackShipping = currencyService.ConvertToPresentmentCurrency(basket.Shipping, pricingRate.Value, presentmentCurrency);
            var fallbackTax = currencyService.ConvertToPresentmentCurrency(basket.Tax, pricingRate.Value, presentmentCurrency);
            var fallbackTotal = currencyService.Round(
                Math.Max(0m, fallbackSubTotal - fallbackDiscount) + fallbackShipping + fallbackTax,
                presentmentCurrency);
            return new ExpressPresentmentTotals(
                fallbackSubTotal,
                fallbackDiscount,
                fallbackShipping,
                fallbackShipping,
                0m,
                fallbackTax,
                fallbackTotal);
        }

        var runtimeSettings = storeSettingsService != null
            ? await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)
            : null;
        var effectiveSettings = runtimeSettings?.Merchello ?? settings.Value;
        var roundingMode = effectiveSettings.OrderRoundingMode;
        var pricesIncludeTax = basket.GetPricesIncludeTax(effectiveSettings.PricesIncludeTax);
        var shippingPricesIncludeTax = InvoiceTaxShippingHelper.ResolveBasketShippingPricesIncludeTax(basket, effectiveSettings);
        var enableCrossBorderDynamicVat = effectiveSettings.ReplacesHomeTax(shippingCountryCode);
        var (isTaxExempt, taxExemptionNumber) = await ResolveExpressTaxExemptionAsync(basket, cancellationToken);

        var convertedItems = OrderCurrencyTotals.ConvertLines(basket.LineItems, pricingRate.Value, presentmentCurrency, currencyService);
        var presentmentShipping = currencyService.ConvertToPresentmentCurrency(shippingStore, pricingRate.Value, presentmentCurrency);
        var presentmentTaxableShipping = currencyService.ConvertToPresentmentCurrency(taxableShippingStore, pricingRate.Value, presentmentCurrency);
        if (orderShipping is { Count: > 1 })
        {
            // The invoice converts the delivery of each order, so the sum can be a cent more or less
            var converted = orderShipping
                .Select(x => (Cost: currencyService.ConvertToPresentmentCurrency(x.Cost, pricingRate.Value, presentmentCurrency), x.IsTaxable))
                .ToList();
            presentmentShipping = converted.Sum(x => x.Cost);
            presentmentTaxableShipping = converted.Where(x => x.IsTaxable).Sum(x => x.Cost);
        }

        var hasPaymentFeeLines = convertedItems.Any(li => li.LineItemType == LineItemType.PaymentFee);
        decimal? explicitPaymentFee = !hasPaymentFeeLines && basket.PaymentFee is > 0m
            ? currencyService.ConvertToPresentmentCurrency(basket.PaymentFee.Value, pricingRate.Value, presentmentCurrency)
            : null;

        Dictionary<Guid, decimal>? homeTaxRatesByGroup = null;
        decimal? homeTaxRate = null;
        if (pricesIncludeTax || shippingPricesIncludeTax)
        {
            var homeCountry = !string.IsNullOrWhiteSpace(effectiveSettings.HomeTaxCountryCode)
                ? effectiveSettings.HomeTaxCountryCode
                : (effectiveSettings.DefaultShippingCountry ?? Constants.FallbackCountryCode);

            if (taxService != null)
            {
                homeTaxRatesByGroup = new Dictionary<Guid, decimal>();
                foreach (var groupId in convertedItems
                             .Where(li => li.TaxGroupId.HasValue && li.TaxGroupId.Value != Guid.Empty)
                             .Select(li => li.TaxGroupId!.Value)
                             .Distinct())
                {
                    homeTaxRatesByGroup[groupId] = await taxService.GetApplicableRateAsync(groupId, homeCountry, null, cancellationToken);
                }
            }

            if (shippingPricesIncludeTax && taxProviderManager != null)
            {
                var homeShipConfig = await taxProviderManager.GetShippingTaxConfigurationAsync(homeCountry, null, cancellationToken);
                var configuredHomeShippingRate = HomeShippingTaxRateHelper.ResolveHomeShippingTaxRate(homeShipConfig);
                if (configuredHomeShippingRate.HasValue)
                {
                    homeTaxRate = configuredHomeShippingRate;
                }
                else if (homeShipConfig is { Mode: ShippingTaxMode.Proportional } && homeTaxRatesByGroup != null)
                {
                    var weightedDenominator = 0m;
                    var weightedNumerator = 0m;
                    foreach (var item in convertedItems.Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon or LineItemType.GiftCard))
                    {
                        var lineGross = item.ToContainerAmount(item.Amount * item.Quantity, pricesIncludeTax);
                        weightedDenominator += lineGross;
                        if (item.LineItemType != LineItemType.GiftCard &&
                            item.TaxGroupId.HasValue &&
                            homeTaxRatesByGroup.TryGetValue(item.TaxGroupId.Value, out var itemHomeRate) &&
                            itemHomeRate > 0m)
                        {
                            weightedNumerator += lineGross * itemHomeRate;
                        }
                    }

                    homeTaxRate = weightedDenominator > 0m ? weightedNumerator / weightedDenominator : 0m;
                }
            }

            homeTaxRate ??= homeTaxRatesByGroup?.Values.FirstOrDefault(r => r > 0m) is > 0m and var firstRate
                ? firstRate
                : null;
        }

        var originTaxAddress = await ResolveOriginTaxAddressAsync(runtimeSettings?.DefaultWarehouseId, effectiveSettings, cancellationToken);
        var effectiveTaxCountryCode = shippingCountryCode;
        var effectiveTaxRegionCode = shippingRegionCode;
        if (effectiveSettings.TaxCalculationSource == TaxCalculationSource.Origin &&
            !string.IsNullOrWhiteSpace(originTaxAddress?.CountryCode))
        {
            effectiveTaxCountryCode = originTaxAddress.CountryCode;
            effectiveTaxRegionCode = originTaxAddress.CountyState?.RegionCode;
        }

        if (taxOrchestrationService != null)
        {
            var taxableLineItems = LineItemTaxCalculationExtensions.BuildDiscountedTaxableLineItems(
                convertedItems,
                currencyService,
                presentmentCurrency,
                pricesIncludeTax,
                roundingMode);
            var netTaxableShippingForProvider = LineItemTaxCalculationExtensions.CalculateNetTaxableShipping(
                convertedItems,
                presentmentShipping,
                presentmentTaxableShipping,
                currencyService,
                presentmentCurrency);
            var effectiveNetTaxableShipping = isTaxExempt ? 0m : netTaxableShippingForProvider;

            var stripHomeVatForExternalProvider = (enableCrossBorderDynamicVat || isTaxExempt) &&
                                                  (pricesIncludeTax || shippingPricesIncludeTax);
            var providerLineItems = stripHomeVatForExternalProvider && pricesIncludeTax
                ? StripEmbeddedHomeVatFromTaxableLineItems(taxableLineItems, homeTaxRatesByGroup, homeTaxRate, presentmentCurrency)
                : taxableLineItems;
            var effectiveHomeShippingRate = ResolveEffectiveHomeShippingRate(
                convertedItems, homeTaxRatesByGroup, homeTaxRate, pricesIncludeTax);
            var providerShippingBase = isTaxExempt && shippingPricesIncludeTax
                ? netTaxableShippingForProvider
                : effectiveNetTaxableShipping;
            var providerShippingAmount = stripHomeVatForExternalProvider &&
                                         shippingPricesIncludeTax &&
                                         effectiveHomeShippingRate > 0m &&
                                         providerShippingBase > 0m
                ? currencyService.Round(providerShippingBase / (1m + (effectiveHomeShippingRate / 100m)), presentmentCurrency)
                : providerShippingBase;

            var orchestrationShippingAddress = !string.IsNullOrWhiteSpace(shippingCountryCode)
                ? addressFactory.CreateAddress(
                    name: basket.ShippingAddress?.Name ?? string.Empty,
                    addressOne: basket.ShippingAddress?.AddressOne ?? string.Empty,
                    addressTwo: basket.ShippingAddress?.AddressTwo,
                    townCity: basket.ShippingAddress?.TownCity ?? string.Empty,
                    postalCode: basket.ShippingAddress?.PostalCode ?? string.Empty,
                    countryCode: shippingCountryCode,
                    countyState: shippingRegionCode,
                    regionCode: shippingRegionCode,
                    phone: basket.ShippingAddress?.Phone,
                    email: basket.BillingAddress?.Email)
                : basket.ShippingAddress ?? addressFactory.CreateCountryOnly(effectiveSettings.DefaultShippingCountry ?? Constants.FallbackCountryCode);

            var orchestrationResult = await taxOrchestrationService.CalculateAsync(
                new TaxOrchestrationRequest
                {
                    ShippingAddress = orchestrationShippingAddress,
                    BillingAddress = basket.BillingAddress,
                    OriginAddress = originTaxAddress,
                    TaxCalculationSource = effectiveSettings.TaxCalculationSource,
                    CurrencyCode = presentmentCurrency,
                    LineItems = providerLineItems,
                    RebuildLineItems = isTaxExempt || !convertedItems.HasMixedTaxBasis(pricesIncludeTax)
                        ? null
                        : lineResults =>
                        {
                            ApplyProviderLineResultsToLineItems(convertedItems, lineResults);
                            var rebuilt = LineItemTaxCalculationExtensions.BuildDiscountedTaxableLineItems(convertedItems, currencyService, presentmentCurrency, pricesIncludeTax, roundingMode);
                            return stripHomeVatForExternalProvider && pricesIncludeTax
                                ? StripEmbeddedHomeVatFromTaxableLineItems(rebuilt, homeTaxRatesByGroup, homeTaxRate, presentmentCurrency)
                                : rebuilt;
                        },
                    ShippingAmount = providerShippingAmount,
                    CustomerId = basket.CustomerId,
                    CustomerEmail = basket.BillingAddress?.Email,
                    IsTaxExempt = isTaxExempt,
                    TaxExemptionNumber = taxExemptionNumber,
                    TransactionDate = DateTime.UtcNow,
                    AllowEstimate = true,
                    PricesIncludeTax = pricesIncludeTax && !stripHomeVatForExternalProvider,
                    ShippingPricesIncludeTax = shippingPricesIncludeTax && !stripHomeVatForExternalProvider,
                    HomeTaxRate = homeTaxRate,
                    HomeTaxRatesByGroup = homeTaxRatesByGroup
                },
                cancellationToken);

            if (orchestrationResult.Success &&
                !orchestrationResult.UseCentralizedCalculation &&
                orchestrationResult.ProviderResult != null)
            {
                // An exempt buyer's lines keep our own rates: prices with and without tax are compared with them.
                if (!isTaxExempt || !convertedItems.HasMixedTaxBasis(pricesIncludeTax))
                {
                    ApplyProviderLineResultsToLineItems(convertedItems, orchestrationResult.ProviderResult.LineResults);
                }

                var baseResult = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
                {
                    LineItems = convertedItems,
                    ProviderTaxByLineItemId = isTaxExempt
                        ? null
                        : ProviderLineTaxes.ByLineItemId(convertedItems, orchestrationResult.ProviderResult.LineResults),
                    ShippingAmount = presentmentShipping,
                    TaxableShippingAmount = isTaxExempt && !shippingPricesIncludeTax ? 0m : presentmentTaxableShipping,
                    CurrencyCode = presentmentCurrency,
                    IsShippingTaxable = false,
                    ShippingTaxRate = 0m,
                    IsTaxExempt = isTaxExempt,
                    RoundingMode = roundingMode,
                    PaymentFeeAmount = explicitPaymentFee,
                    PricesIncludeTax = pricesIncludeTax,
                    ShippingPricesIncludeTax = shippingPricesIncludeTax,
                    EnableCrossBorderDynamicVat = false,
                    HomeTaxRate = homeTaxRate,
                    HomeTaxRatesByGroup = homeTaxRatesByGroup
                });

                var providerTotalTax = isTaxExempt ? 0m : currencyService.Round(orchestrationResult.ProviderResult.TotalTax, presentmentCurrency);
                var providerShippingTax = isTaxExempt ? 0m : currencyService.Round(orchestrationResult.ProviderResult.ShippingTax, presentmentCurrency);
                var providerLineTax = Math.Max(0m, currencyService.Round(providerTotalTax - providerShippingTax, presentmentCurrency));

                var effectiveAdjustedSubTotal = baseResult.AdjustedSubTotal;
                var effectiveNetShipping = baseResult.NetShipping;
                decimal providerExclusiveTaxToAdd;

                if (!isTaxExempt && stripHomeVatForExternalProvider)
                {
                    var strippedBaseResult = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
                    {
                        LineItems = convertedItems,
                        ShippingAmount = presentmentShipping,
                        TaxableShippingAmount = presentmentTaxableShipping,
                        CurrencyCode = presentmentCurrency,
                        IsShippingTaxable = false,
                        ShippingTaxRate = 0m,
                        IsTaxExempt = true,
                        RoundingMode = roundingMode,
                        PaymentFeeAmount = explicitPaymentFee,
                        PricesIncludeTax = pricesIncludeTax,
                        ShippingPricesIncludeTax = shippingPricesIncludeTax,
                        EnableCrossBorderDynamicVat = false,
                        HomeTaxRate = homeTaxRate,
                        HomeTaxRatesByGroup = homeTaxRatesByGroup
                    });

                    if (pricesIncludeTax)
                    {
                        effectiveAdjustedSubTotal = currencyService.Round(strippedBaseResult.AdjustedSubTotal + providerLineTax, presentmentCurrency);
                    }

                    if (shippingPricesIncludeTax)
                    {
                        effectiveNetShipping = currencyService.Round(Math.Max(0m, strippedBaseResult.NetShipping + providerShippingTax), presentmentCurrency);
                    }

                    providerExclusiveTaxToAdd =
                        (pricesIncludeTax ? 0m : providerLineTax) +
                        (shippingPricesIncludeTax ? 0m : providerShippingTax);
                }
                else
                {
                    providerExclusiveTaxToAdd = pricesIncludeTax
                        ? (shippingPricesIncludeTax ? 0m : providerShippingTax)
                        : (shippingPricesIncludeTax ? providerLineTax : providerTotalTax);
                }

                decimal paymentFeeTax = 0m;
                if (!isTaxExempt && baseResult.PaymentFee > 0m)
                {
                    var feeLines = convertedItems.Where(li => li.LineItemType == LineItemType.PaymentFee && li.IsTaxable && li.TaxRate > 0m).ToList();
                    if (feeLines.Count > 0)
                    {
                        var grossFeeTotal = convertedItems
                            .Where(li => li.LineItemType == LineItemType.PaymentFee)
                            .Sum(li => Math.Max(0m, li.Amount * Math.Max(1, li.Quantity)));
                        if (grossFeeTotal > 0m)
                        {
                            var weightedFeeRate = feeLines.Sum(li => Math.Max(0m, li.Amount * Math.Max(1, li.Quantity)) * li.TaxRate) / grossFeeTotal;
                            paymentFeeTax = currencyService.Round(baseResult.PaymentFee * (weightedFeeRate / 100m), presentmentCurrency);
                        }
                    }
                }

                var combinedTax = isTaxExempt ? 0m : currencyService.Round(providerTotalTax + paymentFeeTax, presentmentCurrency);
                var combinedTotal = currencyService.Round(
                    effectiveAdjustedSubTotal + providerExclusiveTaxToAdd + paymentFeeTax + effectiveNetShipping + baseResult.PaymentFee,
                    presentmentCurrency);
                var providerNetShippingExTax = shippingPricesIncludeTax && !isTaxExempt
                    ? Math.Max(0m, currencyService.Round(effectiveNetShipping - providerShippingTax, presentmentCurrency))
                    : effectiveNetShipping;

                return new ExpressPresentmentTotals(
                    baseResult.SubTotal,
                    baseResult.Discount,
                    baseResult.Shipping,
                    providerNetShippingExTax,
                    baseResult.ShippingDiscount,
                    combinedTax,
                    combinedTotal);
            }
        }

        var isShippingTaxable = false;
        decimal? shippingTaxRate = basket.EffectiveShippingTaxRate;
        if (!isTaxExempt && !string.IsNullOrWhiteSpace(effectiveTaxCountryCode) && presentmentTaxableShipping > 0m)
        {
            if (taxProviderManager != null)
            {
                var shipTaxConfig = await taxProviderManager.GetShippingTaxConfigurationAsync(
                    effectiveTaxCountryCode,
                    effectiveTaxRegionCode,
                    cancellationToken) ?? ShippingTaxConfigurationResult.NotTaxed();
                isShippingTaxable = shipTaxConfig.Mode != ShippingTaxMode.NotTaxed;
                shippingTaxRate = shipTaxConfig.Mode == ShippingTaxMode.FixedRate
                    ? shipTaxConfig.Rate
                    : null;
            }
            else if (basket.EffectiveShippingTaxRate is > 0m)
            {
                isShippingTaxable = true;
            }
        }

        var calc = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = convertedItems,
            ShippingAmount = presentmentShipping,
            TaxableShippingAmount = isTaxExempt && !shippingPricesIncludeTax ? 0m : presentmentTaxableShipping,
            CurrencyCode = presentmentCurrency,
            IsShippingTaxable = !isTaxExempt && isShippingTaxable,
            ShippingTaxRate = isTaxExempt ? 0m : shippingTaxRate,
            IsTaxExempt = isTaxExempt,
            RoundingMode = roundingMode,
            PaymentFeeAmount = explicitPaymentFee,
            PricesIncludeTax = pricesIncludeTax,
            ShippingPricesIncludeTax = shippingPricesIncludeTax,
            EnableCrossBorderDynamicVat = enableCrossBorderDynamicVat,
            HomeTaxRate = homeTaxRate,
            HomeTaxRatesByGroup = homeTaxRatesByGroup
        });

        var calcNetShippingExTax = calc.NetShipping;
        if (shippingPricesIncludeTax && !isTaxExempt && isShippingTaxable && calc.NetShipping > 0m)
        {
            var effectiveShipRate = shippingTaxRate ?? calc.EffectiveShippingTaxRate ?? 0m;
            if (effectiveShipRate > 0m)
            {
                calcNetShippingExTax = currencyService.Round(
                    calc.NetShipping / (1m + (effectiveShipRate / 100m)),
                    presentmentCurrency);
            }
        }

        return new ExpressPresentmentTotals(
            calc.SubTotal,
            calc.Discount,
            calc.Shipping,
            calcNetShippingExTax,
            calc.ShippingDiscount,
            isTaxExempt ? 0m : calc.Tax,
            calc.Total);
    }

    private async Task<(bool IsTaxExempt, string? TaxExemptionNumber)> ResolveExpressTaxExemptionAsync(
        Basket basket,
        CancellationToken cancellationToken)
    {
        var protectedData = basket.GetProtectedExtendedData();
        if (protectedData.TryGetValue(Constants.ExtendedDataKeys.IsTaxExempt, out var rawExempt) &&
            bool.TryParse(rawExempt, out var parsedExempt))
        {
            return (parsedExempt, null);
        }

        if (await guardService.IsGuestOnlyCheckoutAsync(basket: basket, cancellationToken: cancellationToken))
        {
            return (false, null);
        }

        Customer? customer = null;
        if (basket.CustomerId.HasValue && basket.CustomerId.Value != Guid.Empty)
        {
            customer = await customerService.GetByIdAsync(basket.CustomerId.Value, cancellationToken);
            if (customer != null && !customer.MemberKey.HasValue)
            {
                customer = null;
            }
        }

        if (customer == null)
        {
            var member = await memberManager.GetCurrentMemberAsync();
            if (member != null)
            {
                customer = await customerService.GetByMemberKeyAsync(member.Key, cancellationToken);
            }
        }

        if (customer == null || !customer.TaxExempt || !customer.MemberKey.HasValue)
        {
            return (false, null);
        }

        return (true, string.IsNullOrWhiteSpace(customer.TaxExemptionNumber)
            ? null
            : customer.TaxExemptionNumber.Trim());
    }

    /// <summary>
    /// Records the express provider/method on the invoice (the same extended-data keys checkout invoice creation
    /// stamps from the session selection) so payment-method parity holds on every later invoice-id payment path.
    /// A failed stamp is logged; the unstamped-invoice pricing comparison then remains the backstop.
    /// </summary>
    private async Task StampExpressPaymentMethodAsync(
        Invoice invoice,
        string providerAlias,
        string methodAlias,
        CancellationToken cancellationToken)
    {
        (string Key, string Value)[] stamps =
        [
            (Constants.ExtendedDataKeys.CheckoutPaymentProviderAlias, providerAlias.Trim()),
            (Constants.ExtendedDataKeys.CheckoutPaymentMethodAlias, methodAlias.Trim())
        ];

        foreach (var (key, value) in stamps)
        {
            var recorded = invoice.ExtendedData != null && invoice.ExtendedData.TryGetValue(key, out var raw)
                ? raw.UnwrapJsonElement()?.ToString()?.Trim()
                : null;
            if (string.Equals(recorded, value, StringComparison.Ordinal))
            {
                continue;
            }

            var stampResult = await invoiceService.UpdateExtendedDataPropertyAsync(invoice.Id, key, value, cancellationToken);
            if (stampResult is not { Success: true })
            {
                logger.LogWarning(
                    "Express checkout: failed to record {Key} on invoice {InvoiceId}: {Error}",
                    key,
                    invoice.Id,
                    stampResult?.Messages.FirstOrDefault()?.Message);
                continue;
            }

            invoice.ExtendedData ??= [];
            invoice.ExtendedData[key] = value;
        }
    }

    private static bool IsPreConfirmedExpressToken(string providerAlias, string? paymentToken) =>
        string.Equals(providerAlias, "stripe", StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(paymentToken) &&
        paymentToken.StartsWith("pi_", StringComparison.Ordinal);

    private static bool IsVerifiedSessionExpressToken(
        CheckoutSession? session,
        string? providerAlias,
        string? paymentToken) =>
        !string.IsNullOrWhiteSpace(providerAlias) &&
        IsPreConfirmedExpressToken(providerAlias, paymentToken) &&
        session != null &&
        !string.IsNullOrWhiteSpace(session.ActiveExpressOrderId) &&
        !string.IsNullOrWhiteSpace(session.ActiveExpressOrderProvider) &&
        string.Equals(session.ActiveExpressOrderProvider.Trim(), providerAlias.Trim(), StringComparison.OrdinalIgnoreCase) &&
        FixedTimeEqualsExact(session.ActiveExpressOrderId.Trim(), paymentToken!.Trim());

    private async Task TryCompensateSessionBoundPreConfirmedByAliasAsync(
        Basket basket,
        CheckoutSession session,
        string providerAlias,
        string? paymentToken,
        string reason)
    {
        if (!IsVerifiedSessionExpressToken(session, providerAlias, paymentToken))
        {
            return;
        }

        // The money was taken, so it is given back also when the method was switched off since
        var resolvedProvider = await providerManager.GetProviderAsync(providerAlias, requireEnabled: true, CancellationToken.None) ??
                               await providerManager.GetProviderAsync(providerAlias, requireEnabled: false, CancellationToken.None);
        if (resolvedProvider == null)
        {
            await KeepForStaffAsync(providerAlias, paymentToken!.Trim(), basket.Id, invoiceId: null);
            return;
        }

        await TryCompensateSessionBoundPreConfirmedAsync(
            resolvedProvider,
            basket,
            session,
            providerAlias,
            paymentToken,
            reason);
    }

    /// <summary>
    /// Gives back what the wallet charged in the browser, before an order was made of it.
    /// </summary>
    /// <returns>
    /// Whether that is certain. When it is not, never tell the shopper that they were not charged.
    /// </returns>
    private async Task<bool> TryCompensateSessionBoundPreConfirmedAsync(
        RegisteredPaymentProvider provider,
        Basket basket,
        CheckoutSession session,
        string providerAlias,
        string? paymentToken,
        string reason,
        bool isAuthorizedOnly = false,
        Guid? invoiceId = null)
    {
        if (!IsVerifiedSessionExpressToken(session, providerAlias, paymentToken))
        {
            logger.LogWarning(
                "Skipping express payment compensation for {ProviderAlias} token because it is not bound to basket {BasketId} session.",
                provider.Metadata.Alias,
                basket.Id);
            return false;
        }

        return await TryCompensateFailedExpressPaymentAsync(
            provider,
            paymentToken,
            reason,
            isAuthorizedOnly: isAuthorizedOnly,
            basketId: basket.Id,
            invoiceId: invoiceId,
            requireStripeExpressMetadataOwnership: true);
    }

    private async Task<bool> TryCompensateFailedExpressPaymentAsync(
        RegisteredPaymentProvider provider,
        string? transactionId,
        string reason,
        bool isAuthorizedOnly = false,
        Guid? basketId = null,
        Guid? invoiceId = null,
        bool requireStripeExpressMetadataOwnership = false)
    {
        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return false;
        }

        RequestLock.StartFollowUp();
        var normalizedTxId = transactionId.Trim();
        try
        {
            async Task<bool> CompensateAsync()
            {
                // Never void or refund a transaction already recorded against an existing invoice (e.g., replay or concurrent settle).
                var existingPayment = await paymentService.GetPaymentByTransactionIdAsync(
                    normalizedTxId,
                    CancellationToken.None);
                if (existingPayment != null)
                {
                    logger.LogWarning(
                        "Skipping express payment compensation for {ProviderAlias} transaction {TransactionId} because it is already recorded on invoice {InvoiceId}.",
                        provider.Metadata.Alias,
                        normalizedTxId,
                        existingPayment.InvoiceId);
                    _keepsMoney = true;
                    return false;
                }

                // For Stripe pre-confirmed PaymentIntents, fail closed unless Stripe metadata proves the PaymentIntent
                // was created for Merchello express checkout on this exact basket (and store).
                if (requireStripeExpressMetadataOwnership &&
                    provider.Provider is StripePaymentProvider stripeProvider)
                {
                    if (!basketId.HasValue || basketId.Value == Guid.Empty)
                    {
                        logger.LogWarning(
                            "Skipping Stripe express payment compensation for {TransactionId}: missing basket ownership context.",
                            normalizedTxId);
                        await KeepForStaffAsync(provider.Metadata.Alias, normalizedTxId, basketId, invoiceId);
                        return false;
                    }

                    var isOwned = await stripeProvider.VerifyExpressIntentOwnershipForCompensationAsync(
                        normalizedTxId,
                        basketId.Value,
                        storeContext?.CurrentStoreId,
                        CancellationToken.None);
                    if (!isOwned)
                    {
                        logger.LogWarning(
                            "Skipping Stripe express payment compensation for {TransactionId}: Stripe PaymentIntent metadata did not verify express ownership for basket {BasketId}.",
                            normalizedTxId,
                            basketId.Value);
                        await KeepForStaffAsync(provider.Metadata.Alias, normalizedTxId, basketId, invoiceId);
                        return false;
                    }
                }

                var voidResult = await provider.Provider.VoidPaymentAsync(normalizedTxId, CancellationToken.None);
                if (voidResult?.Success == true)
                {
                    logger.LogInformation(
                        "Compensated failed express checkout by voiding {ProviderAlias} transaction {TransactionId}. Reason: {Reason}",
                        provider.Metadata.Alias,
                        normalizedTxId,
                        reason);
                    await EndGivenBackAsync(provider.Metadata.Alias, normalizedTxId, invoiceId);
                    await ClearSessionExpressOrderBestEffortAsync(basketId);
                    return true;
                }

                if (isAuthorizedOnly && !provider.Metadata.SupportsRefunds)
                {
                    logger.LogError(
                        "Failed to void authorized express checkout {ProviderAlias} transaction {TransactionId} ({Reason}): {VoidError}",
                        provider.Metadata.Alias,
                        normalizedTxId,
                        reason,
                        voidResult?.ErrorMessage);
                    await KeepForStaffAsync(provider.Metadata.Alias, normalizedTxId, basketId, invoiceId);
                    return false;
                }

                var refundResult = await provider.Provider.RefundPaymentAsync(
                    new RefundRequest
                    {
                        PaymentId = Guid.Empty,
                        TransactionId = normalizedTxId,
                        Amount = null,
                        Reason = reason,
                        IdempotencyKey = $"express_comp_{normalizedTxId}"
                    },
                    CancellationToken.None);

                if (refundResult?.Success == true)
                {
                    logger.LogInformation(
                        "Compensated failed express checkout by refunding {ProviderAlias} transaction {TransactionId} (RefundId={RefundId}). Reason: {Reason}",
                        provider.Metadata.Alias,
                        normalizedTxId,
                        refundResult.RefundTransactionId,
                        reason);
                    await EndGivenBackAsync(provider.Metadata.Alias, normalizedTxId, invoiceId);
                    await ClearSessionExpressOrderBestEffortAsync(basketId);
                    return true;
                }

                logger.LogError(
                    "CRITICAL: Failed to compensate express checkout {ProviderAlias} transaction {TransactionId} ({Reason}). Void error: {VoidError}; Refund error: {RefundError}. Manual reconciliation required.",
                    provider.Metadata.Alias,
                    normalizedTxId,
                    reason,
                    voidResult?.ErrorMessage,
                    refundResult?.ErrorMessage);
                await KeepForStaffAsync(provider.Metadata.Alias, normalizedTxId, basketId, invoiceId);
                return false;
            }

            async Task<bool> ExecuteCompensationCoreAsync()
            {
                // Always after the invoice lock, which the caller may have already. Nothing below takes another lock.
                var tokenLock = GetCompensationLock(normalizedTxId);
                await tokenLock.WaitAsync(CancellationToken.None);
                try
                {
                    return await CompensateAsync();
                }
                finally
                {
                    tokenLock.Release();
                }
            }

            if (invoiceId.HasValue && invoiceId.Value != Guid.Empty)
            {
                return await InvoicePaymentLocks.ExecuteLockedAsync(
                    invoiceId.Value,
                    ExecuteCompensationCoreAsync,
                    CancellationToken.None);
            }

            return await ExecuteCompensationCoreAsync();
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "CRITICAL: Exception while compensating failed express checkout {ProviderAlias} transaction {TransactionId} ({Reason}). Manual reconciliation required.",
                provider.Metadata.Alias,
                normalizedTxId,
                reason);
            await KeepForStaffAsync(provider.Metadata.Alias, normalizedTxId, basketId, invoiceId);
            return false;
        }
    }

    private async Task ClearSessionExpressOrderBestEffortAsync(Guid? basketId)
    {
        if (!basketId.HasValue || basketId.Value == Guid.Empty)
        {
            return;
        }

        try
        {
            await checkoutSessionService.SaveActiveExpressOrderAsync(
                basketId.Value,
                null,
                null,
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "Unable to clear ActiveExpressOrderId after express compensation for basket {BasketId}.",
                basketId.Value);
        }
    }

    private static void ApplyProviderLineResultsToLineItems(
        IReadOnlyCollection<LineItem> lineItems,
        IReadOnlyCollection<LineTaxResult> lineResults)
    {
        if (lineResults.Count == 0)
        {
            return;
        }

        var taxableLineItems = lineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon or LineItemType.PaymentFee)
            .ToList();

        var byId = taxableLineItems.ToDictionary(li => li.Id);
        var bySku = taxableLineItems
            .Where(li => !string.IsNullOrWhiteSpace(li.Sku))
            .GroupBy(li => li.Sku!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => new Queue<LineItem>(g), StringComparer.OrdinalIgnoreCase);

        foreach (var lineResult in lineResults)
        {
            LineItem? lineItem = null;

            if (lineResult.LineItemId.HasValue && byId.TryGetValue(lineResult.LineItemId.Value, out var idMatch))
            {
                lineItem = idMatch;
            }
            else if (!string.IsNullOrWhiteSpace(lineResult.Sku)
                     && bySku.TryGetValue(lineResult.Sku, out var skuMatches)
                     && skuMatches.Count > 0)
            {
                lineItem = skuMatches.Dequeue();
            }

            if (lineItem == null)
            {
                continue;
            }

            lineItem.TaxRate = lineResult.TaxRate;
            lineItem.IsTaxable = lineResult.IsTaxable;
        }
    }

    private async Task PopulateMethodConfigsAsync(
        ExpressCheckoutConfigDto config,
        IReadOnlyCollection<PaymentMethodDto> methods,
        CancellationToken cancellationToken)
    {
        var methodsByProvider = methods.GroupBy(m => m.ProviderAlias);

        foreach (var providerGroup in methodsByProvider)
        {
            var provider = await providerManager.GetProviderAsync(
                providerGroup.Key,
                requireEnabled: true,
                cancellationToken);

            if (provider == null)
            {
                continue;
            }

            foreach (var method in providerGroup)
            {
                var clientConfig = await provider.Provider.GetExpressCheckoutClientConfigAsync(
                    method.MethodAlias,
                    config.Amount,
                    config.Currency,
                    cancellationToken);

                if (clientConfig != null)
                {
                    if (!clientConfig.IsAvailable)
                    {
                        continue;
                    }

                    config.Methods.Add(new ExpressMethodConfigDto
                    {
                        ProviderAlias = method.ProviderAlias,
                        MethodAlias = method.MethodAlias,
                        DisplayName = method.DisplayName,
                        MethodType = clientConfig.MethodType ?? method.MethodType,
                        SdkUrl = clientConfig.SdkUrl,
                        AdapterUrl = clientConfig.CustomAdapterUrl,
                        SdkConfig = clientConfig.SdkConfig
                    });
                }
                else
                {
                    config.Methods.Add(new ExpressMethodConfigDto
                    {
                        ProviderAlias = method.ProviderAlias,
                        MethodAlias = method.MethodAlias,
                        DisplayName = method.DisplayName,
                        MethodType = method.MethodType
                    });
                }
            }
        }
    }

    private Address? MapExpressAddress(
        ExpressCheckoutAddressDto? source,
        string email,
        string? fullName,
        string? phone)
    {
        if (source == null)
        {
            return null;
        }

        return addressFactory.CreateAddress(
            name: fullName ?? string.Empty,
            addressOne: source.AddressOne ?? string.Empty,
            addressTwo: source.AddressTwo,
            townCity: source.TownCity ?? string.Empty,
            postalCode: source.PostalCode ?? string.Empty,
            countryCode: source.CountryCode ?? string.Empty,
            countyState: source.CountyState,
            regionCode: source.CountyState,
            phone: phone,
            email: email);
    }

    private static ExpressCheckoutAddress? MapDtoToExpressAddress(ExpressCheckoutAddressDto? dto)
    {
        if (dto == null)
        {
            return null;
        }

        return new ExpressCheckoutAddress
        {
            AddressOne = dto.AddressOne,
            AddressTwo = dto.AddressTwo,
            TownCity = dto.TownCity,
            CountyState = dto.CountyState,
            PostalCode = dto.PostalCode,
            CountryCode = dto.CountryCode
        };
    }

    private async Task<decimal> DeductVerifiedGiftCardsAsync(
        Basket basket,
        CheckoutSession session,
        decimal presentmentTotal,
        string presentmentCurrency,
        CancellationToken cancellationToken)
    {
        if (giftCardService == null ||
            session.AppliedGiftCards.Count == 0 ||
            basket.LineItems.Any(li => li.LineItemType == LineItemType.GiftCard))
        {
            return presentmentTotal;
        }

        decimal verifiedCoverage = 0m;
        foreach (var gc in session.AppliedGiftCards)
        {
            var check = await giftCardService.CheckBalanceAsync(gc.Code, gc.Pin, cancellationToken);
            if (check.IsValid &&
                string.Equals(check.CurrencyCode, presentmentCurrency, StringComparison.OrdinalIgnoreCase))
            {
                var applyCap = gc.MaxApplyAmount is > 0m
                    ? Math.Min(gc.MaxApplyAmount.Value, check.CurrentBalance)
                    : check.CurrentBalance;
                verifiedCoverage += Math.Max(0m, applyCap);
            }
        }

        return Math.Max(0m, currencyService.Round(presentmentTotal - verifiedCoverage, presentmentCurrency));
    }

    private async Task<(bool IsCovered, InvoicePaymentStatus Status)> IsExpressInvoiceCoveredAsync(
        Invoice invoice,
        decimal expectedChargeAmount,
        Payment latestPayment,
        CancellationToken cancellationToken)
    {
        var postStatus = await paymentService.GetInvoicePaymentStatusAsync(invoice.Id, cancellationToken);
        if (postStatus == InvoicePaymentStatus.Paid ||
            UnconfirmedPaymentResults.IsPaidWithLaterRefund(postStatus, latestPayment))
        {
            return (true, postStatus);
        }

        if (postStatus is InvoicePaymentStatus.Refunded or InvoicePaymentStatus.PartiallyRefunded)
        {
            return (false, postStatus);
        }

        if (postStatus is InvoicePaymentStatus.Authorized or InvoicePaymentStatus.PartiallyPaid)
        {
            var payments = (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id, cancellationToken)).ToList();
            if (payments.Count > 0)
            {
                var details = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
                {
                    Payments = payments,
                    InvoiceTotal = invoice.Total,
                    CurrencyCode = invoice.CurrencyCode,
                    StoreCurrencyCode = invoice.StoreCurrencyCode
                });

                if (details.Status == InvoicePaymentStatus.Paid)
                {
                    return (true, details.Status);
                }

                var roundingTolerance = PaymentService.GetProviderCurrencyRoundingTolerance(
                    payments,
                    invoice.CurrencyCode,
                    currencyService);
                if (details.TotalAuthorized > 0m && details.TotalAuthorized + roundingTolerance >= details.BalanceDue)
                {
                    return (true, details.Status);
                }

                return (false, details.Status);
            }

            if (postStatus == InvoicePaymentStatus.Authorized && latestPayment.Amount >= expectedChargeAmount)
            {
                return (true, postStatus);
            }
        }

        return (false, postStatus);
    }

    private async Task<Address?> ResolveOriginTaxAddressAsync(
        Guid? defaultWarehouseId,
        MerchelloSettings effectiveSettings,
        CancellationToken cancellationToken)
    {
        if (warehouseService != null)
        {
            if (defaultWarehouseId.HasValue && defaultWarehouseId.Value != Guid.Empty)
            {
                var defaultWarehouse = await warehouseService.GetWarehouseByIdAsync(defaultWarehouseId.Value, cancellationToken);
                if (!string.IsNullOrWhiteSpace(defaultWarehouse?.Address?.CountryCode))
                {
                    return defaultWarehouse.Address;
                }
            }

            var warehouses = await warehouseService.GetWarehouses(cancellationToken);
            var firstWithCountry = warehouses.FirstOrDefault(w => !string.IsNullOrWhiteSpace(w.Address?.CountryCode));
            if (firstWithCountry != null)
            {
                return firstWithCountry.Address;
            }
        }

        if (!string.IsNullOrWhiteSpace(effectiveSettings.DefaultShippingCountry))
        {
            return addressFactory.CreateCountryOnly(effectiveSettings.DefaultShippingCountry);
        }

        return null;
    }

    private async Task<string> ResolveAbsoluteHttpUrlAsync(
        string? candidate,
        string fallback,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return fallback;
        }

        var trimmed = candidate.Trim();
        if (trimmed.Any(char.IsControl))
        {
            return fallback;
        }

        var httpContext = httpContextAccessor.HttpContext;
        if (trimmed.StartsWith('/') && !trimmed.StartsWith("//", StringComparison.Ordinal) && !trimmed.StartsWith("/\\", StringComparison.Ordinal))
        {
            if (httpContext?.Request.Host.HasValue == true)
            {
                var scheme = string.IsNullOrWhiteSpace(httpContext.Request.Scheme) ? Uri.UriSchemeHttps : httpContext.Request.Scheme;
                return $"{scheme}://{httpContext.Request.Host}{trimmed}";
            }

            return fallback;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            return fallback;
        }

        if (httpContext?.Request.Host.HasValue != true)
        {
            return uri.ToString();
        }

        var requestScheme = string.IsNullOrWhiteSpace(httpContext.Request.Scheme) ? Uri.UriSchemeHttps : httpContext.Request.Scheme;
        if (Uri.TryCreate($"{requestScheme}://{httpContext.Request.Host}", UriKind.Absolute, out var requestOrigin) &&
            string.Equals(uri.Scheme, requestOrigin.Scheme, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(uri.Host, requestOrigin.Host, StringComparison.OrdinalIgnoreCase) &&
            uri.Port == requestOrigin.Port)
        {
            return uri.ToString();
        }

        string? websiteUrl = null;
        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
            websiteUrl = runtime?.Merchello?.Store?.WebsiteUrl;
        }

        websiteUrl ??= settings.Value.Store?.WebsiteUrl;
        if (!string.IsNullOrWhiteSpace(websiteUrl) &&
            Uri.TryCreate(websiteUrl.Trim(), UriKind.Absolute, out var storeOrigin) &&
            string.Equals(uri.Scheme, storeOrigin.Scheme, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(uri.Host, storeOrigin.Host, StringComparison.OrdinalIgnoreCase) &&
            uri.Port == storeOrigin.Port)
        {
            return uri.ToString();
        }

        return fallback;
    }

    private List<TaxableLineItem> StripEmbeddedHomeVatFromTaxableLineItems(
        List<TaxableLineItem> items,
        IReadOnlyDictionary<Guid, decimal>? homeTaxRatesByGroup,
        decimal? homeTaxRate,
        string currencyCode)
    {
        var stripped = new List<TaxableLineItem>(items.Count);
        foreach (var item in items)
        {
            var unitAmount = item.Amount;
            if (item.IsTaxable && item.PricesIncludeTax != false && unitAmount > 0m)
            {
                decimal? rate = null;
                if (item.TaxGroupId.HasValue &&
                    homeTaxRatesByGroup != null &&
                    homeTaxRatesByGroup.TryGetValue(item.TaxGroupId.Value, out var groupRate))
                {
                    rate = groupRate;
                }
                else if (homeTaxRate is > 0m)
                {
                    rate = homeTaxRate.Value;
                }

                if (rate is > 0m)
                {
                    unitAmount = currencyService.Round(unitAmount / (1m + (rate.Value / 100m)), currencyCode);
                }
            }

            stripped.Add(new TaxableLineItem
            {
                LineItemId = item.LineItemId,
                Sku = item.Sku,
                Name = item.Name,
                Amount = unitAmount,
                Quantity = item.Quantity,
                TaxGroupId = item.TaxGroupId,
                TaxCode = item.TaxCode,
                IsTaxable = item.IsTaxable,
                PricesIncludeTax = false
            });
        }

        return stripped;
    }

    private static decimal ResolveEffectiveHomeShippingRate(
        List<LineItem> lineItems,
        IReadOnlyDictionary<Guid, decimal>? homeTaxRatesByGroup,
        decimal? homeTaxRate,
        bool pricesIncludeTax)
    {
        if (homeTaxRate.HasValue)
        {
            return Math.Max(0m, homeTaxRate.Value);
        }

        if (homeTaxRatesByGroup == null || homeTaxRatesByGroup.Count == 0)
        {
            return 0m;
        }

        var sellable = lineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .ToList();
        var totalWeight = 0m;
        var weightedRateSum = 0m;
        foreach (var li in sellable)
        {
            var lineTotal = Math.Max(0m, li.Amount * li.Quantity);
            var rate = li.IsTaxable && li.TaxGroupId.HasValue && homeTaxRatesByGroup.TryGetValue(li.TaxGroupId.Value, out var groupRate)
                ? Math.Max(0m, groupRate)
                : 0m;
            var weight = li.GetPricesIncludeTax(pricesIncludeTax) && rate > 0m
                ? lineTotal / (1m + (rate / 100m))
                : lineTotal;
            totalWeight += weight;
            weightedRateSum += weight * rate;
        }

        return totalWeight > 0m ? weightedRateSum / totalWeight : 0m;
    }

    private static bool IsPostPurchaseRedirect(string? redirectUrl) =>
        StoreRoutingHelper.IsPostPurchaseRedirect(redirectUrl);
}
