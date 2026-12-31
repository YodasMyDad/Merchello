using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Payments;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Locking;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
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

        // The money of an earlier attempt comes first. Its invoice may be cancelled by now, which refuses a retry below.
        if (await paymentService.RecordUnrecordedChargeAsync(request.IdempotencyKey, CancellationToken.None) is { } earlierCharge)
        {
            return earlierCharge.ResultObject is { } earlierPayment
                ? CreateReturnPageResult(earlierPayment.InvoiceId, earlierPayment.PaymentProviderAlias, earlierPayment.TransactionId)
                : CheckoutApiResult.WithStatus(StatusCodes.Status500InternalServerError, UnconfirmedPaymentResults.Create(request.InvoiceId ?? Guid.Empty));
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

        // Serialize saved-payment invoice lookup, creation, and charging per basket using the shared
        // BasketCheckoutLocks so concurrent or cross-flow checkout requests cannot mint duplicate invoices
        // or supersede an active invoice mid-charge.
        var lockBasketId = currentBasket?.Id ?? Guid.Empty;
        var result = await BasketCheckoutLocks.ExecuteLockedAsync(
            lockBasketId,
            () => ProcessSavedPaymentCoreAsync(
                request,
                customer,
                savedMethod,
                savedProvider,
                resolvedSavedMethodAlias,
                currentBasket,
                cancellationToken),
            cancellationToken);
        await OrderTotalGuard.RefreshBasketAsync(result, checkoutService, checkoutSessionService, cancellationToken);
        return result;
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

            // A webhook can be faster than the page. The shopper then goes on as if the page had been first.
            if (invoice.CustomerId == customer.Id &&
                paymentService is PaymentService { Attempts: var attempts } &&
                await attempts.FindPaymentAsync(invoice.Id, request.IdempotencyKey, request.ConfirmedPaymentIntentId, cancellationToken) is { } paid)
            {
                return CreateReturnPageResult(paid.InvoiceId, paid.PaymentProviderAlias, paid.TransactionId);
            }

            // The shopper has just passed 3D Secure, so the money may be taken. The return page finds out and records it.
            if (invoice.IsCancelled &&
                invoice.CustomerId == customer.Id &&
                !string.IsNullOrWhiteSpace(request.ConfirmedPaymentIntentId))
            {
                return CreateReturnPageResult(invoice.Id, savedMethod.ProviderAlias, request.ConfirmedPaymentIntentId.Trim());
            }

            // Another tab or staff cancelled the invoice this page still knows. The basket gets a new one, like in a new tab.
            if (invoice.IsCancelled &&
                string.IsNullOrWhiteSpace(request.ConfirmedPaymentIntentId) &&
                currentBasket is { LineItems.Count: > 0 } &&
                invoice.BasketId == currentBasket.Id)
            {
                request.InvoiceId = null;
                return await ProcessSavedPaymentCoreAsync(
                    request,
                    customer,
                    savedMethod,
                    savedProvider,
                    resolvedSavedMethodAlias,
                    currentBasket,
                    cancellationToken);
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
                if (!await TrySyncSavedPaymentMethodSelectionAsync(
                    currentBasket,
                    session ?? new CheckoutSession
                    {
                        BasketId = currentBasket.Id,
                        BillingAddress = currentBasket.BillingAddress,
                        ShippingAddress = currentBasket.ShippingAddress
                    },
                    savedMethod.ProviderAlias,
                    resolvedSavedMethodAlias,
                    request,
                    cancellationToken))
                {
                    return CreateBasketChangedResult(invoice.Id);
                }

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

            var savedJurisdictionParityError = CheckoutInvoicePricingParityHelper.ValidateBasketInvoiceJurisdictionAndTotalsParity(
                invoice,
                currentBasket,
                session);
            if (savedJurisdictionParityError != null)
            {
                return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                {
                    Success = false,
                    InvoiceId = invoice.Id,
                    ErrorMessage = savedJurisdictionParityError
                });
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
                guardService.ClearBasketCookieAndSession(existingSettledInvoice.BasketId);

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
                ? await BasketPickup.GetSessionAsync(checkoutSessionService, currentBasket, cancellationToken)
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
            if (!await TrySyncSavedPaymentMethodSelectionAsync(
                currentBasket,
                session,
                savedMethod.ProviderAlias,
                resolvedSavedMethodAlias,
                request,
                cancellationToken))
            {
                return CreateBasketChangedResult(request.InvoiceId ?? Guid.Empty);
            }

            // After 3D Secure the money may be taken, so nothing is refused here then
            if (string.IsNullOrWhiteSpace(request.ConfirmedPaymentIntentId) &&
                await QuoteTotalGuard.GetChangeAsync(
                    currentBasket, session, checkoutSessionService, currencyService, cancellationToken, totalOnPage: request.QuoteTotalShown) is { } totalChange)
            {
                return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                {
                    Success = false,
                    Status = UnconfirmedPaymentResults.NotChargedStatus,
                    ErrorMessage = totalChange,
                    ErrorMessageKey = QuoteTotalGuard.MessageKey
                });
            }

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
                invoice = CheckoutInvoicePricingParityHelper.ForThisBuyer(
                        await invoiceService.GetUnpaidInvoiceForBasketAsync(currentBasket.Id, cancellationToken), currentBasket, session)
                    ?? await FindInvoiceOfUnclearAttemptAsync(currentBasket, session, request.IdempotencyKey, cancellationToken);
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
                    logger.Log(QuoteAvailability.IsProblem(errorMsg) ? LogLevel.Information : LogLevel.Error, "Saved payment invoice creation failed for basket {BasketId}: {Error}", currentBasket.Id, errorMsg);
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

        // After 3D Secure the money may be taken, so nothing is refused here then
        if (currentBasket != null &&
            string.IsNullOrWhiteSpace(request.ConfirmedPaymentIntentId) &&
            OrderTotalGuard.GetNewTotal(
                invoice, currentBasket, request.OrderTotalShown, request.OrderCurrencyShown, currencyService) is { } newTotal)
        {
            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                InvoiceId = invoiceId,
                Status = UnconfirmedPaymentResults.NotChargedStatus,
                ErrorMessage = QuoteTotalGuard.CreateMessage(newTotal),
                ErrorMessageKey = QuoteTotalGuard.MessageKey,
                OrderTotal = invoice.Total,
                OrderCurrency = invoice.CurrencyCode,
                FormattedTotal = newTotal
            });
        }

        var redeemedGiftCards = new List<CheckoutGiftCardHelper.RedeemedGiftCardEntry>();
        var savedChargeAmount = invoice.Total;
        var effectiveIdempotencyKey = !string.IsNullOrWhiteSpace(request.IdempotencyKey)
            ? request.IdempotencyKey.Trim()
            : $"saved:{invoiceId:N}:{request.SavedPaymentMethodId:N}";

        var fallbackIdempotencyInput = invoiceId + ":" + request.SavedPaymentMethodId + ":" + effectiveIdempotencyKey;
        var fallbackHashBytes = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(fallbackIdempotencyInput));
        var fallbackTransactionId = "saved_" + Convert.ToHexString(fallbackHashBytes)[..16].ToLowerInvariant();
        var paymentRecordDescription = $"Saved payment for Invoice #{invoice.InvoiceNumber}";

        CrudResult<Payment> recordResult = null!;
        string transactionId = string.Empty;
        var primaryPaymentCommitted = false;
        var isCharged = false;
        var isPaidByGiftCards = false;
        var hasLock = false;
        CheckoutApiResult? earlyLockedResult;
        try
        {
            // The gift cards are redeemed inside the lock: a payment that gives up waiting has then taken nothing
            earlyLockedResult = await InvoicePaymentLocks.ExecuteLockedAsync(invoiceId, PayLockedAsync, cancellationToken);
        }
        catch (LockBusyException ex) when (!hasLock)
        {
            logger.LogWarning(ex, "Saved payment for invoice {InvoiceId} was not started: another request keeps the order busy.", invoiceId);
            return CheckoutApiResult.Ok(new ProcessPaymentResultDto
            {
                Success = false,
                InvoiceId = invoiceId,
                Status = UnconfirmedPaymentResults.NotChargedStatus,
                ErrorMessage = ex.Message
            });
        }

        async Task<CheckoutApiResult?> PayLockedAsync()
        {
        hasLock = true;
        try
        {
            if (giftCardService != null && session != null && session.AppliedGiftCards.Count > 0)
            {
                var gcOutcome = await CheckoutGiftCardHelper.RedeemSessionGiftCardsForInvoiceAsync(
                    giftCardService,
                    paymentService,
                    invoice,
                    session,
                    redeemedGiftCards,
                    customer.Id,
                    cancellationToken).UnlessCancelledAsync(invoiceService, invoiceId);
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
                    isPaidByGiftCards = true;
                    return null;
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
                    IsServerKey = string.IsNullOrWhiteSpace(request.IdempotencyKey),
                    RecordPaymentInsideLock = true,
                    FallbackTransactionId = fallbackTransactionId,
                    PaymentRecordDescription = paymentRecordDescription,
                    OnPaymentRecorded = recorded => recordedInsideLock = recorded,
                    ConfirmedPaymentIntentId = request.ConfirmedPaymentIntentId
                },
                CancellationToken.None); // A shopper who closes the page must not stop a charge halfway

            // Another payment for this order is not finished. Its gift cards stay with it.
            if (chargeResult.ResultObject is { WasNotSent: true } refusal)
            {
                return CheckoutApiResult.BadRequest(UnconfirmedPaymentResults.CreateNotSent(invoiceId, refusal));
            }

            // Surface on-session 3DS / SCA challenges cleanly to the checkout client without compensating gift cards prematurely
            if (chargeResult.ResultObject is { Status: PaymentResultStatus.RequiresAction, ActionRequired: not null } actionPaymentResult)
            {
                var action = actionPaymentResult.ActionRequired;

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
                    ActionRequired = PaymentActionMapper.ToDto(action)
                });
            }

            if (chargeResult.ResultObject is { Success: false, IsTransientFailure: true })
            {
                return CheckoutApiResult.Ok(UnconfirmedPaymentResults.Create(invoiceId));
            }

            // A bank debit or a payment under review is confirmed later. The gift cards stay with it.
            if (chargeResult.ResultObject is { Success: true, Status: PaymentResultStatus.Pending } pendingPayment)
            {
                return CreateReturnPageResult(invoiceId, savedMethod.ProviderAlias, pendingPayment.TransactionId);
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
                    // Without an answer from the gateway this says nothing about an earlier attempt with the same key
                    Status = chargeResult.ResultObject == null ? UnconfirmedPaymentResults.NotChargedStatus : null,
                    IsPaymentAttemptOver = chargeResult.ResultObject != null,
                    ErrorMessage = errorMessage
                });
            }

            isCharged = true;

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
            if (!primaryPaymentCommitted && !isCharged && giftCardService != null && redeemedGiftCards.Count > 0)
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
        return null;
        }

        if (earlyLockedResult != null)
        {
            return earlyLockedResult;
        }

        if (isPaidByGiftCards)
        {
            await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoiceId, CancellationToken.None);
            guardService.SetConfirmationToken(invoiceId);
            guardService.ClearBasketCookieAndSession(invoice.BasketId);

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

        if (!recordResult.Success || recordResult.ResultObject == null)
        {
            // The gift cards stay on the invoice when the card was charged: together they pay for it
            if (!isCharged && giftCardService != null && redeemedGiftCards.Count > 0)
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
            return CheckoutApiResult.WithStatus(StatusCodes.Status500InternalServerError, UnconfirmedPaymentResults.Create(invoiceId));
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
        var isSavedCovered = postSavedPaymentStatus == InvoicePaymentStatus.Paid ||
                             UnconfirmedPaymentResults.IsPaidWithLaterRefund(postSavedPaymentStatus, recordResult.ResultObject);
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
        guardService.ClearBasketCookieAndSession(invoice.BasketId);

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
    /// The gateway may have charged an earlier attempt with this key, and only recognises it for the same invoice. So a
    /// retry keeps that invoice while the price and the delivery are unchanged, also when the basket was saved again since.
    /// </summary>
    private async Task<Invoice?> FindInvoiceOfUnclearAttemptAsync(
        Basket basket,
        CheckoutSession session,
        string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (await paymentService.FindUnclearAttemptInvoiceAsync(basket.Id, idempotencyKey, cancellationToken) is not { } invoiceId ||
            await invoiceService.GetInvoiceAsync(invoiceId, cancellationToken) is not { } invoice ||
            guardService.ValidateInvoicePayable(invoice) != null ||
            CheckoutInvoicePricingParityHelper.ValidateUnstampedInvoicePricing(invoice, basket) != null ||
            CheckoutInvoicePricingParityHelper.ValidateBasketInvoiceJurisdictionAndTotalsParity(invoice, basket, session) != null)
        {
            return null;
        }

        if (invoiceService is not ICheckoutInvoiceService checkoutInvoiceService)
        {
            return invoice;
        }

        await checkoutInvoiceService.BeginPaymentAttemptAsync(invoiceId, session.BillingAddress, session.ShippingAddress, cancellationToken);
        return await invoiceService.GetInvoiceAsync(invoiceId, cancellationToken);
    }

    /// <summary>
    /// Sends the shopper to the page that waits for a payment and explains what became of it.
    /// </summary>
    private CheckoutApiResult CreateReturnPageResult(Guid invoiceId, string? providerAlias, string? transactionId)
    {
        var returnUrl = StoreRoutingHelper.BuildCheckoutUrl(
            httpContextAccessor?.HttpContext,
            $"return?invoiceId={invoiceId}&provider={Uri.EscapeDataString(providerAlias ?? string.Empty)}");
        if (!string.IsNullOrWhiteSpace(transactionId))
        {
            returnUrl += $"&transactionId={Uri.EscapeDataString(transactionId)}";
        }

        return CheckoutApiResult.Ok(new ProcessPaymentResultDto
        {
            Success = true,
            InvoiceId = invoiceId,
            TransactionId = transactionId,
            Status = "pending",
            RedirectUrl = returnUrl
        });
    }

    private static CheckoutApiResult CreateBasketChangedResult(Guid invoiceId) =>
        CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
        {
            Success = false,
            InvoiceId = invoiceId,
            Status = UnconfirmedPaymentResults.NotChargedStatus,
            ErrorMessage = "Your basket was just changed, so this payment was not started. Please check your order and try again."
        });

    /// <returns>
    /// False when another tab saved the basket at the same moment. It can have another total now, so the shopper decides.
    /// After 3D Secure the money may be taken, and then this is an error like any other.
    /// </returns>
    private async Task<bool> TrySyncSavedPaymentMethodSelectionAsync(
        Basket basket,
        CheckoutSession session,
        string providerAlias,
        string methodAlias,
        ProcessSavedPaymentMethodDto request,
        CancellationToken cancellationToken)
    {
        try
        {
            await SyncSavedPaymentMethodSelectionAsync(basket, session, providerAlias, methodAlias, cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException ex) when (string.IsNullOrWhiteSpace(request.ConfirmedPaymentIntentId))
        {
            logger.LogWarning(ex, "Basket {BasketId} changed while a saved card payment started. Nothing was charged.", basket.Id);
            if (checkoutSessionService != null)
            {
                // The basket has no prices for this method yet. Without a selection, the next request makes them.
                await checkoutSessionService.SaveSelectedPaymentMethodAsync(basket.Id, null, null, cancellationToken);
            }

            return false;
        }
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
