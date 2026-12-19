using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Payments;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Security;

namespace Merchello.Services;

/// <summary>
/// Orchestrates saved/vaulted checkout payment options and charges for authenticated customers.
/// </summary>
public class CheckoutSavedPaymentService(
    IPaymentProviderManager providerManager,
    IPaymentService paymentService,
    ISavedPaymentMethodService savedPaymentMethodService,
    IInvoiceService invoiceService,
    ICheckoutService checkoutService,
    ICustomerService customerService,
    IMemberManager memberManager,
    ICheckoutPaymentGuardService guardService,
    ILogger<CheckoutSavedPaymentService> logger,
    ICheckoutSessionService? checkoutSessionService = null,
    IStorefrontContextService? storefrontContextService = null,
    IGiftCardService? giftCardService = null,
    ICurrencyService? currencyService = null,
    ICheckoutDiscountService? checkoutDiscountService = null,
    IHttpContextAccessor? httpContextAccessor = null) : ICheckoutSavedPaymentService
{
    private static readonly SemaphoreSlim[] SavedCheckoutBasketLocks =
        Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static readonly SemaphoreSlim[] SavedCheckoutInvoiceLocks =
        Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static SemaphoreSlim GetSavedCheckoutBasketLock(Guid basketId) =>
        SavedCheckoutBasketLocks[(basketId.GetHashCode() & int.MaxValue) % SavedCheckoutBasketLocks.Length];

    private static SemaphoreSlim GetSavedCheckoutInvoiceLock(Guid invoiceId) =>
        SavedCheckoutInvoiceLocks[(invoiceId.GetHashCode() & int.MaxValue) % SavedCheckoutInvoiceLocks.Length];

    /// <inheritdoc />
    public async Task<CheckoutApiResult> GetPaymentOptionsAsync(CancellationToken cancellationToken = default)
    {
        var result = new CheckoutPaymentOptionsDto();

        var methods = await providerManager.GetCheckoutPaymentMethodsAsync(cancellationToken);
        var providers = await providerManager.GetEnabledProvidersAsync(cancellationToken);
        var currentBasket = await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken);
        var hasSubscriptions = guardService.BasketHasSubscriptionProducts(currentBasket);

        HashSet<string>? eligibleSubscriptionProviders = null;
        if (hasSubscriptions)
        {
            eligibleSubscriptionProviders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var provider in providers)
            {
                if (guardService.ProviderSupportsSubscriptions(provider) &&
                    await guardService.ValidateSubscriptionProviderForProductsAsync(provider, currentBasket, invoice: null, cancellationToken) == null)
                {
                    eligibleSubscriptionProviders.Add(provider.Metadata.Alias);
                }
            }
        }

        var filteredMethods = methods.Where(m =>
        {
            if (!hasSubscriptions)
            {
                return true;
            }

            return eligibleSubscriptionProviders!.Contains(m.ProviderAlias);
        }).ToList();

        foreach (var method in filteredMethods.Where(m => m.IconMediaKey.HasValue))
        {
            method.IconMediaUrl = guardService.ResolveMediaUrl(method.IconMediaKey!.Value);
        }

        var isGuestOnly = await guardService.IsGuestOnlyCheckoutAsync(
            currentBasket,
            cancellationToken: cancellationToken);

        result.Providers = filteredMethods;
        result.CanSavePaymentMethods = !isGuestOnly && filteredMethods.Any(m => m.SupportsVaulting);

        var member = isGuestOnly ? null : await memberManager.GetCurrentMemberAsync();
        if (member != null)
        {
            var customer = await customerService.GetByMemberKeyAsync(member.Key, cancellationToken);
            if (customer != null)
            {
                var savedMethods = await savedPaymentMethodService.GetCustomerPaymentMethodsAsync(
                    customer.Id,
                    cancellationToken);

                foreach (var method in savedMethods)
                {
                    var provider = providers.FirstOrDefault(p =>
                        p.Metadata.Alias.Equals(method.ProviderAlias, StringComparison.OrdinalIgnoreCase));

                    if (provider?.Metadata.SupportsVaultedPayments != true
                        || provider.Setting?.IsVaultingEnabled != true)
                    {
                        continue;
                    }

                    if (hasSubscriptions && !eligibleSubscriptionProviders!.Contains(provider.Metadata.Alias))
                    {
                        continue;
                    }

                    result.SavedPaymentMethods.Add(new StorefrontSavedMethodDto
                    {
                        Id = method.Id,
                        ProviderAlias = method.ProviderAlias,
                        MethodType = method.MethodType,
                        CardBrand = method.CardBrand,
                        Last4 = method.Last4,
                        ExpiryFormatted = FormatExpiry(method.ExpiryMonth, method.ExpiryYear),
                        IsExpired = IsExpired(method.ExpiryMonth, method.ExpiryYear),
                        DisplayLabel = method.DisplayLabel,
                        IsDefault = method.IsDefault,
                        IconHtml = provider.Metadata.IconHtml
                    });
                }
            }
        }

        return CheckoutApiResult.Ok(result);
    }

    /// <inheritdoc />
    public async Task<CheckoutApiResult> ProcessSavedPaymentAsync(
        ProcessSavedPaymentMethodDto request,
        CancellationToken cancellationToken = default)
    {
        var member = await memberManager.GetCurrentMemberAsync();
        if (member == null)
        {
            return CheckoutApiResult.Unauthorized(new ProcessPaymentResultDto
            {
                Success = false,
                ErrorMessage = "Please sign in to use a saved payment method."
            });
        }

        var customer = await customerService.GetByMemberKeyAsync(member.Key, cancellationToken);
        if (customer == null)
        {
            return CheckoutApiResult.Unauthorized(new ProcessPaymentResultDto
            {
                Success = false,
                ErrorMessage = "Customer account not found."
            });
        }

        var savedMethod = await savedPaymentMethodService.GetPaymentMethodAsync(
            request.SavedPaymentMethodId,
            cancellationToken);

        if (savedMethod == null)
        {
            return CheckoutApiResult.NotFound(new ProcessPaymentResultDto
            {
                Success = false,
                ErrorMessage = "Saved payment method not found."
            });
        }

        if (savedMethod.CustomerId != customer.Id)
        {
            return CheckoutApiResult.Forbidden(new ProcessPaymentResultDto
            {
                Success = false,
                ErrorMessage = "You do not have permission to use this payment method."
            });
        }

        if (IsExpired(savedMethod.ExpiryMonth, savedMethod.ExpiryYear))
        {
            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                ErrorMessage = "This payment method has expired. Please use a different payment method."
            });
        }

        var currentBasket = await checkoutService.GetBasket(
            new GetBasketParameters(),
            cancellationToken);

        var savedProvider = await providerManager.GetProviderAsync(
            savedMethod.ProviderAlias,
            requireEnabled: true,
            cancellationToken);
        if (savedProvider == null)
        {
            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                ErrorMessage = $"Payment provider '{savedMethod.ProviderAlias}' is not available."
            });
        }

        // Resolve the storefront method alias matching this saved payment method type (e.g. "cards")
        var resolvedSavedMethodAlias = ResolveSavedMethodAlias(savedProvider, savedMethod.MethodType);

        // Serialize saved-payment invoice creation/charging per basket when InvoiceId is omitted so
        // concurrent or timeout-retry requests on the same basket cannot mint a second invoice & double-charge.
        SemaphoreSlim? heldBasketLock = null;
        if ((!request.InvoiceId.HasValue || request.InvoiceId.Value == Guid.Empty) &&
            currentBasket != null &&
            currentBasket.Id != Guid.Empty)
        {
            heldBasketLock = GetSavedCheckoutBasketLock(currentBasket.Id);
            await heldBasketLock.WaitAsync(cancellationToken);
        }

        try
        {
            return await ProcessSavedPaymentCoreAsync(
                request,
                customer,
                savedMethod,
                savedProvider,
                resolvedSavedMethodAlias,
                currentBasket,
                cancellationToken);
        }
        finally
        {
            heldBasketLock?.Release();
        }
    }

    private async Task<CheckoutApiResult> ProcessSavedPaymentCoreAsync(
        ProcessSavedPaymentMethodDto request,
        Core.Customers.Models.Customer customer,
        SavedPaymentMethod savedMethod,
        RegisteredPaymentProvider savedProvider,
        string resolvedSavedMethodAlias,
        Basket? currentBasket,
        CancellationToken cancellationToken)
    {
        Invoice? invoice = null;
        CheckoutSession? session = null;
        var invoiceCreatedInThisRequest = false;

        if (request.InvoiceId.HasValue && request.InvoiceId.Value != Guid.Empty)
        {
            invoice = await invoiceService.GetInvoiceAsync(request.InvoiceId.Value, cancellationToken);
            if (invoice == null)
            {
                return CheckoutApiResult.NotFound(new ProcessPaymentResultDto
                {
                    Success = false,
                    ErrorMessage = "Invoice not found."
                });
            }

            if (await guardService.IsGuestOnlyCheckoutAsync(currentBasket, invoice, cancellationToken: cancellationToken))
            {
                return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                {
                    Success = false,
                    InvoiceId = invoice.Id,
                    ErrorMessage = "Saved payment methods are not available for guest-only checkout."
                });
            }

            var savedMethodParityError = guardService.ValidateInvoicePaymentMethodParity(
                invoice,
                savedMethod.ProviderAlias,
                resolvedSavedMethodAlias);
            if (savedMethodParityError != null)
            {
                return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                {
                    Success = false,
                    InvoiceId = invoice.Id,
                    ErrorMessage = savedMethodParityError
                });
            }

            if (currentBasket != null && checkoutSessionService != null)
            {
                session = await checkoutSessionService.GetSessionAsync(currentBasket.Id, cancellationToken);
            }

            // Unstamped basket invoices carry no record of the method they were priced for: price the basket for
            // the saved method and require the invoice fee/discount to match before charging it.
            if (currentBasket != null && CheckoutInvoicePricingParityHelper.IsUnstampedBasketInvoice(invoice, currentBasket))
            {
                await SyncSavedPaymentMethodSelectionAsync(
                    currentBasket,
                    session ?? new CheckoutSession
                    {
                        BasketId = currentBasket.Id,
                        BillingAddress = currentBasket.BillingAddress,
                        ShippingAddress = currentBasket.ShippingAddress
                    },
                    savedMethod.ProviderAlias,
                    resolvedSavedMethodAlias,
                    cancellationToken);

                var savedPricingError = CheckoutInvoicePricingParityHelper.ValidateUnstampedInvoicePricing(invoice, currentBasket);
                if (savedPricingError != null)
                {
                    return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                    {
                        Success = false,
                        InvoiceId = invoice.Id,
                        ErrorMessage = savedPricingError
                    });
                }
            }
        }
        else
        {
            if (currentBasket == null || currentBasket.LineItems.Count == 0)
            {
                return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                {
                    Success = false,
                    ErrorMessage = "No items in basket."
                });
            }

            if (await guardService.IsGuestOnlyCheckoutAsync(currentBasket, cancellationToken: cancellationToken))
            {
                return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                {
                    Success = false,
                    ErrorMessage = "Saved payment methods are not available for guest-only checkout."
                });
            }

            // Guard against timeout retries or concurrent double-submissions on a basket whose
            // invoice has already been paid/authorized: never mint a second invoice or double-charge!
            var existingSettledInvoice = await invoiceService.GetPaidInvoiceForBasketAsync(currentBasket.Id, cancellationToken);
            Invoice? partiallyPaidBasketInvoice = null;
            if (existingSettledInvoice != null && existingSettledInvoice.CustomerId == customer.Id &&
                guardService.ValidateInvoicePayable(existingSettledInvoice) == null)
            {
                // A successful payment row alone (e.g. a split-tender gift card whose card charge was abandoned or is
                // awaiting 3DS) does not settle the invoice: charge its balance due below instead of confirming it.
                partiallyPaidBasketInvoice = existingSettledInvoice;
            }
            else if (existingSettledInvoice != null && existingSettledInvoice.CustomerId == customer.Id)
            {
                logger.LogInformation(
                    "Basket {BasketId} already has settled invoice {InvoiceId}. Returning existing confirmation instead of double-charging.",
                    currentBasket.Id,
                    existingSettledInvoice.Id);

                var postCommitSettledCt = CancellationToken.None;
                await invoiceService.PublishDeferredInvoiceNotificationsAsync(existingSettledInvoice.Id, postCommitSettledCt);
                guardService.SetConfirmationToken(existingSettledInvoice.Id);
                guardService.ClearBasketCookieAndSession();

                string settledRedirectUrl;
                try
                {
                    settledRedirectUrl = await guardService.ResolvePostPurchaseRedirectAsync(
                        existingSettledInvoice.Id,
                        savedMethod.ProviderAlias,
                        request.SavedPaymentMethodId,
                        postCommitSettledCt);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to resolve post-purchase redirect for settled invoice {InvoiceId}.", existingSettledInvoice.Id);
                    settledRedirectUrl = StoreRoutingHelper.BuildCheckoutUrl(httpContextAccessor?.HttpContext, $"confirmation/{existingSettledInvoice.Id}");
                }

                var settledPayment = existingSettledInvoice.Payments?
                    .Where(p => p.PaymentSuccess && p.PaymentType == PaymentType.Payment)
                    .OrderByDescending(p => p.DateCreated)
                    .FirstOrDefault();

                return CheckoutApiResult.Ok(new ProcessPaymentResultDto
                {
                    Success = true,
                    InvoiceId = existingSettledInvoice.Id,
                    PaymentId = settledPayment?.Id,
                    TransactionId = settledPayment?.TransactionId,
                    RedirectUrl = settledRedirectUrl,
                    HasPostPurchaseOffers = StoreRoutingHelper.IsPostPurchaseRedirect(settledRedirectUrl)
                });
            }

            session = checkoutSessionService != null
                ? await checkoutSessionService.GetSessionAsync(currentBasket.Id, cancellationToken)
                : new CheckoutSession
                {
                    BasketId = currentBasket.Id,
                    BillingAddress = currentBasket.BillingAddress,
                    ShippingAddress = currentBasket.ShippingAddress
                };

            // Fallback to basket addresses if volatile HTTP session expired
            if (string.IsNullOrWhiteSpace(session.BillingAddress.Name) &&
                !string.IsNullOrWhiteSpace(currentBasket.BillingAddress.Name))
            {
                session.BillingAddress = currentBasket.BillingAddress;
                session.ShippingAddress = currentBasket.ShippingAddress;
            }

            if (guardService.BasketRequiresShipping(currentBasket) && session.SelectedShippingOptions.Count == 0)
            {
                return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                {
                    Success = false,
                    ErrorMessage = "Please select a shipping method before continuing."
                });
            }

            var sessionValidation = await guardService.ValidateCheckoutSessionAsync(session, cancellationToken);
            if (!sessionValidation.IsValid)
            {
                return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                {
                    Success = false,
                    ErrorMessage = sessionValidation.ErrorMessage ?? "Please complete the checkout information step first."
                });
            }

            if (storefrontContextService != null)
            {
                var currencyCtx = await storefrontContextService.GetCurrencyContextAsync(cancellationToken);
                if (currencyCtx != null && !string.IsNullOrWhiteSpace(currencyCtx.CurrencyCode))
                {
                    currentBasket = await checkoutService.EnsureBasketCurrencyAsync(new EnsureBasketCurrencyParameters
                    {
                        Basket = currentBasket,
                        CurrencyCode = currencyCtx.CurrencyCode,
                        CurrencySymbol = currencyCtx.CurrencySymbol
                    }, cancellationToken);
                }
            }

            // Ensure payment method fee matches the submitted saved method's provider & method alias before reusing/creating invoice
            await SyncSavedPaymentMethodSelectionAsync(
                currentBasket,
                session,
                savedMethod.ProviderAlias,
                resolvedSavedMethodAlias,
                cancellationToken);

            if (partiallyPaidBasketInvoice != null)
            {
                // Never mint a second invoice while split-tender money sits on this one: pay its balance due or stop.
                invoice = await invoiceService.GetInvoiceAsync(partiallyPaidBasketInvoice.Id, cancellationToken);
                if (invoice == null)
                {
                    return CheckoutApiResult.NotFound(new ProcessPaymentResultDto
                    {
                        Success = false,
                        ErrorMessage = "Invoice not found."
                    });
                }

                var partialReuseError =
                    guardService.ValidateInvoicePaymentMethodParity(invoice, savedMethod.ProviderAlias, resolvedSavedMethodAlias)
                    ?? CheckoutInvoicePricingParityHelper.ValidateUnstampedInvoicePricing(invoice, currentBasket);
                if (partialReuseError != null)
                {
                    return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                    {
                        Success = false,
                        InvoiceId = invoice.Id,
                        ErrorMessage = partialReuseError
                    });
                }
            }
            else
            {
                invoice = await invoiceService.GetUnpaidInvoiceForBasketAsync(currentBasket.Id, cancellationToken);
                if (invoice != null &&
                    guardService.ValidateInvoicePaymentMethodParity(invoice, savedMethod.ProviderAlias, resolvedSavedMethodAlias) != null)
                {
                    invoice = null;
                }
            }

            if (invoice != null)
            {
                logger.LogInformation(
                    "Reusing existing unpaid invoice {InvoiceId} for basket {BasketId} during saved payment",
                    invoice.Id,
                    currentBasket.Id);
                if (checkoutSessionService != null)
                {
                    await checkoutSessionService.SetInvoiceIdAsync(currentBasket.Id, invoice.Id, cancellationToken);
                }
            }
            else
            {
                if (storefrontContextService != null)
                {
                    var availability = await storefrontContextService.GetBasketAvailabilityAsync(
                        currentBasket.LineItems,
                        session.ShippingAddress.CountryCode,
                        session.ShippingAddress.CountyState?.RegionCode,
                        cancellationToken);

                    if (availability != null && !availability.AllItemsAvailable)
                    {
                        var onlyStockBlocked = availability.Items.All(i => i.CanShipToLocation);
                        var hasOwnReleasableReservations = onlyStockBlocked &&
                            await invoiceService.HasReleasableUnpaidInvoiceReservationsAsync(currentBasket.Id, cancellationToken);

                        if (!hasOwnReleasableReservations)
                        {
                            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                            {
                                Success = false,
                                ErrorMessage = "Some items in your basket are no longer available. Please review your basket and try again."
                            });
                        }
                    }
                }

                var createResult = await invoiceService.CreateOrderFromBasketAsync(
                    currentBasket,
                    session,
                    source: null,
                    cancellationToken,
                    suppressNotifications: true);

                if (!createResult.Success || createResult.ResultObject == null)
                {
                    var errorMsg = createResult.Messages.FirstOrDefault()?.Message ?? "Failed to create invoice";
                    logger.LogError("Saved payment invoice creation failed for basket {BasketId}: {Error}", currentBasket.Id, errorMsg);
                    return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                    {
                        Success = false,
                        ErrorMessage = errorMsg
                    });
                }

                invoice = createResult.ResultObject;
                invoiceCreatedInThisRequest = true;
                if (checkoutSessionService != null)
                {
                    await checkoutSessionService.SetInvoiceIdAsync(currentBasket.Id, invoice.Id, cancellationToken);
                }

                logger.LogInformation(
                    "Invoice {InvoiceId} created from basket {BasketId} during saved payment",
                    invoice.Id,
                    currentBasket.Id);
            }
        }

        var invoiceId = invoice.Id;

        var isSavedSubscriptionOrder = guardService.BasketHasSubscriptionProducts(currentBasket) ||
                                       guardService.InvoiceHasSubscriptionProducts(invoice);
        if (isSavedSubscriptionOrder)
        {
            if (!guardService.ProviderSupportsSubscriptions(savedProvider))
            {
                return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                {
                    Success = false,
                    InvoiceId = invoiceId,
                    ErrorMessage = "The selected saved payment method does not support recurring subscriptions. Please choose a supported payment method."
                });
            }

            var savedSubProviderError = await guardService.ValidateSubscriptionProviderForProductsAsync(savedProvider, currentBasket, invoice, cancellationToken);
            if (savedSubProviderError != null)
            {
                return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                {
                    Success = false,
                    InvoiceId = invoiceId,
                    ErrorMessage = savedSubProviderError
                });
            }
        }

        var savedConsentError = await guardService.ValidateSubscriptionAndConsentRequirementsAsync(
            currentBasket,
            invoice,
            request.AcceptedTerms,
            request.AcceptedRecurringBilling,
            requireConsent: true,
            cancellationToken);
        if (savedConsentError != null)
        {
            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                InvoiceId = invoiceId,
                ErrorMessage = savedConsentError
            });
        }

        var savedPayableError = guardService.ValidateInvoicePayable(invoice);
        if (savedPayableError != null)
        {
            logger.LogWarning("ProcessSavedPayment blocked for invoice {InvoiceId}: {Reason}", invoiceId, savedPayableError);
            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                InvoiceId = invoiceId,
                ErrorMessage = savedPayableError
            });
        }

        if (!invoiceCreatedInThisRequest)
        {
            var ownership = await guardService.ValidateInvoiceCheckoutOwnershipAsync(
                invoice,
                invoiceId,
                "ProcessSavedPayment",
                currentBasket,
                session: session,
                cancellationToken,
                requiredCustomerId: customer.Id);
            if (!ownership.IsAuthorized)
            {
                return CheckoutApiResult.Forbidden(new ProcessPaymentResultDto
                {
                    Success = false,
                    ErrorMessage = ownership.ErrorMessage
                });
            }
        }

        var redeemedGiftCards = new List<CheckoutGiftCardHelper.RedeemedGiftCardEntry>();
        var savedChargeAmount = invoice.Total;
        if (giftCardService != null && session != null && session.AppliedGiftCards.Count > 0)
        {
            var gcOutcome = await CheckoutGiftCardHelper.RedeemSessionGiftCardsForInvoiceAsync(
                giftCardService,
                paymentService,
                invoice,
                session,
                redeemedGiftCards,
                customer.Id,
                cancellationToken);
            if (!gcOutcome.Success)
            {
                await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                    giftCardService,
                    paymentService,
                    logger,
                    invoiceId,
                    redeemedGiftCards,
                    CancellationToken.None);
                return CheckoutApiResult.Ok(new ProcessPaymentResultDto
                {
                    Success = false,
                    InvoiceId = invoiceId,
                    ErrorMessage = gcOutcome.ErrorMessage ?? "Gift card redemption failed."
                });
            }

            savedChargeAmount = gcOutcome.RemainingBalanceDue;
            if (savedChargeAmount <= 0m && !isSavedSubscriptionOrder)
            {
                await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoiceId, CancellationToken.None);
                guardService.SetConfirmationToken(invoiceId);
                guardService.ClearBasketCookieAndSession();

                return CheckoutApiResult.Ok(new ProcessPaymentResultDto
                {
                    Success = true,
                    InvoiceId = invoiceId,
                    PaymentId = redeemedGiftCards.FirstOrDefault()?.PaymentId,
                    TransactionId = $"gc-full-{invoiceId:N}",
                    RedirectUrl = StoreRoutingHelper.BuildCheckoutUrl(httpContextAccessor?.HttpContext, $"confirmation/{invoiceId}"),
                    HasPostPurchaseOffers = false
                });
            }
            // When isSavedSubscriptionOrder && savedChargeAmount <= 0m, fall through to the
            // $0 vaulted-method settlement block below using the customer's selected savedMethod.
        }
        else
        {
            var savedPaymentStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = invoice.Payments ?? [],
                InvoiceTotal = invoice.Total,
                CurrencyCode = invoice.CurrencyCode,
                StoreCurrencyCode = invoice.StoreCurrencyCode
            });
            savedChargeAmount = savedPaymentStatus.BalanceDue > 0m ? savedPaymentStatus.BalanceDue : invoice.Total;
        }

        var effectiveIdempotencyKey = !string.IsNullOrWhiteSpace(request.IdempotencyKey)
            ? request.IdempotencyKey.Trim()
            : $"saved:{invoiceId:N}:{request.SavedPaymentMethodId:N}";

        var fallbackIdempotencyInput = invoiceId + ":" + request.SavedPaymentMethodId + ":" + effectiveIdempotencyKey;
        var fallbackHashBytes = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(fallbackIdempotencyInput));
        var fallbackTransactionId = "saved_" + Convert.ToHexString(fallbackHashBytes)[..16].ToLowerInvariant();
        var paymentRecordDescription = $"Saved payment for Invoice #{invoice.InvoiceNumber}";

        var savedInvoiceLock = GetSavedCheckoutInvoiceLock(invoiceId);
        await savedInvoiceLock.WaitAsync(cancellationToken);
        CrudResult<Payment> recordResult;
        string transactionId;
        var primaryPaymentCommitted = false;
        try
        {
            // $0 upfront balance on a subscription order (free trial, 100%-off promo, or gift-card-covered upfront charges)
            // with an existing saved payment method: record a $0 settled payment referencing the vaulted method
            // without sending a $0 charge to the gateway.
            if (savedChargeAmount <= 0m)
            {
                if (!isSavedSubscriptionOrder ||
                    !guardService.IsEligibleForZeroBalanceSubscriptionVaultCheckout(
                        currentBasket,
                        invoice,
                        hasVaultedPaymentMethod: true,
                        remainingBalanceDue: savedChargeAmount))
                {
                    if (giftCardService != null && redeemedGiftCards.Count > 0)
                    {
                        await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                            giftCardService,
                            paymentService,
                            logger,
                            invoiceId,
                            redeemedGiftCards,
                            CancellationToken.None);
                    }

                    return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                    {
                        Success = false,
                        InvoiceId = invoiceId,
                        ErrorMessage = "Zero-total orders must be completed via the zero-total checkout flow, or require a saved payment method for recurring billing."
                    });
                }

                var freshInvoice = await invoiceService.GetInvoiceAsync(invoiceId, cancellationToken);
                if (freshInvoice == null)
                {
                    if (giftCardService != null && redeemedGiftCards.Count > 0)
                    {
                        await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                            giftCardService,
                            paymentService,
                            logger,
                            invoiceId,
                            redeemedGiftCards,
                            CancellationToken.None);
                    }

                    return CheckoutApiResult.NotFound(new ProcessPaymentResultDto
                    {
                        Success = false,
                        ErrorMessage = "Invoice not found."
                    });
                }

                var lockPayableError = guardService.ValidateInvoicePayable(freshInvoice);
                if (lockPayableError != null)
                {
                    if (giftCardService != null && redeemedGiftCards.Count > 0)
                    {
                        await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                            giftCardService,
                            paymentService,
                            logger,
                            invoiceId,
                            redeemedGiftCards,
                            CancellationToken.None);
                    }

                    return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                    {
                        Success = false,
                        InvoiceId = invoiceId,
                        ErrorMessage = lockPayableError
                    });
                }

                transactionId = $"trial_{fallbackTransactionId}";
                recordResult = await paymentService.RecordPaymentAsync(
                    new RecordPaymentParameters
                    {
                        InvoiceId = invoiceId,
                        ProviderAlias = savedMethod.ProviderAlias,
                        MethodDisplayName = savedMethod.DisplayLabel,
                        TransactionId = transactionId,
                        IdempotencyKey = effectiveIdempotencyKey,
                        Amount = 0m,
                        Description = $"$0 subscription checkout (payment method on file: {savedMethod.DisplayLabel})",
                        CaptureStatus = PaymentCaptureStatus.Captured,
                        PaymentResult = new PaymentResult
                        {
                            Success = true,
                            TransactionId = transactionId,
                            Amount = 0m,
                            Status = PaymentResultStatus.Completed,
                            VaultedMethodDetails = new VaultConfirmResult
                            {
                                Success = true,
                                ProviderMethodId = savedMethod.ProviderMethodId,
                                ProviderCustomerId = savedMethod.ProviderCustomerId,
                                MethodType = savedMethod.MethodType,
                                CardBrand = savedMethod.CardBrand,
                                Last4 = savedMethod.Last4,
                                ExpiryMonth = savedMethod.ExpiryMonth,
                                ExpiryYear = savedMethod.ExpiryYear,
                                DisplayLabel = savedMethod.DisplayLabel
                            }
                        }
                    },
                    CancellationToken.None);

                if (recordResult.Success && recordResult.ResultObject != null)
                {
                    primaryPaymentCommitted = true;
                }
                else if (giftCardService != null && redeemedGiftCards.Count > 0)
                {
                    await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                        giftCardService,
                        paymentService,
                        logger,
                        invoiceId,
                        redeemedGiftCards,
                        CancellationToken.None);
                }
            }
            else
            {
            CrudResult<Payment>? recordedInsideLock = null;
            var chargeResult = await savedPaymentMethodService.ChargeAsync(
                new ChargeSavedMethodParameters
                {
                    SavedPaymentMethodId = request.SavedPaymentMethodId,
                    InvoiceId = invoiceId,
                    Amount = savedChargeAmount,
                    Description = $"Payment for Invoice #{invoice.InvoiceNumber}",
                    IdempotencyKey = effectiveIdempotencyKey,
                    RecordPaymentInsideLock = true,
                    FallbackTransactionId = fallbackTransactionId,
                    PaymentRecordDescription = paymentRecordDescription,
                    OnPaymentRecorded = recorded => recordedInsideLock = recorded,
                    ConfirmedPaymentIntentId = request.ConfirmedPaymentIntentId
                },
                cancellationToken);

            // Surface on-session 3DS / SCA challenges cleanly to the checkout client without compensating gift cards prematurely
            if (chargeResult.ResultObject is { Status: PaymentResultStatus.RequiresAction, ActionRequired: not null } actionPaymentResult)
            {
                var action = actionPaymentResult.ActionRequired;
                var challengeData = action.ChallengeData != null
                    ? new Dictionary<string, string?>(action.ChallengeData, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

                if (!string.IsNullOrWhiteSpace(action.ChallengeUrl))
                {
                    challengeData.TryAdd("url", action.ChallengeUrl);
                    challengeData.TryAdd("challengeUrl", action.ChallengeUrl);
                }

                logger.LogInformation(
                    "Saved payment method charge for invoice {InvoiceId} requires additional authentication ({ActionType})",
                    invoiceId,
                    action.Type);

                return CheckoutApiResult.Ok(new ProcessPaymentResultDto
                {
                    Success = false,
                    InvoiceId = invoiceId,
                    TransactionId = actionPaymentResult.TransactionId,
                    Status = "requiresAction",
                    ErrorMessage = actionPaymentResult.ErrorMessage ?? "Additional authentication is required.",
                    ActionRequired = new PaymentActionRequiredDto
                    {
                        Type = action.Type,
                        RedirectUrl = action.RedirectUrl,
                        ChallengeUrl = action.ChallengeUrl,
                        ChallengeData = challengeData,
                        ClientSecret = action.ClientSecret
                    }
                });
            }

            // A completed/authorized provider result means money moved even when ChargeAsync also reports an error
            // (e.g. recording the payment inside the lock failed): that is never a decline, so it must not take this branch.
            if (chargeResult.ResultObject is not
                {
                    Success: true,
                    Status: PaymentResultStatus.Completed or PaymentResultStatus.Authorized
                })
            {
                if (giftCardService != null)
                {
                    if (redeemedGiftCards.Count > 0)
                    {
                        await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                            giftCardService,
                            paymentService,
                            logger,
                            invoiceId,
                            redeemedGiftCards,
                            CancellationToken.None);
                    }
                    else
                    {
                        await CheckoutGiftCardHelper.CompensateUnpaidInvoiceGiftCardPaymentsAsync(
                            giftCardService,
                            paymentService,
                            logger,
                            invoiceId,
                            CancellationToken.None);
                    }
                }

                var errorMessage = chargeResult.ResultObject?.ErrorMessage
                    ?? chargeResult.Messages
                        .Where(m => m.ResultMessageType == Core.Shared.Models.Enums.ResultMessageType.Error)
                        .Select(m => m.Message)
                        .FirstOrDefault()
                    ?? "Payment processing failed.";

                logger.LogWarning(
                    "Saved payment method charge failed for invoice {InvoiceId} with method {MethodId}: {Error} (Status={Status})",
                    invoiceId,
                    request.SavedPaymentMethodId,
                    errorMessage,
                    chargeResult.ResultObject?.Status);

                return CheckoutApiResult.Ok(new ProcessPaymentResultDto
                {
                    Success = false,
                    InvoiceId = invoiceId,
                    ErrorMessage = errorMessage
                });
            }

            // Money has been charged at the provider: never let client disconnect abort recording or notifications.
            var postChargeCt = CancellationToken.None;
            var paymentResult = chargeResult.ResultObject;
            transactionId = !string.IsNullOrWhiteSpace(paymentResult.TransactionId)
                ? paymentResult.TransactionId
                : fallbackTransactionId;

            if (recordedInsideLock != null)
            {
                recordResult = recordedInsideLock;
                transactionId = recordResult.ResultObject?.TransactionId ?? transactionId;
            }
            else
            {
                var recordedAmount = paymentResult.Amount.HasValue && paymentResult.Amount.Value > 0m
                    ? paymentResult.Amount.Value
                    : savedChargeAmount;
                var hasSettlementData = !string.IsNullOrWhiteSpace(paymentResult.SettlementCurrency) ||
                                        paymentResult.SettlementExchangeRate.HasValue ||
                                        paymentResult.SettlementAmount.HasValue;

                recordResult = await paymentService.RecordPaymentAsync(
                    new RecordPaymentParameters
                    {
                        InvoiceId = invoiceId,
                        ProviderAlias = savedMethod.ProviderAlias,
                        MethodDisplayName = savedMethod.DisplayLabel,
                        TransactionId = transactionId,
                        IdempotencyKey = effectiveIdempotencyKey,
                        Amount = recordedAmount,
                        Description = paymentRecordDescription,
                        CaptureStatus = paymentResult.Status == PaymentResultStatus.Authorized
                            ? PaymentCaptureStatus.Authorized
                            : PaymentCaptureStatus.Captured,
                        SettlementCurrencyCode = paymentResult.SettlementCurrency,
                        SettlementExchangeRate = paymentResult.SettlementExchangeRate,
                        SettlementAmount = paymentResult.SettlementAmount,
                        SettlementExchangeRateSource = hasSettlementData ? savedMethod.ProviderAlias : null,
                        RiskScore = paymentResult.RiskScore,
                        RiskScoreSource = paymentResult.RiskScoreSource
                    },
                    postChargeCt);
            }

            if (recordResult.Success && recordResult.ResultObject != null)
            {
                primaryPaymentCommitted = true;
            }
            }
        }
        catch
        {
            if (!primaryPaymentCommitted && giftCardService != null && redeemedGiftCards.Count > 0)
            {
                await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                    giftCardService,
                    paymentService,
                    logger,
                    invoiceId,
                    redeemedGiftCards,
                    CancellationToken.None);
            }

            throw;
        }
        finally
        {
            savedInvoiceLock.Release();
        }

        if (!recordResult.Success || recordResult.ResultObject == null)
        {
            if (giftCardService != null && redeemedGiftCards.Count > 0)
            {
                await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                    giftCardService,
                    paymentService,
                    logger,
                    invoiceId,
                    redeemedGiftCards,
                    CancellationToken.None);
            }

            logger.LogError(
                "Saved payment succeeded but failed to record for invoice {InvoiceId}: {Error}",
                invoiceId,
                recordResult.Messages.FirstOrDefault()?.Message ?? "Unknown error");

            // The card WAS charged: answer with a 5xx so the checkout client treats the outcome as ambiguous and
            // retries with the same idempotency key (which re-records this charge) instead of minting a new key.
            return CheckoutApiResult.WithStatus(StatusCodes.Status500InternalServerError, new ProcessPaymentResultDto
            {
                Success = false,
                InvoiceId = invoiceId,
                ErrorMessage = "Payment was processed but failed to record. Please contact support."
            });
        }

        if (recordResult.ResultObject.InvoiceId != invoiceId)
        {
            if (giftCardService != null && redeemedGiftCards.Count > 0)
            {
                await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                    giftCardService,
                    paymentService,
                    logger,
                    invoiceId,
                    redeemedGiftCards,
                    CancellationToken.None);
            }

            logger.LogError(
                "Saved payment {PaymentId} belongs to invoice {ActualInvoiceId} rather than expected invoice {ExpectedInvoiceId}.",
                recordResult.ResultObject.Id,
                recordResult.ResultObject.InvoiceId,
                invoiceId);

            return CheckoutApiResult.Ok(new ProcessPaymentResultDto
            {
                Success = false,
                InvoiceId = invoiceId,
                ErrorMessage = "Payment could not be verified for this order. Please contact support."
            });
        }

        var postCommitCt = CancellationToken.None;
        var postSavedPaymentStatus = await paymentService.GetInvoicePaymentStatusAsync(invoiceId, postCommitCt);
        var isSavedCovered = postSavedPaymentStatus == InvoicePaymentStatus.Paid;
        if (!isSavedCovered && postSavedPaymentStatus is InvoicePaymentStatus.Authorized or InvoicePaymentStatus.PartiallyPaid)
        {
            var savedPayments = (await paymentService.GetPaymentsForInvoiceAsync(invoiceId, postCommitCt)).ToList();
            if (savedPayments.Count > 0)
            {
                var savedDetails = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
                {
                    Payments = savedPayments,
                    InvoiceTotal = invoice.Total,
                    CurrencyCode = invoice.CurrencyCode,
                    StoreCurrencyCode = invoice.StoreCurrencyCode
                });
                var savedRoundingTolerance = currencyService != null
                    ? PaymentService.GetProviderCurrencyRoundingTolerance(savedPayments, invoice.CurrencyCode, currencyService)
                    : 0m;
                isSavedCovered = savedDetails.Status == InvoicePaymentStatus.Paid ||
                                 (savedDetails.TotalAuthorized > 0m && savedDetails.TotalAuthorized + savedRoundingTolerance >= savedDetails.BalanceDue);
            }
        }

        if (!isSavedCovered)
        {
            if (giftCardService != null && redeemedGiftCards.Count > 0)
            {
                await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                    giftCardService,
                    paymentService,
                    logger,
                    invoiceId,
                    redeemedGiftCards,
                    CancellationToken.None);
            }

            logger.LogWarning(
                "Saved payment {PaymentId} for invoice {InvoiceId} did not settle full invoice total (Status={Status}, Recorded={Amount}, InvoiceTotal={InvoiceTotal}).",
                recordResult.ResultObject.Id,
                invoiceId,
                postSavedPaymentStatus,
                recordResult.ResultObject.Amount,
                invoice.Total);

            return CheckoutApiResult.Ok(new ProcessPaymentResultDto
            {
                Success = false,
                InvoiceId = invoiceId,
                ErrorMessage = "Payment did not cover the order total. Please contact support."
            });
        }

        logger.LogInformation(
            "Payment processed successfully using saved method {MethodId} for invoice {InvoiceId}, TransactionId: {TransactionId}",
            request.SavedPaymentMethodId,
            invoiceId,
            transactionId);

        await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoiceId, postCommitCt);
        guardService.SetConfirmationToken(invoiceId);
        guardService.ClearBasketCookieAndSession();

        string redirectUrl;
        try
        {
            redirectUrl = await guardService.ResolvePostPurchaseRedirectAsync(
                invoiceId,
                savedMethod.ProviderAlias,
                request.SavedPaymentMethodId,
                postCommitCt);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to resolve post-purchase redirect after saved payment for invoice {InvoiceId}. Falling back to confirmation.", invoiceId);
            redirectUrl = StoreRoutingHelper.BuildCheckoutUrl(httpContextAccessor?.HttpContext, $"confirmation/{invoiceId}");
        }

        return CheckoutApiResult.Ok(new ProcessPaymentResultDto
        {
            Success = true,
            InvoiceId = invoiceId,
            PaymentId = recordResult.ResultObject.Id,
            TransactionId = transactionId,
            RedirectUrl = redirectUrl,
            HasPostPurchaseOffers = StoreRoutingHelper.IsPostPurchaseRedirect(redirectUrl)
        });
    }

    /// <summary>
    /// Selects the saved method's provider/method on the checkout session and re-prices the basket (payment fee and
    /// payment-method discounts) for it when the session currently holds a different selection.
    /// </summary>
    private async Task SyncSavedPaymentMethodSelectionAsync(
        Basket basket,
        CheckoutSession session,
        string providerAlias,
        string methodAlias,
        CancellationToken cancellationToken)
    {
        if (string.Equals(session.SelectedPaymentProviderAlias, providerAlias, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(session.SelectedPaymentMethodAlias, methodAlias, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        session.SelectedPaymentProviderAlias = providerAlias;
        session.SelectedPaymentMethodAlias = methodAlias;
        if (checkoutSessionService != null)
        {
            await checkoutSessionService.SaveSelectedPaymentMethodAsync(
                basket.Id,
                providerAlias,
                methodAlias,
                cancellationToken);
        }

        var shippingOverride = basket.Shipping > 0m || !guardService.BasketRequiresShipping(basket)
            ? basket.Shipping
            : (decimal?)null;
        var calcCountry = session.ShippingAddress.CountryCode ?? basket.ShippingAddress.CountryCode;
        var calcRegion = session.ShippingAddress.CountyState?.RegionCode ?? basket.ShippingAddress.CountyState?.RegionCode;

        await checkoutService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = calcCountry,
            RegionCode = calcRegion,
            ShippingAmountOverride = shippingOverride,
            SelectedPaymentProviderAlias = providerAlias,
            SelectedPaymentMethodAlias = methodAlias
        }, cancellationToken);

        if (checkoutDiscountService != null)
        {
            await checkoutDiscountService.RefreshPromotionalDiscountsAsync(
                basket,
                calcCountry,
                cancellationToken);

            await checkoutService.CalculateBasketAsync(new CalculateBasketParameters
            {
                Basket = basket,
                CountryCode = calcCountry,
                RegionCode = calcRegion,
                ShippingAmountOverride = shippingOverride,
                SelectedPaymentProviderAlias = providerAlias,
                SelectedPaymentMethodAlias = methodAlias
            }, cancellationToken);
        }

        basket.DateUpdated = DateTime.UtcNow;
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket }, cancellationToken);
    }

    private static string ResolveSavedMethodAlias(
        RegisteredPaymentProvider provider,
        SavedPaymentMethodType methodType)
    {
        var methods = provider.Provider.GetAvailablePaymentMethods() ?? [];
        var targetMethodType = methodType switch
        {
            SavedPaymentMethodType.Card => PaymentMethodTypes.Cards,
            SavedPaymentMethodType.PayPal => PaymentMethodTypes.PayPal,
            SavedPaymentMethodType.BankAccount => PaymentMethodTypes.BankTransfer,
            _ => null
        };

        if (!string.IsNullOrWhiteSpace(targetMethodType))
        {
            var matched = methods.FirstOrDefault(m =>
                string.Equals(m.MethodType, targetMethodType, StringComparison.OrdinalIgnoreCase));
            if (matched != null)
            {
                return matched.Alias;
            }
        }

        return methodType == SavedPaymentMethodType.Card
            ? "cards"
            : methodType.ToString().ToLowerInvariant();
    }

    private static string? FormatExpiry(int? month, int? year)
        => SavedPaymentMethodExpiryHelper.FormatExpiry(month, year);

    private static bool IsExpired(int? month, int? year)
        => SavedPaymentMethodExpiryHelper.IsExpired(month, year);
}
