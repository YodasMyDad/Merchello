using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Storefront.Services.Interfaces;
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
    IGiftCardService? giftCardService = null) : ICheckoutSavedPaymentService
{
    private static readonly SemaphoreSlim[] SavedCheckoutInvoiceLocks =
        Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static SemaphoreSlim GetSavedCheckoutInvoiceLock(Guid invoiceId) =>
        SavedCheckoutInvoiceLocks[(invoiceId.GetHashCode() & int.MaxValue) % SavedCheckoutInvoiceLocks.Length];

    /// <inheritdoc />
    public async Task<CheckoutApiResult> GetPaymentOptionsAsync(CancellationToken cancellationToken = default)
    {
        var result = new CheckoutPaymentOptionsDto();

        var methods = await providerManager.GetCheckoutPaymentMethodsAsync(cancellationToken);
        var providers = await providerManager.GetEnabledProvidersAsync(cancellationToken);

        foreach (var method in methods.Where(m => m.IconMediaKey.HasValue))
        {
            method.IconMediaUrl = guardService.ResolveMediaUrl(method.IconMediaKey!.Value);
        }

        result.Providers = methods.ToList();
        result.CanSavePaymentMethods = methods.Any(m => m.SupportsVaulting);

        var member = await memberManager.GetCurrentMemberAsync();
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

            if (currentBasket != null && checkoutSessionService != null)
            {
                session = await checkoutSessionService.GetSessionAsync(currentBasket.Id, cancellationToken);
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

            var sessionValidation = guardService.ValidateCheckoutSession(session);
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

            // Ensure payment method fee matches the submitted saved method's provider before reusing/creating invoice
            var savedMethodAlias = savedMethod.MethodType.ToString();
            if (!string.Equals(session.SelectedPaymentProviderAlias, savedMethod.ProviderAlias, StringComparison.OrdinalIgnoreCase))
            {
                session.SelectedPaymentProviderAlias = savedMethod.ProviderAlias;
                session.SelectedPaymentMethodAlias = savedMethodAlias;
                if (checkoutSessionService != null)
                {
                    await checkoutSessionService.SaveSelectedPaymentMethodAsync(
                        currentBasket.Id,
                        savedMethod.ProviderAlias,
                        savedMethodAlias,
                        cancellationToken);
                }

                var shippingOverride = currentBasket.Shipping > 0m || !guardService.BasketRequiresShipping(currentBasket)
                    ? currentBasket.Shipping
                    : (decimal?)null;
                await checkoutService.CalculateBasketAsync(new CalculateBasketParameters
                {
                    Basket = currentBasket,
                    CountryCode = session.ShippingAddress.CountryCode ?? currentBasket.ShippingAddress.CountryCode,
                    RegionCode = session.ShippingAddress.CountyState?.RegionCode ?? currentBasket.ShippingAddress.CountyState?.RegionCode,
                    ShippingAmountOverride = shippingOverride,
                    SelectedPaymentProviderAlias = savedMethod.ProviderAlias,
                    SelectedPaymentMethodAlias = savedMethodAlias
                }, cancellationToken);
                currentBasket.DateUpdated = DateTime.UtcNow;
                await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = currentBasket }, cancellationToken);
            }

            invoice = await invoiceService.GetUnpaidInvoiceForBasketAsync(currentBasket.Id, cancellationToken);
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
            if (savedChargeAmount <= 0m)
            {
                await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoiceId, cancellationToken);
                guardService.SetConfirmationToken(invoiceId);
                guardService.ClearBasketCookieAndSession();

                return CheckoutApiResult.Ok(new ProcessPaymentResultDto
                {
                    Success = true,
                    InvoiceId = invoiceId,
                    PaymentId = redeemedGiftCards.FirstOrDefault()?.PaymentId,
                    TransactionId = $"gc-full-{invoiceId:N}",
                    RedirectUrl = $"/checkout/confirmation/{invoiceId}",
                    HasPostPurchaseOffers = false
                });
            }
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

        var savedInvoiceLock = GetSavedCheckoutInvoiceLock(invoiceId);
        await savedInvoiceLock.WaitAsync(cancellationToken);
        CrudResult<Payment> recordResult;
        string transactionId;
        try
        {
            var chargeResult = await savedPaymentMethodService.ChargeAsync(
                new ChargeSavedMethodParameters
                {
                    SavedPaymentMethodId = request.SavedPaymentMethodId,
                    InvoiceId = invoiceId,
                    Amount = savedChargeAmount,
                    Description = $"Payment for Invoice #{invoice.InvoiceNumber}",
                    IdempotencyKey = request.IdempotencyKey
                },
                cancellationToken);

            if (!chargeResult.Success ||
                chargeResult.ResultObject == null ||
                !chargeResult.ResultObject.Success ||
                chargeResult.ResultObject.Status != PaymentResultStatus.Completed)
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

            var paymentResult = chargeResult.ResultObject;
            transactionId = paymentResult.TransactionId ?? string.Empty;
            if (string.IsNullOrWhiteSpace(transactionId))
            {
                var idempotencyKey = invoiceId + ":" + request.SavedPaymentMethodId + ":" +
                    (request.IdempotencyKey ?? string.Empty);
                var hashBytes = System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(idempotencyKey));
                transactionId = "saved_" + Convert.ToHexString(hashBytes)[..16].ToLowerInvariant();
            }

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
                    IdempotencyKey = request.IdempotencyKey,
                    Amount = recordedAmount,
                    Description = $"Saved payment for Invoice #{invoice.InvoiceNumber}",
                    SettlementCurrencyCode = paymentResult.SettlementCurrency,
                    SettlementExchangeRate = paymentResult.SettlementExchangeRate,
                    SettlementAmount = paymentResult.SettlementAmount,
                    SettlementExchangeRateSource = hasSettlementData ? savedMethod.ProviderAlias : null,
                    RiskScore = paymentResult.RiskScore,
                    RiskScoreSource = paymentResult.RiskScoreSource
                },
                cancellationToken);
        }
        catch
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

            return CheckoutApiResult.Ok(new ProcessPaymentResultDto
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

        var postSavedPaymentStatus = await paymentService.GetInvoicePaymentStatusAsync(invoiceId, cancellationToken);
        if (postSavedPaymentStatus != InvoicePaymentStatus.Paid)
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

        await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoiceId, cancellationToken);
        guardService.SetConfirmationToken(invoiceId);
        guardService.ClearBasketCookieAndSession();

        var redirectUrl = await guardService.ResolvePostPurchaseRedirectAsync(
            invoiceId,
            savedMethod.ProviderAlias,
            request.SavedPaymentMethodId,
            cancellationToken);

        return CheckoutApiResult.Ok(new ProcessPaymentResultDto
        {
            Success = true,
            InvoiceId = invoiceId,
            PaymentId = recordResult.ResultObject.Id,
            TransactionId = transactionId,
            RedirectUrl = redirectUrl,
            HasPostPurchaseOffers = !string.IsNullOrWhiteSpace(redirectUrl) &&
                                    redirectUrl.StartsWith("/checkout/post-purchase/", StringComparison.OrdinalIgnoreCase)
        });
    }

    private static string? FormatExpiry(int? month, int? year)
    {
        if (!month.HasValue || !year.HasValue)
        {
            return null;
        }
        return $"{month.Value:D2}/{year.Value % 100:D2}";
    }

    private static bool IsExpired(int? month, int? year)
    {
        if (!month.HasValue || !year.HasValue)
        {
            return false;
        }
        if (month.Value < 1 || month.Value > 12 || year.Value < 1 || year.Value > 9999)
        {
            return true;
        }
        var now = DateTime.UtcNow;
        var expiryDate = new DateTime(year.Value, month.Value, 1).AddMonths(1);
        return now >= expiryDate;
    }
}
