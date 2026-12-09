using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Security;

namespace Merchello.Services;

/// <summary>
/// Orchestrates express checkout wallets, non-mutating live wallet quotes,
/// widget order create/capture flows, and Apple Pay merchant validation.
/// </summary>
public class CheckoutExpressPaymentService(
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
    IGiftCardService? giftCardService = null) : ICheckoutExpressPaymentService
{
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
        if (request == null || string.IsNullOrWhiteSpace(request.CountryCode))
        {
            return CheckoutApiResult.BadRequest(new ExpressQuoteResponseDto
            {
                Success = false,
                IsShippable = false,
                ErrorCode = "INVALID_SHIPPING_ADDRESS",
                ErrorMessage = "CountryCode is required."
            });
        }

        var sourceBasket = await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken);
        if (sourceBasket == null || sourceBasket.LineItems.Count == 0)
        {
            return CheckoutApiResult.BadRequest(new ExpressQuoteResponseDto
            {
                Success = false,
                IsShippable = false,
                ErrorCode = "EMPTY_BASKET",
                ErrorMessage = "No items in basket."
            });
        }

        // Work on a detached clone so wallet address/option probes NEVER mutate tracked basket or session.
        var quoteBasket = basketFactory.CloneForQuote(sourceBasket, lineItemFactory);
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

        quoteBasket.ShippingAddress = quoteShippingAddress;
        quoteBasket.BillingAddress = sourceBasket.BillingAddress;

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
                return CheckoutApiResult.BadRequest(new ExpressQuoteResponseDto
                {
                    Success = false,
                    IsShippable = false,
                    CurrencyCode = presentmentCurrency,
                    DecimalPlaces = currencyCtx.DecimalPlaces,
                    ErrorCode = "EXCHANGE_RATE_UNAVAILABLE",
                    ErrorMessage = $"No exchange rate available for {presentmentCurrency} → {storeCurrency}."
                });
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

                return CheckoutApiResult.Ok(new ExpressQuoteResponseDto
                {
                    Success = false,
                    IsShippable = false,
                    CurrencyCode = presentmentCurrency,
                    DecimalPlaces = currencyCtx.DecimalPlaces,
                    ErrorCode = errorCode,
                    ErrorMessage = errorMessage
                });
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
                if (!await basketCalculationService.DoesShippingProviderIncludeTaxAsync(
                        selectedOption.ProviderKey, providerRatesIncludeTaxCache, cancellationToken))
                {
                    taxableShippingStore += optionCostStore;
                }

                foreach (var option in group.AvailableShippingOptions)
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

        await checkoutService.CalculateBasketAsync(
            new CalculateBasketParameters
            {
                Basket = quoteBasket,
                CountryCode = normalizedCountry,
                ShippingAmountOverride = combinedShippingStore,
                TaxableShippingAmountOverride = taxableShippingStore
            },
            cancellationToken);

        var (presentmentSubTotal, presentmentDiscount, presentmentShipping, presentmentTax, presentmentTotal) =
            await CalculateInvoiceParityPresentmentTotalsAsync(
                quoteBasket,
                combinedShippingStore,
                taxableShippingStore,
                normalizedCountry,
                request.RegionCode,
                presentmentCurrency,
                storeCurrency,
                pricingRate,
                cancellationToken);

        return CheckoutApiResult.Ok(new ExpressQuoteResponseDto
        {
            Success = true,
            IsShippable = true,
            CurrencyCode = presentmentCurrency,
            DecimalPlaces = currencyCtx.DecimalPlaces,
            SubTotal = presentmentSubTotal,
            Discount = presentmentDiscount,
            Tax = presentmentTax,
            Shipping = presentmentShipping,
            Total = presentmentTotal,
            TotalMinorUnits = currencyService.ToMinorUnits(presentmentTotal, presentmentCurrency),
            SelectedSelectionKey = effectiveSelections.Count == 1
                ? effectiveSelections.Values.First()
                : null,
            SelectedShippingOptions = effectiveSelections,
            ShippingOptions = quoteOptions
        });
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

        var basket = await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken);

        if (basket == null || basket.LineItems.Count == 0)
        {
            return CheckoutApiResult.BadRequest(new ExpressCheckoutResponseDto
            {
                Success = false,
                ErrorMessage = "No items in basket."
            });
        }

        if (await checkoutService.BasketHasDigitalProductsAsync(
                new BasketHasDigitalProductsParameters { Basket = basket },
                cancellationToken))
        {
            if (!await guardService.IsAuthenticatedCustomerAsync())
            {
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
            return CheckoutApiResult.BadRequest(new ExpressCheckoutResponseDto
            {
                Success = false,
                ErrorMessage = expressMethodError ?? "Selected express payment method is not available in checkout."
            });
        }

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
                return CheckoutApiResult.BadRequest(new ExpressCheckoutResponseDto
                {
                    Success = false,
                    ErrorMessage = "No address provided. Please complete the checkout form."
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
                    AcceptsMarketing = false,
                    CurrentStep = CheckoutStep.Shipping
                };

                var groupingResult = await checkoutService.GetOrderGroupsAsync(
                    new GetOrderGroupsParameters
                    {
                        Basket = basket,
                        Session = transientSession
                    },
                    cancellationToken);

                if (!groupingResult.Success || groupingResult.Groups.Count == 0)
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
                            : "Unable to calculate shipping for your address. Please try a different address or use standard checkout.";
                    }

                    logger.LogWarning(
                        "Express checkout: Order grouping failed for basket {BasketId}. Stock errors: {StockErrorCount}, Other errors: {OtherErrorCount}. Address not persisted.",
                        basket.Id,
                        groupingResult.StockErrors.Count,
                        groupingResult.Errors.Count - groupingResult.StockErrors.Count);

                    return CheckoutApiResult.BadRequest(new ExpressCheckoutResponseDto
                    {
                        Success = false,
                        ErrorMessage = errorMessage,
                        ErrorCode = errorCode
                    });
                }

                var existingSession = await checkoutSessionService.GetSessionAsync(basket.Id, cancellationToken);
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
                else if (existingSession.SelectedShippingOptions.Count > 0)
                {
                    shippingSelections = existingSession.SelectedShippingOptions;

                    logger.LogInformation(
                        "Express checkout: Using {Count} existing shipping selections from session for basket {BasketId}",
                        shippingSelections.Count,
                        basket.Id);

                    var currentGroupIds = groupingResult.Groups.Select(g => g.GroupId).ToHashSet();
                    if (!shippingSelections.Keys.All(k => currentGroupIds.Contains(k)))
                    {
                        logger.LogInformation(
                            "Express checkout: Existing shipping selections don't match current groups for basket {BasketId}. Auto-selecting.",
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

                if (shippingSelections.Count == 0)
                {
                    logger.LogWarning(
                        "Express checkout: No shipping options available for basket {BasketId}. Address not persisted.",
                        basket.Id);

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
                    SameAsBilling = sameAsBilling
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
                    SameAsBilling = true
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

            var basketAddressOrShippingChanged =
                !guardService.AddressesMatch(basket.BillingAddress, session.BillingAddress) ||
                !guardService.AddressesMatch(basket.ShippingAddress, session.ShippingAddress) ||
                basket.Shipping != expectedShippingTotal;

            if (basketAddressOrShippingChanged)
            {
                basket.BillingAddress = session.BillingAddress;
                basket.ShippingAddress = session.ShippingAddress;
                await checkoutService.CalculateBasketAsync(new CalculateBasketParameters
                {
                    Basket = basket,
                    CountryCode = session.ShippingAddress.CountryCode,
                    ShippingAmountOverride = expectedShippingTotal,
                    TaxableShippingAmountOverride = expectedTaxableShippingTotal
                }, cancellationToken);
                basket.DateUpdated = DateTime.UtcNow;
                await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket }, cancellationToken);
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

            var expressRedeemedGiftCards = new List<CheckoutGiftCardHelper.RedeemedGiftCardEntry>();
            var expressChargeAmount = invoice.Total;
            if (giftCardService != null && session.AppliedGiftCards.Count > 0)
            {
                var gcOutcome = await CheckoutGiftCardHelper.RedeemSessionGiftCardsForInvoiceAsync(
                    giftCardService,
                    paymentService,
                    invoice,
                    session,
                    expressRedeemedGiftCards,
                    cancellationToken);
                if (!gcOutcome.Success)
                {
                    await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                        giftCardService,
                        paymentService,
                        logger,
                        invoice.Id,
                        expressRedeemedGiftCards,
                        CancellationToken.None);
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
                    await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoice.Id, cancellationToken);
                    guardService.SetConfirmationToken(invoice.Id);
                    guardService.ClearBasketCookieAndSession();

                    return CheckoutApiResult.Ok(new ExpressCheckoutResponseDto
                    {
                        Success = true,
                        InvoiceId = invoice.Id,
                        RedirectUrl = $"/checkout/confirmation/{invoice.Id}"
                    });
                }
            }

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
                ProviderData = guardService.MergeInvoiceIdIntoProviderData(request.ProviderData, invoice.Id)
            };

            ExpressCheckoutResult result;
            try
            {
                result = await provider.Provider.ProcessExpressCheckoutAsync(expressRequest, cancellationToken);
            }
            catch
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

                throw;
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

            var expressIdempotencySeed = invoice.Id + ":" + request.ProviderAlias + ":" +
                (request.MethodAlias ?? "") + ":" + request.PaymentToken;
            var transactionId = result.TransactionId;
            if (string.IsNullOrEmpty(transactionId))
            {
                var hashBytes = System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(expressIdempotencySeed));
                transactionId = "express_" + Convert.ToHexString(hashBytes)[..16].ToLowerInvariant();
            }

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
                    IdempotencyKey = $"express_{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(expressIdempotencySeed)))[..24].ToLowerInvariant()}",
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
                cancellationToken);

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

            var postExpressPaymentStatus = await paymentService.GetInvoicePaymentStatusAsync(invoice.Id, cancellationToken);
            var isExpressSettledOrAuthorized = postExpressPaymentStatus == InvoicePaymentStatus.Paid ||
                                               (postExpressPaymentStatus == InvoicePaymentStatus.Authorized &&
                                                payment.Amount >= expressChargeAmount);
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

            logger.LogInformation(
                "Express checkout completed for invoice {InvoiceId}, PaymentId: {PaymentId}, TransactionId: {TransactionId}",
                invoice.Id,
                payment.Id,
                transactionId);

            await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoice.Id, cancellationToken);
            guardService.SetConfirmationToken(invoice.Id);
            guardService.ClearBasketCookieAndSession();

            var redirectUrl = await guardService.ResolvePostPurchaseRedirectAsync(
                invoice.Id,
                request.ProviderAlias,
                null,
                cancellationToken);

            return CheckoutApiResult.Ok(new ExpressCheckoutResponseDto
            {
                Success = true,
                InvoiceId = invoice.Id,
                PaymentId = payment.Id,
                TransactionId = transactionId,
                RedirectUrl = redirectUrl,
                HasPostPurchaseOffers = IsPostPurchaseRedirect(redirectUrl),
                Status = result.Status switch
                {
                    PaymentResultStatus.Completed => "completed",
                    PaymentResultStatus.Pending => "pending",
                    _ => "unknown"
                }
            });
        }
        catch (Exception ex)
        {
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

        if (basket == null || !basket.LineItems.Any(li => li.ProductId.HasValue))
        {
            var emptyCurrency = basket?.Currency ?? await GetEffectiveStoreCurrencyCodeAsync(cancellationToken);
            return new ExpressCheckoutConfigDto { Currency = emptyCurrency, Methods = [] };
        }

        var displayContext = await storefrontContextService.GetDisplayContextAsync(cancellationToken);
        var countryCode = displayContext.TaxCountryCode;

        var existingSession = await checkoutSessionService.GetSessionAsync(basket.Id, cancellationToken);
        var shippingAddress = string.IsNullOrEmpty(existingSession.ShippingAddress.CountryCode)
            ? addressFactory.CreateCountryOnly(countryCode)
            : existingSession.ShippingAddress;

        var estimatedShipping = 0m;
        var taxableShipping = 0m;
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
            taxableShipping = await CalculateTaxableShippingStoreTotalAsync(
                groupingResult.Groups,
                shippingSelections,
                cancellationToken);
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
                TaxableShippingAmountOverride = taxableShipping
            },
            cancellationToken);

        var amounts = await GetPresentmentAmountsAsync(
            basket,
            cancellationToken,
            fallbackShippingCountryCode: resolvedCountryCode,
            fallbackShippingRegionCode: resolvedRegionCode);

        var config = new ExpressCheckoutConfigDto
        {
            Currency = amounts.Currency,
            Amount = amounts.Total,
            SubTotal = amounts.SubTotal,
            Shipping = amounts.Shipping,
            Tax = amounts.Tax,
            DecimalPlaces = amounts.DecimalPlaces,
            Methods = []
        };

        await PopulateMethodConfigsAsync(config, methods, cancellationToken);

        return config;
    }

    /// <inheritdoc />
    public async Task<ExpressCheckoutConfigDto> BuildExpressConfigFromBasketAsync(
        Basket basket,
        CancellationToken ct = default)
    {
        var methods = await providerManager.GetExpressCheckoutMethodsAsync(ct);

        if (methods.Count == 0 || !basket.LineItems.Any(li => li.ProductId.HasValue))
        {
            var emptyCurrency = basket.Currency ?? await GetEffectiveStoreCurrencyCodeAsync(ct);
            return new ExpressCheckoutConfigDto { Currency = emptyCurrency, Methods = [] };
        }

        var amounts = await GetPresentmentAmountsAsync(basket, ct);

        var config = new ExpressCheckoutConfigDto
        {
            Currency = amounts.Currency,
            Amount = amounts.Total,
            SubTotal = amounts.SubTotal,
            Shipping = amounts.Shipping,
            Tax = amounts.Tax,
            DecimalPlaces = amounts.DecimalPlaces,
            Methods = []
        };

        await PopulateMethodConfigsAsync(config, methods, ct);

        return config;
    }

    /// <inheritdoc />
    public async Task<CheckoutApiResult> CreateExpressPaymentIntentAsync(
        ExpressPaymentIntentRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var basket = await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken);

        if (basket == null || basket.LineItems.Count == 0)
        {
            return CheckoutApiResult.BadRequest(new ExpressPaymentIntentResponseDto
            {
                Success = false,
                ErrorMessage = "No items in basket."
            });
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

        var intentSubError = await guardService.ValidateSubscriptionAndConsentRequirementsAsync(
            basket,
            invoice: null,
            acceptedTerms: null,
            acceptedRecurringBilling: null,
            requireConsent: false,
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
            Dictionary<Guid, string> shippingSelections;
            if (!string.IsNullOrWhiteSpace(request.SelectedShippingKey))
            {
                var autoSelections = ShippingAutoSelector.SelectOptions(groupingResult.Groups);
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
                shippingSelections = existingSession.SelectedShippingOptions.Count > 0
                    ? existingSession.SelectedShippingOptions
                    : ShippingAutoSelector.SelectOptions(groupingResult.Groups);
            }

            estimatedShipping = ShippingAutoSelector.CalculateCombinedTotal(
                groupingResult.Groups,
                shippingSelections);
            taxableShipping = await CalculateTaxableShippingStoreTotalAsync(
                groupingResult.Groups,
                shippingSelections,
                cancellationToken);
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

        await checkoutService.CalculateBasketAsync(
            new CalculateBasketParameters
            {
                Basket = basket,
                CountryCode = shippingAddress.CountryCode ?? countryCode,
                RegionCode = shippingAddress.CountyState?.RegionCode,
                ShippingAmountOverride = estimatedShipping,
                TaxableShippingAmountOverride = taxableShipping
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

        var (_, _, _, _, total) = await CalculateInvoiceParityPresentmentTotalsAsync(
            basket,
            estimatedShipping,
            taxableShipping,
            shippingAddress.CountryCode ?? countryCode,
            shippingAddress.CountyState?.RegionCode,
            presentmentCurrency,
            storeCurrency,
            pricingRate,
            cancellationToken);

        // Deduct any verified session gift card coverage in presentment currency before creating the express intent
        var intentChargeAmount = total;
        if (giftCardService != null &&
            existingSession.AppliedGiftCards.Count > 0 &&
            !basket.LineItems.Any(li => li.LineItemType == LineItemType.GiftCard))
        {
            decimal verifiedCoverage = 0m;
            foreach (var gc in existingSession.AppliedGiftCards)
            {
                var check = await giftCardService.CheckBalanceAsync(gc.Code, gc.Pin, cancellationToken);
                if (check.IsValid &&
                    string.Equals(check.CurrencyCode, presentmentCurrency, StringComparison.OrdinalIgnoreCase))
                {
                    var applyCap = gc.AppliedAmount > 0m ? Math.Min(gc.AppliedAmount, check.CurrentBalance) : check.CurrentBalance;
                    verifiedCoverage += Math.Max(0m, applyCap);
                }
            }

            intentChargeAmount = Math.Max(0m, currencyService.Round(total - verifiedCoverage, presentmentCurrency));
            if (intentChargeAmount <= 0m)
            {
                return CheckoutApiResult.BadRequest(new ExpressPaymentIntentResponseDto
                {
                    Success = false,
                    ErrorMessage = "Your order is fully covered by gift cards. Complete the order directly without a payment gateway."
                });
            }
        }

        var defaultBaseUrl = $"{CurrentHttpContext.Request.Scheme}://{CurrentHttpContext.Request.Host}";
        var paymentRequest = new PaymentRequest
        {
            InvoiceId = Guid.Empty,
            Amount = intentChargeAmount,
            Currency = presentmentCurrency,
            MethodAlias = request.MethodAlias,
            ReturnUrl = ResolveAbsoluteHttpUrl(request.ReturnUrl, $"{defaultBaseUrl}/checkout/confirmation"),
            CancelUrl = ResolveAbsoluteHttpUrl(request.CancelUrl, $"{defaultBaseUrl}/checkout")
        };

        var sessionResult = await provider.Provider.CreatePaymentSessionAsync(paymentRequest, cancellationToken);

        if (!sessionResult.Success)
        {
            return CheckoutApiResult.BadRequest(new ExpressPaymentIntentResponseDto
            {
                Success = false,
                ErrorMessage = sessionResult.ErrorMessage ?? "Failed to create payment session."
            });
        }

        return CheckoutApiResult.Ok(new ExpressPaymentIntentResponseDto
        {
            Success = true,
            ClientSecret = sessionResult.ClientToken ?? sessionResult.ClientSecret,
            PaymentIntentId = sessionResult.SessionId,
            OrderId = sessionResult.SessionId
        });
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

            var isWidgetSubscription = guardService.BasketHasSubscriptionProducts(basket);
            var shouldSavePaymentMethod = (request.SavePaymentMethod || isWidgetSubscription)
                && provider.Metadata.SupportsVaultedPayments
                && provider.Setting?.IsVaultingEnabled == true;

            if (shouldSavePaymentMethod)
            {
                var member = await memberManager.GetCurrentMemberAsync();
                if (member == null)
                {
                    shouldSavePaymentMethod = false;
                }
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
                acceptedTerms: null,
                acceptedRecurringBilling: null,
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

            var sessionValidation = guardService.ValidateCheckoutSession(session);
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

            var existingInvoice = await invoiceService.GetUnpaidInvoiceForBasketAsync(basket.Id, cancellationToken);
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

            decimal? widgetAmountOverride = null;
            if (giftCardService != null && session.AppliedGiftCards.Count > 0)
            {
                var verifiedCoverage = await CheckoutGiftCardHelper.EstimateVerifiedCoverageAsync(
                    giftCardService,
                    invoice,
                    session,
                    cancellationToken);
                if (verifiedCoverage > 0m)
                {
                    var remainingAfterGc = Math.Max(0m, invoice.Total - verifiedCoverage);
                    if (remainingAfterGc <= 0m)
                    {
                        return CheckoutApiResult.Ok(new CreateWidgetOrderResultDto
                        {
                            Success = false,
                            InvoiceId = invoice.Id,
                            ErrorMessage = "Your order is fully covered by gift cards. Complete the order directly without a payment gateway."
                        });
                    }

                    widgetAmountOverride = remainingAfterGc;
                }
            }

            var baseUrl = $"{CurrentHttpContext.Request.Scheme}://{CurrentHttpContext.Request.Host}";
            var methodAlias = request.MethodAlias ?? providerAlias;
            var result = await paymentService.CreatePaymentSessionAsync(
                new CreatePaymentSessionParameters
                {
                    InvoiceId = invoice.Id,
                    ProviderAlias = providerAlias,
                    MethodAlias = methodAlias,
                    ReturnUrl = ResolveAbsoluteHttpUrl(request.ReturnUrl, $"{baseUrl}/checkout/confirmation/{invoice.Id}"),
                    CancelUrl = ResolveAbsoluteHttpUrl(request.CancelUrl, $"{baseUrl}/checkout/payment"),
                    SavePaymentMethod = shouldSavePaymentMethod,
                    CustomerEmail = session.BillingAddress.Email,
                    CustomerName = session.BillingAddress.Name,
                    AmountOverride = widgetAmountOverride
                },
                cancellationToken);

            if (!result.Success || result.SdkConfiguration == null)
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

            var methodAlias = authorizedCaptureMethod.Alias;
            var vaultingEnabled = provider.Metadata.SupportsVaultedPayments
                && provider.Setting?.IsVaultingEnabled == true;
            var shouldSavePaymentMethod = request.SavePaymentMethod && vaultingEnabled;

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

            var currentBasket = await checkoutService.GetBasket(
                new GetBasketParameters(),
                cancellationToken);
            CheckoutSession? currentSession = null;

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

            // Auto-enable vaulting when capturing a widget order containing subscription products
            if (!shouldSavePaymentMethod &&
                vaultingEnabled &&
                (guardService.BasketHasSubscriptionProducts(currentBasket) || guardService.InvoiceHasSubscriptionProducts(invoice)))
            {
                var subMember = await memberManager.GetCurrentMemberAsync();
                if (subMember != null)
                {
                    var subCustomer = await customerService.GetByMemberKeyAsync(subMember.Key, cancellationToken);
                    if (subCustomer != null)
                    {
                        customerId = subCustomer.Id;
                        shouldSavePaymentMethod = true;
                    }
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
                var gcOutcome = await CheckoutGiftCardHelper.RedeemSessionGiftCardsForInvoiceAsync(
                    giftCardService,
                    paymentService,
                    invoice,
                    currentSession,
                    widgetRedeemedGiftCards,
                    cancellationToken);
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
                    await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoice.Id, cancellationToken);
                    guardService.SetConfirmationToken(invoice.Id);
                    guardService.ClearBasketCookieAndSession();

                    return CheckoutApiResult.Ok(new CaptureWidgetOrderResultDto
                    {
                        Success = true,
                        InvoiceId = invoice.Id,
                        PaymentId = widgetRedeemedGiftCards.FirstOrDefault()?.PaymentId,
                        TransactionId = $"gc-full-{invoice.Id:N}",
                        RedirectUrl = $"/checkout/confirmation/{invoice.Id}",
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
                CustomerId = customerId,
                CurrencyCode = invoice.CurrencyCode,
                CustomerEmail = invoice.BillingAddress?.Email,
                CustomerName = invoice.BillingAddress?.Name,
                PaymentMethodToken = request.PaymentMethodToken,
                FormData = request.FormData,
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

            try
            {
            var result = await paymentService.ProcessPaymentAsync(processRequest, cancellationToken);

            if (!result.Success || result.ResultObject == null)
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
                    ErrorMessage = errorMessage
                });
            }

            var payment = result.ResultObject;

            var postCaptureStatus = await paymentService.GetInvoicePaymentStatusAsync(invoice.Id, cancellationToken);
            if (postCaptureStatus != InvoicePaymentStatus.Paid)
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

            logger.LogInformation(
                "Widget order ({Provider}) {OrderId} captured for invoice {InvoiceId}, PaymentId: {PaymentId}, TransactionId: {TransactionId}",
                providerAlias,
                request.OrderId,
                invoice.Id,
                payment.Id,
                payment.TransactionId);

            await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoice.Id, cancellationToken);

            var paymentMethodSaved = false;
            Guid? savedPaymentMethodId = null;
            if (shouldSavePaymentMethod
                && customerId.HasValue
                && payment.PaymentResult?.VaultedMethodDetails is { Success: true } vaultDetails)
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
                    cancellationToken);

                if (saveResult.Success)
                {
                    paymentMethodSaved = true;
                    savedPaymentMethodId = saveResult.ResultObject?.Id;
                    logger.LogInformation(
                        "Payment method saved for customer {CustomerId} with provider {Provider}",
                        customerId.Value,
                        providerAlias);
                }
                else
                {
                    logger.LogWarning(
                        "Failed to save payment method after checkout for customer {CustomerId}: {Error}",
                        customerId.Value,
                        saveResult.Messages.FirstOrDefault()?.Message);
                }
            }
            else if (shouldSavePaymentMethod)
            {
                logger.LogDebug(
                    "SavePaymentMethod requested for provider {Provider}, but no vault details were returned.",
                    providerAlias);
            }

            guardService.SetConfirmationToken(invoice.Id);
            guardService.ClearBasketCookieAndSession();

            string redirectUrl;
            if (preparedPendingVault && !savedPaymentMethodId.HasValue)
            {
                await guardService.ClearPendingVaultForPostPurchaseAsync(
                    invoice.Id,
                    releaseProvisionalHold: true,
                    CancellationToken.None);
                preparedPendingVault = false;
                redirectUrl = $"/checkout/confirmation/{invoice.Id}";
            }
            else
            {
                redirectUrl = await guardService.ResolvePostPurchaseRedirectAsync(
                    invoice.Id,
                    providerAlias,
                    savedPaymentMethodId,
                    cancellationToken);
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
            !uri.Host.EndsWith(".apple.com", StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning("Apple Pay validation rejected: invalid URL host {Url}", request.ValidationUrl);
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

    private async Task<string> GetEffectiveStoreCurrencyCodeAsync(CancellationToken cancellationToken)
    {
        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(runtime.Merchello.StoreCurrencyCode))
            {
                return runtime.Merchello.StoreCurrencyCode;
            }
        }

        return settings.Value.StoreCurrencyCode;
    }

    private async Task<(decimal Total, decimal SubTotal, decimal Shipping, decimal Tax, string Currency, int DecimalPlaces)>
        GetPresentmentAmountsAsync(
            Basket basket,
            CancellationToken cancellationToken,
            string? fallbackShippingCountryCode = null,
            string? fallbackShippingRegionCode = null)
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

        var taxableShippingStore = Math.Clamp(basket.TaxableShipping ?? basket.Shipping, 0m, basket.Shipping);
        var shippingCountryCode = !string.IsNullOrWhiteSpace(basket.ShippingAddress?.CountryCode)
            ? basket.ShippingAddress.CountryCode
            : fallbackShippingCountryCode;
        var shippingRegionCode = !string.IsNullOrWhiteSpace(basket.ShippingAddress?.CountyState?.RegionCode)
            ? basket.ShippingAddress.CountyState.RegionCode
            : fallbackShippingRegionCode;

        var (subTotal, _, shipping, tax, total) = await CalculateInvoiceParityPresentmentTotalsAsync(
            basket,
            basket.Shipping,
            taxableShippingStore,
            shippingCountryCode,
            shippingRegionCode,
            presentmentCurrency,
            storeCurrency,
            pricingRate,
            cancellationToken);

        return (total, subTotal, shipping, tax, presentmentCurrency, currencyCtx.DecimalPlaces);
    }

    private async Task<decimal> CalculateTaxableShippingStoreTotalAsync(
        IReadOnlyCollection<Core.Checkout.Strategies.Models.OrderGroup> groups,
        IReadOnlyDictionary<Guid, string> shippingSelections,
        CancellationToken cancellationToken)
    {
        var providerRatesIncludeTaxCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var taxableTotal = 0m;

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

            if (!await basketCalculationService.DoesShippingProviderIncludeTaxAsync(
                    selected.ProviderKey,
                    providerRatesIncludeTaxCache,
                    cancellationToken))
            {
                taxableTotal += selected.Cost;
            }
        }

        return taxableTotal;
    }

    /// <summary>
    /// Computes presentment-currency totals using the exact per-line-item conversion and rounding path
    /// that InvoiceService.CreateOrderFromBasketAsync uses, preventing multi-currency rounding drift
    /// between express quotes, PaymentIntents, and finalized invoices.
    /// </summary>
    private async Task<(decimal SubTotal, decimal Discount, decimal Shipping, decimal Tax, decimal Total)>
        CalculateInvoiceParityPresentmentTotalsAsync(
            Basket basket,
            decimal shippingStore,
            decimal taxableShippingStore,
            string? shippingCountryCode,
            string? shippingRegionCode,
            string presentmentCurrency,
            string storeCurrency,
            decimal? pricingRate,
            CancellationToken cancellationToken)
    {
        if (string.Equals(presentmentCurrency, storeCurrency, StringComparison.OrdinalIgnoreCase) ||
            pricingRate is null or <= 0m)
        {
            return (basket.SubTotal, basket.Discount, basket.Shipping, basket.Tax, basket.Total);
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
            return (fallbackSubTotal, fallbackDiscount, fallbackShipping, fallbackTax, fallbackTotal);
        }

        var convertedItems = new List<LineItem>(basket.LineItems.Count);
        foreach (var li in basket.LineItems)
        {
            if (li.LineItemType == LineItemType.Discount)
            {
                var discountTypeStr = li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountValueType, out var typeObj)
                    ? typeObj.UnwrapJsonElement()?.ToString()
                    : null;
                var isPercentageOrFree = string.Equals(discountTypeStr, nameof(DiscountValueType.Percentage), StringComparison.OrdinalIgnoreCase) ||
                                         string.Equals(discountTypeStr, nameof(DiscountValueType.Free), StringComparison.OrdinalIgnoreCase);

                var discountCopy = lineItemFactory.CreateDiscountForOrder(
                    li,
                    allocatedQuantity: 1,
                    originalQuantity: 1,
                    isPercentageOrFree
                        ? li.Amount
                        : currencyService.ConvertToPresentmentCurrency(li.Amount, pricingRate.Value, presentmentCurrency),
                    presentmentCurrency);
                discountCopy.Id = li.Id;
                if (!isPercentageOrFree &&
                    string.Equals(discountTypeStr, nameof(DiscountValueType.FixedAmount), StringComparison.OrdinalIgnoreCase))
                {
                    discountCopy.ExtendedData[Constants.ExtendedDataKeys.DiscountValue] =
                        Math.Abs(discountCopy.Amount).ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                convertedItems.Add(discountCopy);
            }
            else
            {
                var convertedUnitAmount = currencyService.ConvertToPresentmentCurrency(li.Amount, pricingRate.Value, presentmentCurrency);
                var itemCopy = lineItemFactory.CreateForOrder(li, li.Quantity, convertedUnitAmount, li.Cost);
                itemCopy.Id = li.Id;
                convertedItems.Add(itemCopy);
            }
        }

        var presentmentShipping = currencyService.ConvertToPresentmentCurrency(shippingStore, pricingRate.Value, presentmentCurrency);
        var presentmentTaxableShipping = currencyService.ConvertToPresentmentCurrency(taxableShippingStore, pricingRate.Value, presentmentCurrency);

        var isShippingTaxable = false;
        decimal? shippingTaxRate = basket.EffectiveShippingTaxRate;
        if (!string.IsNullOrWhiteSpace(shippingCountryCode) && presentmentTaxableShipping > 0m)
        {
            if (taxProviderManager != null)
            {
                var shipTaxConfig = await taxProviderManager.GetShippingTaxConfigurationAsync(
                    shippingCountryCode,
                    shippingRegionCode,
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
            TaxableShippingAmount = presentmentTaxableShipping,
            CurrencyCode = presentmentCurrency,
            IsShippingTaxable = isShippingTaxable,
            ShippingTaxRate = shippingTaxRate
        });

        return (calc.SubTotal, calc.Discount, presentmentShipping, calc.Tax, calc.Total);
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

    private static string ResolveAbsoluteHttpUrl(string? candidate, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(candidate) &&
            Uri.TryCreate(candidate.Trim(), UriKind.Absolute, out var uri) &&
            (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
        {
            return uri.ToString();
        }

        return fallback;
    }

    private static bool IsPostPurchaseRedirect(string? redirectUrl) =>
        !string.IsNullOrWhiteSpace(redirectUrl) &&
        redirectUrl.StartsWith("/checkout/post-purchase/", StringComparison.OrdinalIgnoreCase);
}
