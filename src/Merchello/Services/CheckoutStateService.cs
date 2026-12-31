using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.AddressLookup.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.GiftCards.Dtos;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Protocols.UCP;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Upsells.Dtos;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Media;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;

namespace Merchello.Services;

/// <summary>
/// Assembles the canonical, versioned <see cref="CheckoutStateDto"/> snapshot in a single read-safe pass.
/// </summary>
public class CheckoutStateService(
    ICheckoutService checkoutService,
    ICheckoutSessionService checkoutSessionService,
    ICheckoutDtoMapper checkoutDtoMapper,
    ICheckoutPaymentGuardService guardService,
    ICheckoutSavedPaymentService savedPaymentService,
    ICheckoutExpressPaymentService expressPaymentService,
    IStorefrontContextService storefrontContext,
    ICurrencyService currencyService,
    IDiscountService discountService,
    IAddressLookupService addressLookupService,
    AddressFactory addressFactory,
    IMemberManager memberManager,
    IOptions<CheckoutSettings> checkoutSettings,
    IOptions<MerchelloSettings> merchelloSettings,
    ILogger<CheckoutStateService> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IUpsellEngine? upsellEngine = null,
    IUpsellContextBuilder? upsellContextBuilder = null,
    IMediaService? mediaService = null,
    MediaUrlGeneratorCollection? mediaUrlGenerators = null,
    IRichTextRenderer? richTextRenderer = null,
    IMediaUrlResolver? mediaUrlResolver = null,
    ICustomerService? customerService = null,
    IGiftCardService? giftCardService = null,
    IPendingDiscountCodeService? pendingDiscountCodeService = null,
    IHttpContextAccessor? httpContextAccessor = null,
    ITaxService? taxService = null) : ICheckoutStateService
{
    private readonly CheckoutSettings _checkoutSettings = checkoutSettings.Value;
    private readonly MerchelloSettings _merchelloSettings = merchelloSettings.Value;

    /// <inheritdoc />
    public async Task<CheckoutStateDto> GetCheckoutStateAsync(
        GetCheckoutStateParameters parameters,
        CancellationToken ct = default)
    {
        var runtimeSettings = await GetRuntimeSettingsAsync(ct);
        var effectiveCheckoutSettings = runtimeSettings.Checkout;
        var effectiveMerchelloSettings = runtimeSettings.Merchello;

        var basket = parameters.PrecomputedBasket ?? await checkoutService.GetBasket(new GetBasketParameters(), ct);
        ReadShippingTaxRate(basket);
        var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
        var storefrontLocation = await storefrontContext.GetShippingLocationAsync(ct);

        // Auto-apply pending shareable discount code (/discount/{code} or ?discount=) when entering checkout
        if (basket != null && basket.LineItems.Count > 0 && pendingDiscountCodeService != null)
        {
            var pendingCountry = !string.IsNullOrWhiteSpace(basket.ShippingAddress?.CountryCode)
                ? basket.ShippingAddress.CountryCode
                : storefrontLocation.CountryCode;
            var discountedBasket = await pendingDiscountCodeService.TryApplyPendingCodeToBasketAsync(
                basket,
                pendingCountry,
                ct);
            if (discountedBasket != null)
            {
                basket = discountedBasket;
            }
        }
        var hasActiveCodeDiscounts = parameters.PrecomputedHasActiveCodeDiscounts
            ?? await discountService.HasActiveCodeDiscountsAsync(ct);
        var hasActiveGiftCards = !effectiveCheckoutSettings.HideGiftCardInputWhenUnused ||
            (giftCardService != null && await giftCardService.HasActiveGiftCardsAsync(ct));
        var addressLookupConfig = parameters.PrecomputedAddressLookupConfig
            ?? await addressLookupService.GetClientConfigAsync(null, ct);

        if (basket == null || basket.LineItems.Count == 0)
        {
            var isGuestOnlyEmpty = effectiveCheckoutSettings.GuestCheckoutPolicy == GuestCheckoutPolicy.GuestOnly;
            var emptyMember = isGuestOnlyEmpty ? null : await memberManager.GetCurrentMemberAsync();
            var isEmptyLoggedIn = emptyMember != null;
            var storeCurrencySymbol = !string.IsNullOrWhiteSpace(displayContext.StoreCurrencyCode)
                ? currencyService.GetCurrency(displayContext.StoreCurrencyCode).Symbol
                : effectiveMerchelloSettings.CurrencySymbol;
            var emptyCountry = !string.IsNullOrWhiteSpace(parameters.CountryCode)
                ? parameters.CountryCode.Trim().ToUpperInvariant()
                : storefrontLocation.CountryCode ?? effectiveMerchelloSettings.DefaultShippingCountry ?? "US";

            return new CheckoutStateDto
            {
                StateVersion = "empty",
                Basket = new CheckoutBasketDto
                {
                    IsEmpty = true,
                    Currency = displayContext.StoreCurrencyCode,
                    CurrencySymbol = storeCurrencySymbol,
                    DisplayCurrencyCode = displayContext.CurrencyCode,
                    DisplayCurrencySymbol = displayContext.CurrencySymbol,
                    ExchangeRate = displayContext.ExchangeRate
                },
                IsLoggedIn = isEmptyLoggedIn,
                MemberEmail = emptyMember?.Email,
                Email = emptyMember?.Email ?? string.Empty,
                RequireMarketingDoubleOptIn = effectiveCheckoutSettings.RequireMarketingDoubleOptIn,
                HasActiveCodeDiscounts = hasActiveCodeDiscounts,
                BillingPhoneRequired = effectiveCheckoutSettings.BillingPhoneRequired,
                GuestCheckoutPolicy = effectiveCheckoutSettings.GuestCheckoutPolicy.ToString(),
                CompanyFieldMode = effectiveCheckoutSettings.CompanyFieldMode.ToString(),
                ShowAddressTwoField = effectiveCheckoutSettings.ShowAddressTwoField,
                ShowMarketingOptIn = effectiveCheckoutSettings.ShowMarketingOptIn,
                DefaultMarketingOptIn = effectiveCheckoutSettings.DefaultMarketingOptIn,
                ShowGiftCardInput = hasActiveGiftCards,
                ShowOrderNotes = effectiveCheckoutSettings.ShowOrderNotes,
                ShowDeliveryInstructions = effectiveCheckoutSettings.ShowDeliveryInstructions,
                ShowGiftOptions = effectiveCheckoutSettings.ShowGiftOptions,
                RefundPolicyUrl = ResolvePolicyUrl(runtimeSettings.Policies.RefundPolicyUrl, "refund-policy"),
                ShippingPolicyUrl = ResolvePolicyUrl(runtimeSettings.Policies.ShippingPolicyUrl, "shipping-policy"),
                HasRefundPolicyContent = !string.IsNullOrWhiteSpace(runtimeSettings.Policies.RefundPolicyContent),
                HasShippingPolicyContent = !string.IsNullOrWhiteSpace(runtimeSettings.Policies.ShippingPolicyContent),
                IsSimpleMode = runtimeSettings.IsSimpleMode,
                DefaultCountryCode = emptyCountry,
                DefaultRegionCode = parameters.RegionCode ?? storefrontLocation.RegionCode,
                CurrencyDecimalPlaces = displayContext.DecimalPlaces,
                AddressLookup = addressLookupConfig
            };
        }

        var hasDigitalProducts = parameters.PrecomputedHasDigitalProducts
            ?? await checkoutService.BasketHasDigitalProductsAsync(
                new BasketHasDigitalProductsParameters { Basket = basket },
                ct);
        var hasSubscriptionProducts = guardService.BasketHasSubscriptionProducts(basket);
        var isGuestOnly = effectiveCheckoutSettings.GuestCheckoutPolicy == GuestCheckoutPolicy.GuestOnly
            && !hasDigitalProducts
            && !hasSubscriptionProducts;
        var currentMember = isGuestOnly ? null : await memberManager.GetCurrentMemberAsync();
        var basketOfMember = await SignedInGuest.RemoveDetailsOfSomeoneElseAsync(checkoutService, basket, currentMember?.Email, ct);
        if (basketOfMember != basket)
        {
            basket = basketOfMember;
            ReadShippingTaxRate(basket);
        }

        var session = await BasketPickup.GetSessionAsync(checkoutSessionService, basket, ct);

        // Resolve effective destination without mutating persisted session addresses
        var resolvedCountryCode = ResolveEffectiveCountry(
            parameters.CountryCode,
            session.ShippingAddress.CountryCode,
            basket.ShippingAddress?.CountryCode,
            storefrontLocation.CountryCode,
            effectiveMerchelloSettings.DefaultShippingCountry);

        var resolvedRegionCode = ResolveEffectiveRegion(
            parameters.CountryCode,
            parameters.RegionCode,
            resolvedCountryCode,
            session.ShippingAddress.CountryCode,
            session.ShippingAddress.CountyState?.RegionCode,
            basket.ShippingAddress?.CountryCode,
            basket.ShippingAddress?.CountyState?.RegionCode,
            storefrontLocation.CountryCode,
            storefrontLocation.RegionCode);

        var resolvedPostalCode = !string.IsNullOrWhiteSpace(parameters.PostalCode)
            ? parameters.PostalCode.Trim()
            : !string.IsNullOrWhiteSpace(session.ShippingAddress.PostalCode)
                ? session.ShippingAddress.PostalCode
                : basket.ShippingAddress?.PostalCode;

        var isLoggedIn = currentMember != null;
        var signedInCustomer = currentMember != null && customerService != null
            ? await customerService.GetByMemberKeyAsync(currentMember.Key, ct)
            : null;
        var validSignedInCustomer = signedInCustomer is { IsAnonymized: false } ? signedInCustomer : null;

        // Security hygiene: prune any account-applied store credit from session if user signed out or switched accounts
        var (prunedSessionGiftCards, sessionGiftCardsPruned) =
            CheckoutGiftCardHelper.PruneForeignAccountStoreCredit(session.AppliedGiftCards, validSignedInCustomer?.Id);
        if (sessionGiftCardsPruned)
        {
            session.AppliedGiftCards = prunedSessionGiftCards;
            await checkoutSessionService.SaveAppliedGiftCardsAsync(basket.Id, prunedSessionGiftCards, ct);
        }
        var requiresShipping = guardService.BasketRequiresShipping(basket);
        var isDigitalOnly = hasDigitalProducts && !requiresShipping;

        var isDraftLockedBasket = QuotedBasket.IsQuote(basket);

        List<ShippingGroupDto> shippingGroups = [];
        List<CheckoutShippingOptionDto> pickupLocations = [];
        var isPickupSession = !isDraftLockedBasket &&
            string.Equals(session.FulfillmentMode, "pickup", StringComparison.OrdinalIgnoreCase);

        if (parameters.PrecomputedShippingGroups != null)
        {
            shippingGroups = parameters.PrecomputedShippingGroups;
            pickupLocations = isDraftLockedBasket ? [] : (parameters.PrecomputedPickupLocations ?? []);
        }
        else if (requiresShipping && (!string.IsNullOrWhiteSpace(resolvedCountryCode) || isPickupSession))
        {
            var effectiveSession = isPickupSession
                ? session
                : BuildReadOnlyGroupingSession(
                    basket,
                    session,
                    resolvedCountryCode,
                    resolvedRegionCode,
                    resolvedPostalCode);

            var groupingResult = await checkoutService.GetOrderGroupsAsync(
                new GetOrderGroupsParameters
                {
                    Basket = basket,
                    Session = effectiveSession
                },
                ct);

            pickupLocations = isDraftLockedBasket
                ? []
                : checkoutDtoMapper.MapPickupLocationsToDto(
                    groupingResult.AvailablePickupLocations,
                    displayContext);

            if (groupingResult.Groups.Count > 0)
            {
                shippingGroups = checkoutDtoMapper.MapOrderGroupsToDto(
                    groupingResult,
                    session.SelectedShippingOptions,
                    displayContext.ForQuote(basket),
                    basket.EffectiveShippingTaxRate,
                    session.SelectedDeliveryDates);
            }

            if (groupingResult.Errors.Count > 0)
            {
                foreach (var error in groupingResult.Errors)
                {
                    if (basket.Errors.Any(e => string.Equals(e.Message, error, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    var isStockError = groupingResult.StockErrors.Contains(error);
                    basket.Errors.Add(new BasketError
                    {
                        Message = error,
                        IsShippingError = !isStockError,
                        IsStockError = isStockError
                    });
                }
            }
        }

        var basketDto = await checkoutDtoMapper.MapBasketToDtoAsync(basket, displayContext, ct);
        if (isDraftLockedBasket)
        {
            await checkoutSessionService.SaveQuotePageShownAsync(basket.Id, ct);
        }

        var shownBilling = HasAnyAddressContent(session.BillingAddress) ? session.BillingAddress : basket.BillingAddress;
        var shownDelivery = HasAnyAddressContent(session.ShippingAddress) ? session.ShippingAddress : basket.ShippingAddress;
        var billingAddress = checkoutDtoMapper.MapAddressToDto(shownBilling);
        var shippingAddress = checkoutDtoMapper.MapAddressToDto(shownDelivery);

        var resolvedEmail = !string.IsNullOrWhiteSpace(currentMember?.Email)
            ? currentMember.Email
            : !string.IsNullOrWhiteSpace(session.BillingAddress.Email)
                ? session.BillingAddress.Email
                : basket.BillingAddress.Email ?? string.Empty;

        IReadOnlyCollection<PaymentMethodDto> paymentMethods = [];
        List<StorefrontSavedMethodDto> savedPaymentMethods = [];
        var canSavePaymentMethods = false;
        ExpressCheckoutConfigDto? expressConfig = null;

        if (parameters.IncludePaymentOptions)
        {
            var paymentOptionsResult = await savedPaymentService.GetPaymentOptionsAsync(ct);
            if (paymentOptionsResult.Payload is CheckoutPaymentOptionsDto paymentOptions)
            {
                paymentMethods = paymentOptions.Providers;
                var feeTaxRates = basketDto.DisplayPricesIncTax
                    ? await GetPaymentFeeTaxRatesAsync(
                        paymentMethods, basket, effectiveMerchelloSettings.TaxCalculationSource, resolvedCountryCode, resolvedRegionCode, ct)
                    : [];
                PopulatePaymentMethodFeeLabels(paymentMethods, basket, displayContext, feeTaxRates);
                savedPaymentMethods = isGuestOnly ? [] : paymentOptions.SavedPaymentMethods;
                canSavePaymentMethods = !isGuestOnly && paymentOptions.CanSavePaymentMethods;
            }

            if (parameters.PrecomputedExpressConfig != null)
            {
                expressConfig = parameters.PrecomputedExpressConfig;
            }
            else
            {
                try
                {
                    expressConfig = await expressPaymentService.BuildExpressConfigFromBasketAsync(basket, ct);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to build express checkout config for checkout state on basket {BasketId}", basket.Id);
                }
            }
        }

        var upsells = parameters.IncludeUpsells
            ? await BuildCheckoutUpsellsAsync(basket, displayContext, resolvedCountryCode, resolvedRegionCode, ct)
            : new CheckoutUpsellsDto();

        // Gift card session items store AppliedAmount and AvailableBalance in presentment currency (matching CurrencyCode).
        // Filter to the active display currency, clamp in presentment currency against basketDto.DisplayTotal,
        // and never multiply already-presentment gift card amounts by displayContext.ExchangeRate.
        var appliedGiftCards = new List<AppliedGiftCardDto>();
        decimal displayGiftCardTotal = 0m;
        var presentmentCurrency = displayContext.CurrencyCode;
        var remainingDisplay = Math.Max(0m, basketDto.DisplayTotal);
        foreach (var gc in session.AppliedGiftCards)
        {
            if (!string.Equals(gc.CurrencyCode, presentmentCurrency, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var uncapped = gc.MaxApplyAmount.HasValue && gc.MaxApplyAmount.Value > 0m
                ? Math.Min(gc.MaxApplyAmount.Value, gc.AvailableBalance)
                : (gc.AvailableBalance > 0m ? gc.AvailableBalance : gc.AppliedAmount);
            var effectiveApply = currencyService.Round(Math.Min(Math.Max(0m, uncapped), remainingDisplay), presentmentCurrency);
            remainingDisplay = Math.Max(0m, currencyService.Round(remainingDisplay - effectiveApply, presentmentCurrency));
            displayGiftCardTotal = currencyService.Round(displayGiftCardTotal + effectiveApply, presentmentCurrency);

            var displayAvailable = currencyService.Round(Math.Max(0m, gc.AvailableBalance), presentmentCurrency);
            appliedGiftCards.Add(new AppliedGiftCardDto
            {
                GiftCardId = gc.GiftCardId,
                MaskedCode = gc.MaskedCode,
                CurrencyCode = gc.CurrencyCode,
                CardType = gc.CardType,
                AppliedAmount = effectiveApply,
                FormattedAppliedAmount = currencyService.FormatWithSymbol(effectiveApply, displayContext.CurrencySymbol, displayContext.DecimalPlaces),
                AvailableBalance = displayAvailable,
                FormattedAvailableBalance = currencyService.FormatWithSymbol(displayAvailable, displayContext.CurrencySymbol, displayContext.DecimalPlaces)
            });
        }

        var displayRemainingDue = Math.Max(0m, currencyService.Round(basketDto.DisplayTotal - displayGiftCardTotal, presentmentCurrency));
        var isFullyCoveredByGiftCards = appliedGiftCards.Count > 0 && displayRemainingDue <= 0m;

        AvailableStoreCreditDto? availableStoreCredit = null;
        if (!isGuestOnly && validSignedInCustomer != null && giftCardService != null)
        {
            var storeCreditCards = await giftCardService.GetAvailableStoreCreditForCustomerAsync(
                validSignedInCustomer.Id,
                presentmentCurrency,
                ct);
            availableStoreCredit = CheckoutGiftCardHelper.BuildAvailableStoreCreditSummary(
                storeCreditCards,
                appliedGiftCards,
                basket,
                basketDto.DisplayTotal,
                displayContext,
                currencyService,
                hasSubscriptionProducts);
        }

        var stateVersion = ComputeStateVersion(
            basket,
            session,
            displayContext,
            resolvedCountryCode,
            resolvedRegionCode,
            resolvedPostalCode,
            isLoggedIn,
            availableStoreCredit?.TotalBalance ?? 0m);

        var resolvedAcceptsMarketing = session.AcceptsMarketing;
        if (session.HasExplicitMarketingPreference != true && !session.AcceptsMarketing)
        {
            if (validSignedInCustomer != null)
            {
                resolvedAcceptsMarketing = validSignedInCustomer.AcceptsMarketing;
            }
            else if (effectiveCheckoutSettings.ShowMarketingOptIn && effectiveCheckoutSettings.DefaultMarketingOptIn)
            {
                resolvedAcceptsMarketing = true;
            }
        }

        if (!effectiveCheckoutSettings.ShowMarketingOptIn && session.HasExplicitMarketingPreference != true && currentMember == null)
        {
            resolvedAcceptsMarketing = false;
        }

        var resolvedCustomerNote = !string.IsNullOrWhiteSpace(session.CustomerNote)
            ? session.CustomerNote
            : basket.CustomerNote;
        var resolvedDeliveryInstructions = !string.IsNullOrWhiteSpace(session.DeliveryInstructions)
            ? session.DeliveryInstructions
            : basket.DeliveryInstructions;
        var resolvedIsGift = session.IsGift || basket.IsGift;
        var resolvedGiftMessage = resolvedIsGift
            ? (!string.IsNullOrWhiteSpace(session.GiftMessage) ? session.GiftMessage : basket.GiftMessage)
            : null;
        var showGiftCardInput = !effectiveCheckoutSettings.HideGiftCardInputWhenUnused ||
                                hasActiveGiftCards ||
                                appliedGiftCards.Count > 0;

        return new CheckoutStateDto
        {
            StateVersion = stateVersion,
            Basket = basketDto,
            ShippingGroups = shippingGroups,
            SelectedShippingOptions = new Dictionary<Guid, string>(session.SelectedShippingOptions),
            SelectedDeliveryDates = new Dictionary<Guid, DateTime>(session.SelectedDeliveryDates),
            BillingAddress = billingAddress,
            ShippingAddress = shippingAddress,
            ShippingSameAsBilling = BillingAddressBox.IsTicked(session, shownBilling, shownDelivery),
            Email = resolvedEmail,
            AcceptsMarketing = resolvedAcceptsMarketing,
            RequireMarketingDoubleOptIn = effectiveCheckoutSettings.RequireMarketingDoubleOptIn,
            CurrentStep = session.CurrentStep.ToString(),
            HasDigitalProducts = hasDigitalProducts,
            RequiresShipping = requiresShipping,
            IsDigitalOnly = isDigitalOnly,
            IsAgentCheckout = AgentBasket.IsAgentBasket(basket),
            IsLoggedIn = isLoggedIn,
            MemberEmail = currentMember?.Email,
            HasActiveCodeDiscounts = hasActiveCodeDiscounts,
            BillingPhoneRequired = effectiveCheckoutSettings.BillingPhoneRequired,
            IsSimpleMode = runtimeSettings.IsSimpleMode,
            DefaultCountryCode = resolvedCountryCode,
            DefaultRegionCode = resolvedRegionCode,
            CurrencyDecimalPlaces = displayContext.DecimalPlaces,
            PaymentMethods = paymentMethods,
            SelectedPaymentProviderAlias = session.SelectedPaymentProviderAlias,
            SelectedPaymentMethodAlias = session.SelectedPaymentMethodAlias,
            SavedPaymentMethods = savedPaymentMethods,
            CanSavePaymentMethods = canSavePaymentMethods,
            ExpressConfig = expressConfig,
            AddressLookup = addressLookupConfig,
            Upsells = upsells,
            AppliedGiftCards = appliedGiftCards,
            GiftCardTotal = displayGiftCardTotal,
            FormattedGiftCardTotal = currencyService.FormatWithSymbol(displayGiftCardTotal, displayContext.CurrencySymbol, displayContext.DecimalPlaces),
            RemainingBalanceDue = displayRemainingDue,
            FormattedRemainingBalanceDue = currencyService.FormatWithSymbol(displayRemainingDue, displayContext.CurrencySymbol, displayContext.DecimalPlaces),
            IsFullyCoveredByGiftCards = isFullyCoveredByGiftCards,
            AvailableStoreCredit = availableStoreCredit,
            CustomerNote = resolvedCustomerNote,
            DeliveryInstructions = resolvedDeliveryInstructions,
            IsGift = resolvedIsGift,
            GiftMessage = resolvedGiftMessage,
            GuestCheckoutPolicy = effectiveCheckoutSettings.GuestCheckoutPolicy.ToString(),
            CompanyFieldMode = effectiveCheckoutSettings.CompanyFieldMode.ToString(),
            ShowAddressTwoField = effectiveCheckoutSettings.ShowAddressTwoField,
            ShowMarketingOptIn = effectiveCheckoutSettings.ShowMarketingOptIn,
            DefaultMarketingOptIn = effectiveCheckoutSettings.DefaultMarketingOptIn,
            ShowGiftCardInput = showGiftCardInput,
            ShowOrderNotes = effectiveCheckoutSettings.ShowOrderNotes,
            ShowDeliveryInstructions = effectiveCheckoutSettings.ShowDeliveryInstructions,
            ShowGiftOptions = effectiveCheckoutSettings.ShowGiftOptions,
            RefundPolicyUrl = ResolvePolicyUrl(runtimeSettings.Policies.RefundPolicyUrl, "refund-policy"),
            ShippingPolicyUrl = ResolvePolicyUrl(runtimeSettings.Policies.ShippingPolicyUrl, "shipping-policy"),
            HasRefundPolicyContent = !string.IsNullOrWhiteSpace(runtimeSettings.Policies.RefundPolicyContent),
            HasShippingPolicyContent = !string.IsNullOrWhiteSpace(runtimeSettings.Policies.ShippingPolicyContent),
            FulfillmentMode = isPickupSession ? "pickup" : "ship",
            HasPickupLocations = requiresShipping && pickupLocations.Count > 0,
            SelectedPickupWarehouseId = isPickupSession ? session.SelectedPickupWarehouseId : null,
            PickupLocations = requiresShipping ? pickupLocations : []
        };
    }

    private static void ReadShippingTaxRate(Basket? basket)
    {
        if (basket is { EffectiveShippingTaxRate: null } &&
            basket.GetProtectedExtendedData().TryGetValue(Core.Constants.ExtendedDataKeys.EffectiveShippingTaxRate, out var storedRate) &&
            decimal.TryParse(storedRate, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var rate))
        {
            basket.EffectiveShippingTaxRate = rate;
        }
    }

    private string? ResolvePolicyUrl(string? configuredUrl, string defaultCheckoutSuffix)
    {
        if (string.IsNullOrWhiteSpace(configuredUrl))
        {
            return configuredUrl;
        }

        var trimmed = configuredUrl.Trim();
        var defaultPath = $"/checkout/{defaultCheckoutSuffix}";
        if (string.Equals(trimmed, defaultPath, StringComparison.OrdinalIgnoreCase))
        {
            return StoreRoutingHelper.BuildCheckoutUrl(httpContextAccessor?.HttpContext, defaultCheckoutSuffix);
        }

        return trimmed;
    }

    /// <summary>
    /// The tax rate of each tax group used by a payment method fee. Empty for a tax-exempt buyer.
    /// </summary>
    private async Task<Dictionary<Guid, decimal>> GetPaymentFeeTaxRatesAsync(
        IReadOnlyCollection<PaymentMethodDto> methods,
        Basket basket,
        TaxCalculationSource taxSource,
        string? countryCode,
        string? regionCode,
        CancellationToken ct)
    {
        Dictionary<Guid, decimal> rates = [];
        if (BasketTaxExemption.IsExempt(basket))
        {
            return rates;
        }

        foreach (var taxGroupId in methods
                     .Where(m => m.FeeType != PaymentFeeType.None && m.FeeTaxGroupId is { } id && id != Guid.Empty)
                     .Select(m => m.FeeTaxGroupId!.Value)
                     .Distinct())
        {
            if (taxSource == TaxCalculationSource.Origin)
            {
                // The basket's lines already hold the rates of the warehouse's country
                rates[taxGroupId] = basket.LineItems.FirstOrDefault(li => li.IsTaxable && li.TaxGroupId == taxGroupId)?.TaxRate ?? 0m;
            }
            else if (taxService != null && !string.IsNullOrWhiteSpace(countryCode))
            {
                rates[taxGroupId] = await taxService.GetApplicableRateAsync(taxGroupId, countryCode, regionCode, ct);
            }
        }

        return rates;
    }

    private void PopulatePaymentMethodFeeLabels(
        IReadOnlyCollection<PaymentMethodDto> methods,
        Basket basket,
        StorefrontDisplayContext displayContext,
        Dictionary<Guid, decimal> feeTaxRates)
    {
        var baseStoreTotal = Math.Max(0m, basket.Total - (basket.PaymentFee ?? 0m) - basket.ResolvePaymentFeeTax());
        foreach (var method in methods)
        {
            if (method.FeeType == PaymentFeeType.None || !method.FeeAmount.HasValue || method.FeeAmount.Value <= 0m)
            {
                method.DisplayFeeAmount = null;
                method.FormattedFeeLabel = null;
                continue;
            }

            // The same amount as the fee row in the summary once the method is chosen
            var taxRate = feeTaxRates.GetValueOrDefault(method.FeeTaxGroupId ?? Guid.Empty);
            if (method.FeeType == PaymentFeeType.FixedAmount)
            {
                var displayFee = PaymentFeeDisplayExtensions.GetDisplayPaymentFee(
                    method.FeeAmount.Value, taxRate, displayContext, currencyService);
                method.DisplayFeeAmount = displayFee;
                var formatted = currencyService.FormatWithSymbol(
                    displayFee,
                    displayContext.CurrencySymbol,
                    displayContext.DecimalPlaces);
                method.FormattedFeeLabel = $"+{formatted} fee";
            }
            else if (method.FeeType == PaymentFeeType.Percentage)
            {
                var estimatedStoreFee = baseStoreTotal > 0m
                    ? baseStoreTotal * (method.FeeAmount.Value / 100m)
                    : 0m;
                var displayFee = PaymentFeeDisplayExtensions.GetDisplayPaymentFee(
                    estimatedStoreFee, taxRate, displayContext, currencyService);
                method.DisplayFeeAmount = displayFee;
                var pct = method.FeeAmount.Value.ToString("0.##", CultureInfo.InvariantCulture);
                method.FormattedFeeLabel = displayFee > 0m
                    ? $"+{currencyService.FormatWithSymbol(displayFee, displayContext.CurrencySymbol, displayContext.DecimalPlaces)} ({pct}% fee)"
                    : $"+{pct}% fee";
            }
        }
    }

    private CheckoutSession BuildReadOnlyGroupingSession(
        Basket basket,
        CheckoutSession session,
        string countryCode,
        string? regionCode,
        string? postalCode)
    {
        var sameDestination =
            string.Equals(session.ShippingAddress.CountryCode, countryCode, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(session.ShippingAddress.CountyState?.RegionCode, regionCode, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(session.ShippingAddress.PostalCode, postalCode, StringComparison.OrdinalIgnoreCase);

        if (sameDestination)
        {
            return session;
        }

        var previewAddress = addressFactory.CreateAddress(
            name: session.ShippingAddress.Name ?? string.Empty,
            addressOne: session.ShippingAddress.AddressOne ?? string.Empty,
            addressTwo: session.ShippingAddress.AddressTwo,
            townCity: session.ShippingAddress.TownCity ?? string.Empty,
            postalCode: postalCode ?? string.Empty,
            countryCode: countryCode,
            countyState: regionCode,
            regionCode: regionCode,
            phone: session.ShippingAddress.Phone,
            email: session.BillingAddress.Email);

        return new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = session.BillingAddress,
            ShippingAddress = previewAddress,
            ShippingSameAsBilling = session.ShippingSameAsBilling,
            AcceptsMarketing = session.AcceptsMarketing,
            CurrentStep = session.CurrentStep,
            FulfillmentMode = session.FulfillmentMode,
            SelectedPickupWarehouseId = session.SelectedPickupWarehouseId,
            SelectedShippingOptions = new Dictionary<Guid, string>(session.SelectedShippingOptions),
            SelectedDeliveryDates = new Dictionary<Guid, DateTime>(session.SelectedDeliveryDates),
            QuotedShippingCosts = new Dictionary<Guid, QuotedShippingCost>(session.QuotedShippingCosts)
        };
    }

    private async Task<CheckoutUpsellsDto> BuildCheckoutUpsellsAsync(
        Basket basket,
        StorefrontDisplayContext displayContext,
        string countryCode,
        string? regionCode,
        CancellationToken ct)
    {
        var result = new CheckoutUpsellsDto();
        if (upsellEngine == null || upsellContextBuilder == null)
        {
            return result;
        }

        try
        {
            var lineItems = await upsellContextBuilder.BuildLineItemsAsync(basket.LineItems, ct);
            if (lineItems.Count == 0)
            {
                return result;
            }

            var upsellDisplayContext = displayContext with
            {
                TaxCountryCode = countryCode,
                TaxRegionCode = regionCode
            };

            var context = new UpsellContext
            {
                CustomerId = basket.CustomerId,
                BasketId = basket.Id,
                MarketId = basket.MarketId,
                Location = UpsellDisplayLocation.Checkout,
                CountryCode = countryCode,
                RegionCode = regionCode,
                DisplayContext = upsellDisplayContext,
                LineItems = lineItems
            };

            var suggestions = await upsellEngine.GetSuggestionsForLocationAsync(
                context,
                UpsellDisplayLocation.Checkout,
                ct);

            var impressionsToTrack = new List<UpsellImpressionRecord>();
            foreach (var suggestion in suggestions)
            {
                var dto = await MapUpsellSuggestionToDtoAsync(suggestion);
                var isRenderedMode = false;
                switch (suggestion.CheckoutMode)
                {
                    case CheckoutUpsellMode.Inline:
                        result.Inline.Add(dto);
                        isRenderedMode = true;
                        break;
                    case CheckoutUpsellMode.Interstitial:
                        result.Interstitial.Add(dto);
                        isRenderedMode = true;
                        break;
                    case CheckoutUpsellMode.OrderBump:
                        result.OrderBump.Add(dto);
                        isRenderedMode = true;
                        break;
                }

                if (isRenderedMode && suggestion.Products.Count > 0)
                {
                    var allProductIds = suggestion.Products
                        .SelectMany(p => p.Variants is { Count: > 0 }
                            ? p.Variants.Select(v => v.ProductId).Prepend(p.ProductId)
                            : [p.ProductId])
                        .Where(id => id != Guid.Empty)
                        .Distinct()
                        .ToList();

                    if (allProductIds.Count > 0)
                    {
                        impressionsToTrack.Add(new UpsellImpressionRecord
                        {
                            UpsellRuleId = suggestion.UpsellRuleId,
                            DisplayLocation = UpsellDisplayLocation.Checkout,
                            ProductIds = allProductIds,
                            Timestamp = DateTime.UtcNow
                        });
                    }
                }
            }

            if (impressionsToTrack.Count > 0 && basket.Id != Guid.Empty)
            {
                await checkoutSessionService.AddUpsellImpressionsAsync(
                    new AddUpsellImpressionsParameters
                    {
                        BasketId = basket.Id,
                        Impressions = impressionsToTrack
                    },
                    ct);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to load checkout upsells for basket {BasketId}", basket.Id);
        }

        return result;
    }

    private async Task<UpsellSuggestionDto> MapUpsellSuggestionToDtoAsync(UpsellSuggestion suggestion)
    {
        var products = new List<UpsellProductDto>(suggestion.Products.Count);
        foreach (var product in suggestion.Products)
        {
            var renderedDescription = richTextRenderer != null
                ? (await richTextRenderer.RenderAsync(product.Description))?.ToHtmlString() ?? string.Empty
                : product.Description ?? string.Empty;

            products.Add(new UpsellProductDto
            {
                ProductId = product.ProductId,
                ProductRootId = product.ProductRootId,
                Name = product.Name,
                Description = renderedDescription,
                Sku = product.Sku,
                Price = product.Price,
                FormattedPrice = product.FormattedPrice,
                PriceIncludesTax = product.PriceIncludesTax,
                TaxRate = product.TaxRate,
                TaxAmount = product.TaxAmount,
                FormattedTaxAmount = product.FormattedTaxAmount,
                OnSale = product.OnSale,
                PreviousPrice = product.PreviousPrice,
                FormattedPreviousPrice = product.FormattedPreviousPrice,
                Url = product.Url,
                ImageUrl = ResolveFirstImageUrl(product.Images),
                ProductTypeName = product.ProductTypeName,
                AvailableForPurchase = product.AvailableForPurchase,
                HasVariants = product.HasVariants,
                Variants = product.Variants?.Select(v => new UpsellVariantDto
                {
                    ProductId = v.ProductId,
                    Name = v.Name,
                    Sku = v.Sku,
                    Price = v.Price,
                    FormattedPrice = v.FormattedPrice,
                    AvailableForPurchase = v.AvailableForPurchase
                }).ToList()
            });
        }

        return new UpsellSuggestionDto
        {
            UpsellRuleId = suggestion.UpsellRuleId,
            Heading = suggestion.Heading,
            Message = suggestion.Message,
            CheckoutMode = suggestion.CheckoutMode,
            DefaultChecked = suggestion.DefaultChecked,
            DisplayStyles = suggestion.DisplayStyles,
            Products = products
        };
    }

    private string? ResolveFirstImageUrl(List<string> images)
    {
        foreach (var image in images)
        {
            if (string.IsNullOrWhiteSpace(image)) continue;
            if (image.StartsWith('/') || image.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                return image;
            }

            if (mediaUrlResolver != null)
            {
                var resolved = mediaUrlResolver.ResolveMediaUrl(image);
                if (!string.IsNullOrWhiteSpace(resolved))
                {
                    return resolved;
                }
            }

            if (mediaService != null && mediaUrlGenerators != null && Guid.TryParse(image, out var mediaKey))
            {
                var media = mediaService.GetById(mediaKey);
                if (media != null &&
                    mediaUrlGenerators.TryGetMediaPath(media.ContentType.Alias, media.GetValue<string>("umbracoFile"), out var mediaPath))
                {
                    return mediaPath;
                }
            }
        }

        return null;
    }

    private static bool HasAnyAddressContent(Core.Locality.Models.Address? address) =>
        address != null && (
            !string.IsNullOrWhiteSpace(address.Name) ||
            !string.IsNullOrWhiteSpace(address.AddressOne) ||
            !string.IsNullOrWhiteSpace(address.TownCity) ||
            !string.IsNullOrWhiteSpace(address.PostalCode) ||
            !string.IsNullOrWhiteSpace(address.CountryCode));

    private async Task<MerchelloStoreRuntimeSettings> GetRuntimeSettingsAsync(CancellationToken ct)
    {
        if (storeSettingsService == null)
        {
            return new MerchelloStoreRuntimeSettings
            {
                Checkout = _checkoutSettings,
                Merchello = _merchelloSettings
            };
        }

        return await storeSettingsService.GetRuntimeSettingsAsync(ct);
    }

    private static string ResolveEffectiveCountry(
        string? queryCountry,
        string? sessionCountry,
        string? basketCountry,
        string? storefrontCountry,
        string? defaultCountry)
    {
        var candidate = !string.IsNullOrWhiteSpace(queryCountry) ? queryCountry
            : !string.IsNullOrWhiteSpace(sessionCountry) ? sessionCountry
            : !string.IsNullOrWhiteSpace(basketCountry) ? basketCountry
            : !string.IsNullOrWhiteSpace(storefrontCountry) ? storefrontCountry
            : defaultCountry;

        return string.IsNullOrWhiteSpace(candidate)
            ? "US"
            : candidate.Trim().ToUpperInvariant();
    }

    private static string? ResolveEffectiveRegion(
        string? queryCountry,
        string? queryRegion,
        string resolvedCountry,
        string? sessionCountry,
        string? sessionRegion,
        string? basketCountry,
        string? basketRegion,
        string? storefrontCountry,
        string? storefrontRegion)
    {
        if (!string.IsNullOrWhiteSpace(queryRegion))
        {
            return queryRegion.Trim().ToUpperInvariant();
        }

        if (!string.IsNullOrWhiteSpace(queryCountry))
        {
            return null;
        }

        if (string.Equals(sessionCountry, resolvedCountry, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(sessionRegion))
        {
            return sessionRegion.Trim().ToUpperInvariant();
        }

        if (string.Equals(basketCountry, resolvedCountry, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(basketRegion))
        {
            return basketRegion.Trim().ToUpperInvariant();
        }

        if (string.Equals(storefrontCountry, resolvedCountry, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(storefrontRegion))
        {
            return storefrontRegion.Trim().ToUpperInvariant();
        }

        return null;
    }

    private static string ComputeStateVersion(
        Basket basket,
        CheckoutSession session,
        StorefrontDisplayContext displayContext,
        string countryCode,
        string? regionCode,
        string? postalCode,
        bool isLoggedIn,
        decimal availableStoreCreditBalance = 0m)
    {
        var sb = new StringBuilder(256);
        sb.Append(basket.Id.ToString("N")).Append('|')
            .Append(basket.ConcurrencyStamp).Append('|')
            .Append(basket.SubTotal.ToString(CultureInfo.InvariantCulture)).Append('|')
            .Append(basket.Discount.ToString(CultureInfo.InvariantCulture)).Append('|')
            .Append(basket.Shipping.ToString(CultureInfo.InvariantCulture)).Append('|')
            .Append(basket.Tax.ToString(CultureInfo.InvariantCulture)).Append('|')
            .Append(basket.Total.ToString(CultureInfo.InvariantCulture)).Append('|')
            .Append(countryCode).Append('|')
            .Append(regionCode ?? string.Empty).Append('|')
            .Append(postalCode ?? string.Empty).Append('|')
            .Append(displayContext.CurrencyCode).Append('|')
            .Append(displayContext.ExchangeRate.ToString(CultureInfo.InvariantCulture)).Append('|')
            .Append(displayContext.DisplayPricesIncTax ? '1' : '0').Append('|')
            .Append(isLoggedIn ? '1' : '0').Append('|');

        foreach (var li in basket.LineItems.OrderBy(l => l.Id))
        {
            sb.Append(li.Id.ToString("N")).Append(':')
                .Append(li.Quantity).Append(':')
                .Append(li.Amount.ToString(CultureInfo.InvariantCulture)).Append(';');
        }

        sb.Append('|');
        foreach (var sel in session.SelectedShippingOptions.OrderBy(kvp => kvp.Key))
        {
            sb.Append(sel.Key.ToString("N")).Append('=').Append(sel.Value).Append(';');
        }

        sb.Append('|');
        foreach (var dt in session.SelectedDeliveryDates.OrderBy(kvp => kvp.Key))
        {
            sb.Append(dt.Key.ToString("N")).Append('=').Append(dt.Value.ToString("O", CultureInfo.InvariantCulture)).Append(';');
        }

        sb.Append('|');
        foreach (var gc in session.AppliedGiftCards.OrderBy(g => g.GiftCardId))
        {
            sb.Append(gc.GiftCardId.ToString("N")).Append('=').Append(gc.AppliedAmount.ToString(CultureInfo.InvariantCulture)).Append(';');
        }

        sb.Append('|')
            .Append(session.CustomerNote ?? basket.CustomerNote ?? string.Empty).Append('|')
            .Append(session.DeliveryInstructions ?? basket.DeliveryInstructions ?? string.Empty).Append('|')
            .Append((session.IsGift || basket.IsGift) ? '1' : '0').Append('|')
            .Append(session.GiftMessage ?? basket.GiftMessage ?? string.Empty).Append('|')
            .Append(session.FulfillmentMode ?? "ship").Append('|')
            .Append(session.SelectedPickupWarehouseId?.ToString("N") ?? string.Empty).Append('|')
            .Append(availableStoreCreditBalance.ToString(CultureInfo.InvariantCulture));

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }
}
