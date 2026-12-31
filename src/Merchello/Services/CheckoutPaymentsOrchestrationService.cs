using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Dtos;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Security;

namespace Merchello.Services;

/// <summary>
/// Orchestrates checkout payment workflows for the public checkout API.
/// </summary>
public class CheckoutPaymentsOrchestrationService(
    IPaymentProviderManager providerManager,
    IPaymentService paymentService,
    ISavedPaymentMethodService savedPaymentMethodService,
    IInvoiceService invoiceService,
    ICheckoutService checkoutService,
    ICheckoutSessionService checkoutSessionService,
    ICustomerService customerService,
    IStorefrontContextService storefrontContextService,
    IMerchelloNotificationPublisher notificationPublisher,
    IMemberManager memberManager,
    IHttpContextAccessor httpContextAccessor,
    ICheckoutPaymentGuardService guardService,
    ICheckoutExpressPaymentService expressPaymentService,
    ICheckoutSavedPaymentService savedPaymentService,
    ILogger<CheckoutPaymentsOrchestrationService> logger,
    ICheckoutDtoMapper? checkoutDtoMapper = null,
    IGiftCardService? giftCardService = null,
    ICheckoutDiscountService? checkoutDiscountService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IStoreContext? storeContext = null,
    ICurrencyService? currencyService = null,
    IBasketCalculationService? basketCalculationService = null,
    IStatementService? statementService = null,
    ISubscriptionService? subscriptionService = null,
    ICustomerOrderVisibilityService? orderVisibilityService = null,
    IAgentCheckoutPaymentStarter? agentCheckoutPaymentStarter = null) : ICheckoutPaymentsOrchestrationService, ICheckoutPaymentSessionCheckService
{
    private const string AlreadyCompletedMessage = "This order has already been completed.";
    private const string AlreadyCompletedMessageKey = "checkout.recoveryCompletedHeading";

    private static readonly SemaphoreSlim[] ReturnInvoiceLocks =
        Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static SemaphoreSlim GetReturnInvoiceLock(Guid invoiceId) =>
        ReturnInvoiceLocks[(invoiceId.GetHashCode() & int.MaxValue) % ReturnInvoiceLocks.Length];

    private HttpContext CurrentHttpContext =>
        httpContextAccessor.HttpContext ?? throw new InvalidOperationException("No active HTTP context.");


    /// <summary>
    /// Get available payment methods for checkout.
    /// Only returns methods where ShowInCheckout is true (excludes backoffice-only methods like Manual Payment).
    /// </summary>
    public async Task<IReadOnlyCollection<PaymentMethodDto>> GetPaymentMethodsAsync(CancellationToken cancellationToken = default)
    {
        var methods = await providerManager.GetCheckoutPaymentMethodsAsync(cancellationToken);
        var currentBasket = await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken);
        var hasSubscriptions = guardService.BasketHasSubscriptionProducts(currentBasket);

        IReadOnlyCollection<PaymentMethodDto> effectiveMethods = methods;
        if (hasSubscriptions)
        {
            var providers = await providerManager.GetEnabledProvidersAsync(cancellationToken);
            var allowedAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var provider in providers)
            {
                if (guardService.ProviderSupportsSubscriptions(provider) &&
                    await guardService.ValidateSubscriptionProviderForProductsAsync(provider, currentBasket, invoice: null, cancellationToken) == null)
                {
                    allowedAliases.Add(provider.Metadata.Alias);
                }
            }

            effectiveMethods = methods
                .Where(m => allowedAliases.Contains(m.ProviderAlias) && m.SupportsSubscriptions)
                .ToList();
        }

        // Resolve custom icon URLs for methods with IconMediaKey
        foreach (var method in effectiveMethods.Where(m => m.IconMediaKey.HasValue))
        {
            method.IconMediaUrl = guardService.ResolveMediaUrl(method.IconMediaKey!.Value);
        }

        return effectiveMethods;
    }

    /// <summary>
    /// Create a payment session for an invoice
    /// </summary>
    public async Task<CheckoutApiResult> CreatePaymentSessionAsync(
        Guid invoiceId,
        InitiatePaymentDto request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.ProviderAlias))
        {
            return CheckoutApiResult.BadRequest("ProviderAlias is required.");
        }

        if (string.IsNullOrWhiteSpace(request.ReturnUrl))
        {
            return CheckoutApiResult.BadRequest("ReturnUrl is required.");
        }

        if (string.IsNullOrWhiteSpace(request.CancelUrl))
        {
            return CheckoutApiResult.BadRequest("CancelUrl is required.");
        }

        if (!await IsSafeRedirectUrlAsync(request.ReturnUrl, cancellationToken))
        {
            return CheckoutApiResult.BadRequest("ReturnUrl must be a valid relative path, same-origin HTTP(S) URL, or configured Store Website URL.");
        }

        if (!await IsSafeRedirectUrlAsync(request.CancelUrl, cancellationToken))
        {
            return CheckoutApiResult.BadRequest("CancelUrl must be a valid relative path, same-origin HTTP(S) URL, or configured Store Website URL.");
        }

        // Fetch invoice and validate ownership
        var invoice = await invoiceService.GetInvoiceAsync(invoiceId, cancellationToken);

        if (invoice == null)
        {
            return CheckoutApiResult.NotFound("Invoice not found.");
        }

        // Validate invoice state before allowing payment (allows unpaid $0 free-trial invoices with zero recorded payments)
        var sessionPayableError = guardService.ValidateInvoicePayable(invoice);
        if (sessionPayableError != null)
        {
            logger.LogWarning("CreatePaymentSession blocked for invoice {InvoiceId}: {Reason}", invoiceId, sessionPayableError);
            return CheckoutApiResult.BadRequest(sessionPayableError);
        }

        // Validate that the current checkout session owns this invoice.
        var currentBasket = await checkoutService.GetBasket(
            new GetBasketParameters(),
            cancellationToken);
        var ownership = await guardService.ValidateInvoiceCheckoutOwnershipAsync(
            invoice,
            invoiceId,
            "CreatePaymentSession",
            currentBasket,
            session: null,
            cancellationToken);
        if (!ownership.IsAuthorized)
        {
            return CheckoutApiResult.Forbidden(ownership.ErrorMessage);
        }

        if (await GetInvoicePaymentHoldAsync(invoice, cancellationToken) is { } paymentHold)
        {
            return CheckoutApiResult.BadRequest(paymentHold);
        }

        // Verify provider and storefront checkout method are enabled and allowed
        var provider = await providerManager.GetProviderAsync(
            request.ProviderAlias,
            requireEnabled: true,
            cancellationToken);

        if (provider == null)
        {
            return CheckoutApiResult.BadRequest($"Payment provider '{request.ProviderAlias}' is not available.");
        }

        var (authorizedMethod, methodAuthError) = guardService.ResolveAuthorizedStorefrontMethod(provider, request.MethodAlias);
        if (authorizedMethod == null)
        {
            return CheckoutApiResult.BadRequest(methodAuthError ?? "Selected payment method is not available in checkout.");
        }

        var resolvedMethodAlias = authorizedMethod.Alias;

        var sessionMethodParityError = guardService.ValidateInvoicePaymentMethodParity(
            invoice,
            request.ProviderAlias,
            resolvedMethodAlias);
        if (sessionMethodParityError != null)
        {
            return CheckoutApiResult.BadRequest(sessionMethodParityError);
        }

        var sessionPricingError = await ValidateUnstampedInvoicePricingAsync(
            invoice,
            currentBasket,
            request.ProviderAlias,
            resolvedMethodAlias,
            cancellationToken);
        if (sessionPricingError != null)
        {
            return CheckoutApiResult.BadRequest(sessionPricingError);
        }

        var currentSessionForParity = currentBasket != null
            ? await checkoutSessionService.GetSessionAsync(currentBasket.Id, cancellationToken)
            : null;
        var sessionJurisdictionError = CheckoutInvoicePricingParityHelper.ValidateBasketInvoiceJurisdictionAndTotalsParity(
            invoice,
            currentBasket,
            currentSessionForParity);
        if (sessionJurisdictionError != null)
        {
            return CheckoutApiResult.BadRequest(sessionJurisdictionError);
        }

        var isSubscriptionOrder = guardService.BasketHasSubscriptionProducts(currentBasket) ||
                                  guardService.InvoiceHasSubscriptionProducts(invoice);
        if (isSubscriptionOrder)
        {
            if (!guardService.ProviderSupportsSubscriptions(provider) || !authorizedMethod.SupportsSubscriptions)
            {
                return CheckoutApiResult.BadRequest("The selected payment method does not support recurring subscriptions. Please choose a supported payment method.");
            }

            var subProviderError = await guardService.ValidateSubscriptionProviderForProductsAsync(provider, currentBasket, invoice, cancellationToken);
            if (subProviderError != null)
            {
                return CheckoutApiResult.BadRequest(subProviderError);
            }
        }

        var shouldSavePaymentMethod = (request.SavePaymentMethod || isSubscriptionOrder)
            && provider.Metadata.SupportsVaultedPayments
            && provider.Setting?.IsVaultingEnabled == true;

        if (shouldSavePaymentMethod &&
            await guardService.IsGuestOnlyCheckoutAsync(currentBasket, invoice, cancellationToken: cancellationToken))
        {
            shouldSavePaymentMethod = false;
        }

        var ownCustomerId = await FindOwnCustomerIdAsync(currentBasket, invoice, cancellationToken);
        if (shouldSavePaymentMethod && ownCustomerId == null)
        {
            // Somebody else's card is only kept for the renewals of this order
            shouldSavePaymentMethod = isSubscriptionOrder && await memberManager.GetCurrentMemberAsync() != null;
        }

        if (invoice.Total <= 0m &&
            !guardService.IsEligibleForZeroBalanceSubscriptionVaultCheckout(
                currentBasket,
                invoice,
                hasVaultedPaymentMethod: shouldSavePaymentMethod,
                remainingBalanceDue: invoice.Total))
        {
            return CheckoutApiResult.BadRequest(
                "Zero-total orders must be completed via the zero-total checkout flow, or require a saved payment method for a subscription.");
        }

        var trustedWebhookUrl = await ResolveTrustedWebhookUrlAsync(provider.Metadata.WebhookPath, cancellationToken);

        // Create payment session
        var result = await paymentService.CreatePaymentSessionAsync(
            new CreatePaymentSessionParameters
            {
                InvoiceId = invoiceId,
                ProviderAlias = request.ProviderAlias,
                MethodAlias = resolvedMethodAlias,
                ReturnUrl = request.ReturnUrl,
                CancelUrl = request.CancelUrl,
                WebhookUrl = trustedWebhookUrl,
                SavePaymentMethod = shouldSavePaymentMethod,
                IsSavingOptional = !isSubscriptionOrder,
                SignedInCustomerId = ownCustomerId,
                CustomerEmail = invoice.BillingAddress?.Email,
                CustomerName = invoice.BillingAddress?.Name
            },
            cancellationToken);

        var response = new PaymentSessionResultDto
        {
            Success = result.Success,
            InvoiceId = invoiceId,
            SessionId = result.SessionId,
            IntegrationType = result.IntegrationType,
            RedirectUrl = result.RedirectUrl,
            ClientToken = result.ClientToken,
            ClientSecret = result.ClientSecret,
            JavaScriptSdkUrl = result.JavaScriptSdkUrl,
            SdkConfiguration = result.SdkConfiguration,
            AdapterUrl = result.AdapterUrl,
            // Use result values if set, otherwise fall back to request values
            ProviderAlias = result.ProviderAlias ?? request.ProviderAlias,
            MethodAlias = result.MethodAlias ?? request.MethodAlias,
            FormFields = result.FormFields?.Select(f => new CheckoutFormFieldDto
            {
                Key = f.Key,
                Label = f.Label,
                Description = f.Description,
                FieldType = f.FieldType.ToString(),
                IsRequired = f.IsRequired,
                DefaultValue = f.DefaultValue,
                Placeholder = f.Placeholder,
                ValidationPattern = f.ValidationPattern,
                ValidationMessage = f.ValidationMessage,
                Options = f.Options?.Select(o => new SelectOption
                {
                    Value = o.Value,
                    Label = o.Label
                }).ToList()
            }).ToList(),
            ErrorMessage = result.ErrorMessage
        };

        if (!result.Success)
        {
            logger.LogWarning(
                "Payment session creation failed for invoice {InvoiceId} with provider {Provider}: {Error}",
                invoiceId,
                request.ProviderAlias,
                result.ErrorMessage);
        }
        else
        {
            guardService.RecordPaymentSessionReturnProof(invoiceId, result.SessionId, result.ClientSecret);
            await SavePaymentSessionAsync(invoiceId, request.ProviderAlias, result.SessionId, checkoutState: null, cancellationToken);
            logger.LogInformation(
                "Payment session created for invoice {InvoiceId} with provider {Provider}, SessionId: {SessionId}",
                invoiceId,
                request.ProviderAlias,
                result.SessionId);
        }

        return CheckoutApiResult.Ok(response);
    }

    /// <summary>
    /// Handle return from payment gateway after successful payment
    /// </summary>
    public async Task<PaymentReturnResultDto> HandleReturnAsync(
        PaymentReturnQueryDto query,
        CancellationToken cancellationToken = default)
    {
        var trueLayerPaymentId = CurrentHttpContext.Request.Query["payment_id"].FirstOrDefault()?.Trim();
        var providerAlias = query.Provider ?? CurrentHttpContext.Request.Query["provider"].ToString();
        var isTrueLayerReturn = !string.IsNullOrWhiteSpace(trueLayerPaymentId) &&
                                (string.IsNullOrWhiteSpace(providerAlias) ||
                                 string.Equals(providerAlias, Core.Constants.PaymentProviders.Aliases.TrueLayer, StringComparison.OrdinalIgnoreCase));
        var transactionId = !string.IsNullOrWhiteSpace(query.TransactionId)
            ? query.TransactionId
            : CurrentHttpContext.Request.Query["payment_intent"].FirstOrDefault()
              ?? CurrentHttpContext.Request.Query["setup_intent"].FirstOrDefault()
              ?? trueLayerPaymentId;

        logger.LogInformation(
            "Payment return received: InvoiceId={InvoiceId}, TransactionId={TransactionId}, Provider={Provider}",
            query.InvoiceId,
            transactionId,
            query.Provider);

        // Whoever got the link from staff pays on their own device, which the checkout has never seen
        var isPaidByLink = string.Equals(query.Source, PaymentLinks.ReturnSource, StringComparison.OrdinalIgnoreCase);
        if (isPaidByLink && !await IsOwnOrderAsync(query.InvoiceId, cancellationToken))
        {
            return new PaymentReturnResultDto { Success = true, Message = PaidByLinkMessage, IsUnknownVisitor = true };
        }

        // If we have a transaction ID (including Stripe payment_intent return query param), check if payment was already recorded (via webhook)
        if (!string.IsNullOrEmpty(transactionId))
        {
            var existingPayment = await paymentService.GetPaymentByTransactionIdAsync(
                transactionId,
                cancellationToken);

            if (existingPayment != null)
            {
                if (query.InvoiceId.HasValue && existingPayment.InvoiceId != query.InvoiceId.Value)
                {
                    logger.LogWarning(
                        "HandleReturn: transaction {TransactionId} belongs to invoice {ActualInvoiceId}, not requested invoice {RequestedInvoiceId}.",
                        transactionId,
                        existingPayment.InvoiceId,
                        query.InvoiceId.Value);

                    return new PaymentReturnResultDto
                    {
                        Success = false,
                        Message = "Payment reference does not match this order."
                    };
                }

                var paymentInvoice = await invoiceService.GetInvoiceAsync(existingPayment.InvoiceId, cancellationToken);
                if (paymentInvoice == null || !await guardService.ValidateReturnOwnershipAsync(paymentInvoice, cancellationToken))
                {
                    logger.LogWarning(
                        "HandleReturn: ownership check failed for transaction {TransactionId} / invoice {InvoiceId}",
                        transactionId,
                        existingPayment.InvoiceId);

                    if (isTrueLayerReturn && !query.InvoiceId.HasValue)
                    {
                        return CreateUnidentifiedTrueLayerReturn();
                    }

                    return CreateUnknownVisitorReturn();
                }

                return await CompleteRecordedPaymentReturnAsync(paymentInvoice, existingPayment, isInvoiceLocked: false);
            }
        }

        // Handle Stripe $0 SetupIntent 3DS/redirect returns when webhook has not arrived yet
        if (!string.IsNullOrEmpty(transactionId) &&
            transactionId.StartsWith("seti_", StringComparison.Ordinal) &&
            query.InvoiceId.HasValue &&
            (string.IsNullOrWhiteSpace(providerAlias) ||
             string.Equals(providerAlias, Core.Constants.PaymentProviders.Aliases.Stripe, StringComparison.OrdinalIgnoreCase)))
        {
            var setupInvoiceLock = GetReturnInvoiceLock(query.InvoiceId.Value);
            await setupInvoiceLock.WaitAsync(cancellationToken);
            try
            {
                var existingAfterLock = await paymentService.GetPaymentByTransactionIdAsync(transactionId, cancellationToken);
                if (existingAfterLock != null)
                {
                    if (existingAfterLock.InvoiceId != query.InvoiceId.Value)
                    {
                        return new PaymentReturnResultDto
                        {
                            Success = false,
                            Message = "Payment reference does not match this order."
                        };
                    }

                    var lockedInvoice = await invoiceService.GetInvoiceAsync(existingAfterLock.InvoiceId, cancellationToken);
                    if (lockedInvoice == null || !await guardService.ValidateReturnOwnershipAsync(lockedInvoice, cancellationToken))
                    {
                        return CreateUnknownVisitorReturn();
                    }

                    var postReturnCt = CancellationToken.None;
                    var (isSettledPaid, _) = existingAfterLock.PaymentSuccess
                        ? await IsInvoiceCoveredAfterPaymentAsync(lockedInvoice, null, existingAfterLock, postReturnCt)
                        : (false, InvoicePaymentStatus.Unpaid);
                    string? existingRedirectUrl = null;
                    if (isSettledPaid)
                    {
                        await invoiceService.PublishDeferredInvoiceNotificationsAsync(existingAfterLock.InvoiceId, postReturnCt);
                        guardService.SetConfirmationToken(existingAfterLock.InvoiceId);
                        guardService.ClearBasketCookieAndSession(lockedInvoice.BasketId);
                        existingRedirectUrl = await ResolvePostPurchaseRedirectSafeAsync(
                            existingAfterLock.InvoiceId,
                            existingAfterLock.PaymentProviderAlias ?? Core.Constants.PaymentProviders.Aliases.Stripe,
                            null,
                            postReturnCt);
                    }

                    return new PaymentReturnResultDto
                    {
                        Success = isSettledPaid,
                        Message = isSettledPaid ? "Payment completed successfully." : "Payment method setup was not completed.",
                        InvoiceId = existingAfterLock.InvoiceId,
                        PaymentId = existingAfterLock.Id,
                        RedirectUrl = existingRedirectUrl,
                        HasPostPurchaseOffers = IsPostPurchaseRedirect(existingRedirectUrl)
                    };
                }

                var setupInvoice = await invoiceService.GetInvoiceAsync(query.InvoiceId.Value, cancellationToken);
                if (setupInvoice == null || !await guardService.ValidateReturnOwnershipAsync(setupInvoice, cancellationToken))
                {
                    return CreateUnknownVisitorReturn(query.InvoiceId);
                }

                var setupPayableErr = guardService.ValidateInvoicePayable(setupInvoice);
                if (setupPayableErr != null)
                {
                    return new PaymentReturnResultDto
                    {
                        Success = false,
                        Message = setupPayableErr,
                        InvoiceId = setupInvoice.Id
                    };
                }

                var setupPaymentStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
                {
                    Payments = setupInvoice.Payments ?? [],
                    InvoiceTotal = setupInvoice.Total,
                    CurrencyCode = setupInvoice.CurrencyCode,
                    StoreCurrencyCode = setupInvoice.StoreCurrencyCode
                });
                var setupBalanceDue = Math.Max(0m, setupPaymentStatus.BalanceDue);

                // P0-3: When a 100% store-credit / gift-card subscription went through Stripe SetupIntent 3DS redirect,
                // redeem session gift cards inside setupInvoiceLock before validating $0 remaining balance due,
                // compensating atomically if eligibility or Stripe SetupIntent confirmation fails.
                var setupRedeemedGiftCards = new List<CheckoutGiftCardHelper.RedeemedGiftCardEntry>();
                if (setupBalanceDue > 0m &&
                    await RedeemReturnSessionGiftCardsAsync(setupInvoice, setupRedeemedGiftCards, cancellationToken) is { } gcOutcome)
                {
                    if (!gcOutcome.Success)
                    {
                        return new PaymentReturnResultDto
                        {
                            Success = false,
                            Message = gcOutcome.ErrorMessage ?? "Unable to redeem applied gift card.",
                            InvoiceId = setupInvoice.Id
                        };
                    }

                    setupBalanceDue = Math.Max(0m, gcOutcome.RemainingBalanceDue);
                }

                if (!guardService.IsEligibleForZeroBalanceSubscriptionVaultCheckout(
                        null,
                        setupInvoice,
                        hasVaultedPaymentMethod: true,
                        remainingBalanceDue: setupBalanceDue))
                {
                    if (giftCardService != null && setupRedeemedGiftCards.Count > 0)
                    {
                        await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                            giftCardService,
                            paymentService,
                            logger,
                            setupInvoice.Id,
                            setupRedeemedGiftCards,
                            CancellationToken.None);
                    }

                    return new PaymentReturnResultDto
                    {
                        Success = false,
                        Message = "This order is not eligible for a $0 subscription setup.",
                        InvoiceId = setupInvoice.Id
                    };
                }

                var setupReturnHash = Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(
                        System.Text.Encoding.UTF8.GetBytes($"{setupInvoice.Id:N}:{transactionId}")))[..24].ToLowerInvariant();
                CrudResult<Payment> setupProcessResult;
                try
                {
                    setupProcessResult = await paymentService.ProcessPaymentAsync(
                        new ProcessPaymentRequest
                        {
                            InvoiceId = setupInvoice.Id,
                            ProviderAlias = Core.Constants.PaymentProviders.Aliases.Stripe,
                            MethodAlias = "cards",
                            PaymentMethodToken = transactionId,
                            Amount = 0m,
                            CurrencyCode = setupInvoice.CurrencyCode,
                            CustomerId = setupInvoice.CustomerId,
                            CustomerEmail = setupInvoice.BillingAddress?.Email,
                            CustomerName = setupInvoice.BillingAddress?.Name,
                            SavePaymentMethod = true,
                            SetAsDefaultMethod = true,
                            IdempotencyKey = $"stripe-setup-return:{setupReturnHash}",
                            IsConfirmation = true
                        },
                        cancellationToken);
                }
                catch
                {
                    if (giftCardService != null && setupRedeemedGiftCards.Count > 0)
                    {
                        await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                            giftCardService,
                            paymentService,
                            logger,
                            setupInvoice.Id,
                            setupRedeemedGiftCards,
                            CancellationToken.None);
                    }

                    throw;
                }

                if (!setupProcessResult.Success && UnconfirmedPaymentResults.IsUnconfirmed(setupProcessResult.ResultObject))
                {
                    return CreatePaymentProcessingReturn(setupInvoice.Id);
                }

                if (!setupProcessResult.Success || setupProcessResult.ResultObject == null)
                {
                    if (giftCardService != null && setupRedeemedGiftCards.Count > 0)
                    {
                        await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                            giftCardService,
                            paymentService,
                            logger,
                            setupInvoice.Id,
                            setupRedeemedGiftCards,
                            CancellationToken.None);
                    }

                    return new PaymentReturnResultDto
                    {
                        Success = false,
                        Message = setupProcessResult.Messages.FirstOrDefault()?.Message ?? "Unable to confirm Stripe payment method setup.",
                        InvoiceId = setupInvoice.Id
                    };
                }

                var postSetupCt = CancellationToken.None;
                var savedStripeMethodId = await SaveReturnedStripeMethodAsync(
                    setupInvoice,
                    setupProcessResult.ResultObject.PaymentResult?.VaultedMethodDetails,
                    postSetupCt);

                await invoiceService.PublishDeferredInvoiceNotificationsAsync(setupInvoice.Id, postSetupCt);
                guardService.SetConfirmationToken(setupInvoice.Id);
                guardService.ClearBasketCookieAndSession(setupInvoice.BasketId);
                var stripeRedirectUrl = await ResolvePostPurchaseRedirectSafeAsync(
                    setupInvoice.Id,
                    Core.Constants.PaymentProviders.Aliases.Stripe,
                    savedStripeMethodId,
                    postSetupCt);

                return new PaymentReturnResultDto
                {
                    Success = true,
                    Message = "Payment method saved and subscription started successfully.",
                    InvoiceId = setupInvoice.Id,
                    PaymentId = setupProcessResult.ResultObject.Id,
                    RedirectUrl = stripeRedirectUrl,
                    HasPostPurchaseOffers = IsPostPurchaseRedirect(stripeRedirectUrl)
                };
            }
            finally
            {
                setupInvoiceLock.Release();
            }
        }

        // PayPal $0 trial / subscription vault setup return (locked & idempotent across reloads/concurrent returns)
        if (string.Equals(providerAlias, Core.Constants.PaymentProviders.Aliases.PayPal, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(CurrentHttpContext.Request.Query["vaultSetup"].FirstOrDefault(), "true", StringComparison.OrdinalIgnoreCase))
        {
            var approvalTokenId = CurrentHttpContext.Request.Query["approval_token_id"].FirstOrDefault()?.Trim()
                ?? CurrentHttpContext.Request.Query["token"].FirstOrDefault()?.Trim()
                ?? query.SessionId?.Trim();
            if (!query.InvoiceId.HasValue || string.IsNullOrWhiteSpace(approvalTokenId))
            {
                return new PaymentReturnResultDto
                {
                    Success = false,
                    Message = "PayPal payment method verification details are missing.",
                    InvoiceId = query.InvoiceId
                };
            }

            var paypalInvoiceLock = GetReturnInvoiceLock(query.InvoiceId.Value);
            await paypalInvoiceLock.WaitAsync(cancellationToken);
            try
            {
                var paypalInvoice = await invoiceService.GetInvoiceAsync(query.InvoiceId.Value, cancellationToken);
                if (paypalInvoice == null || !await guardService.ValidateReturnOwnershipAsync(paypalInvoice, cancellationToken))
                {
                    return CreateUnknownVisitorReturn(query.InvoiceId);
                }

                // Idempotent replay: if a $0 PayPal vault payment was already recorded for this invoice, return confirmation cleanly
                var existingPaypalVaultPayment = (paypalInvoice.Payments ?? [])
                    .FirstOrDefault(p =>
                        p.PaymentSuccess &&
                        p.PaymentType == PaymentType.Payment &&
                        string.Equals(p.PaymentProviderAlias, Core.Constants.PaymentProviders.Aliases.PayPal, StringComparison.OrdinalIgnoreCase) &&
                        (p.TransactionId?.StartsWith("pp_vault_", StringComparison.Ordinal) == true || p.Amount == 0m));
                if (existingPaypalVaultPayment != null)
                {
                    var replayCt = CancellationToken.None;
                    await invoiceService.PublishDeferredInvoiceNotificationsAsync(paypalInvoice.Id, replayCt);
                    guardService.SetConfirmationToken(paypalInvoice.Id);
                    guardService.ClearBasketCookieAndSession(paypalInvoice.BasketId);
                    var replayRedirectUrl = await ResolvePostPurchaseRedirectSafeAsync(
                        paypalInvoice.Id,
                        Core.Constants.PaymentProviders.Aliases.PayPal,
                        null,
                        replayCt);

                    return new PaymentReturnResultDto
                    {
                        Success = true,
                        Message = "Free trial started successfully.",
                        InvoiceId = paypalInvoice.Id,
                        PaymentId = existingPaypalVaultPayment.Id,
                        RedirectUrl = replayRedirectUrl,
                        HasPostPurchaseOffers = IsPostPurchaseRedirect(replayRedirectUrl)
                    };
                }

                var paypalPayableErr = guardService.ValidateInvoicePayable(paypalInvoice);
                if (paypalPayableErr != null)
                {
                    return new PaymentReturnResultDto
                    {
                        Success = false,
                        Message = paypalPayableErr,
                        InvoiceId = paypalInvoice.Id
                    };
                }

                var paypalPaymentStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
                {
                    Payments = paypalInvoice.Payments ?? [],
                    InvoiceTotal = paypalInvoice.Total,
                    CurrencyCode = paypalInvoice.CurrencyCode,
                    StoreCurrencyCode = paypalInvoice.StoreCurrencyCode
                });
                var paypalBalanceDue = Math.Max(0m, paypalPaymentStatus.BalanceDue);

                if (!guardService.IsEligibleForZeroBalanceSubscriptionVaultCheckout(
                        null,
                        paypalInvoice,
                        hasVaultedPaymentMethod: true,
                        remainingBalanceDue: paypalBalanceDue))
                {
                    return new PaymentReturnResultDto
                    {
                        Success = false,
                        Message = "This order is not eligible for a $0 subscription setup.",
                        InvoiceId = paypalInvoice.Id
                    };
                }

                var (paypalMethod, savedPaypalId, confirmError) = await ConfirmPayPalSetupAsync(paypalInvoice, approvalTokenId, cancellationToken);
                if (paypalMethod == null)
                {
                    return new PaymentReturnResultDto
                    {
                        Success = false,
                        Message = confirmError ?? "Unable to save PayPal payment method.",
                        InvoiceId = paypalInvoice.Id
                    };
                }

                var postVaultCt = CancellationToken.None;
                var vaultTxId = $"pp_vault_{paypalMethod.ProviderMethodId}";
                var tokenHash = Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(
                        System.Text.Encoding.UTF8.GetBytes($"{paypalInvoice.Id:N}:{approvalTokenId}")))[..24].ToLowerInvariant();
                var boundedIdempotencyKey = $"pp-vault-trial:{tokenHash}";
                var recordTrialRes = await paymentService.RecordPaymentAsync(
                    new RecordPaymentParameters
                    {
                        InvoiceId = paypalInvoice.Id,
                        ProviderAlias = Core.Constants.PaymentProviders.Aliases.PayPal,
                        MethodDisplayName = paypalMethod.DisplayLabel,
                        TransactionId = vaultTxId,
                        IdempotencyKey = boundedIdempotencyKey,
                        Amount = 0m,
                        Description = $"$0 subscription checkout (payment method on file: {paypalMethod.DisplayLabel})",
                        CaptureStatus = PaymentCaptureStatus.Captured,
                        PaymentResult = new PaymentResult
                        {
                            Success = true,
                            TransactionId = vaultTxId,
                            Amount = 0m,
                            Status = PaymentResultStatus.Completed,
                            VaultedMethodDetails = paypalMethod
                        }
                    },
                    postVaultCt);

                if (!recordTrialRes.Success || recordTrialRes.ResultObject == null)
                {
                    return new PaymentReturnResultDto
                    {
                        Success = false,
                        Message = recordTrialRes.Messages.FirstOrDefault()?.Message ?? "Unable to finalize free trial checkout.",
                        InvoiceId = paypalInvoice.Id
                    };
                }

                if (subscriptionService != null && savedPaypalId.HasValue)
                {
                    await subscriptionService.LinkSavedPaymentMethodForInvoiceAsync(
                        paypalInvoice.Id,
                        savedPaypalId.Value,
                        paypalMethod.ProviderCustomerId,
                        postVaultCt);
                }

                await invoiceService.PublishDeferredInvoiceNotificationsAsync(paypalInvoice.Id, postVaultCt);
                guardService.SetConfirmationToken(paypalInvoice.Id);
                guardService.ClearBasketCookieAndSession(paypalInvoice.BasketId);
                var ppRedirectUrl = await ResolvePostPurchaseRedirectSafeAsync(
                    paypalInvoice.Id,
                    Core.Constants.PaymentProviders.Aliases.PayPal,
                    savedPaypalId,
                    postVaultCt);

                return new PaymentReturnResultDto
                {
                    Success = true,
                    Message = "Free trial started successfully.",
                    InvoiceId = paypalInvoice.Id,
                    PaymentId = recordTrialRes.ResultObject.Id,
                    RedirectUrl = ppRedirectUrl,
                    HasPostPurchaseOffers = IsPostPurchaseRedirect(ppRedirectUrl)
                };
            }
            finally
            {
                paypalInvoiceLock.Release();
            }
        }

        if (string.Equals(providerAlias, "amazonpay", StringComparison.OrdinalIgnoreCase))
        {
            var sessionId = query.SessionId;
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                sessionId = CurrentHttpContext.Request.Query["amazonCheckoutSessionId"].FirstOrDefault()
                    ?? CurrentHttpContext.Request.Query["checkoutSessionId"].FirstOrDefault();
            }

            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return new PaymentReturnResultDto
                {
                    Success = false,
                    Message = "Amazon Pay checkout session ID is required.",
                    InvoiceId = query.InvoiceId
                };
            }

            if (!query.InvoiceId.HasValue)
            {
                return new PaymentReturnResultDto
                {
                    Success = false,
                    Message = "InvoiceId is required to complete Amazon Pay payment."
                };
            }

            var invoice = await invoiceService.GetInvoiceAsync(query.InvoiceId.Value, cancellationToken);
            if (invoice == null)
            {
                return new PaymentReturnResultDto
                {
                    Success = false,
                    Message = "Invoice not found.",
                    InvoiceId = query.InvoiceId
                };
            }

            // Verify return ownership before revealing payment state or charging Amazon Pay.
            if (!await guardService.ValidateReturnOwnershipAsync(invoice, cancellationToken))
            {
                logger.LogWarning(
                    "HandleReturn (AmazonPay): ownership check failed for invoice {InvoiceId}",
                    invoice.Id);

                return CreateUnknownVisitorReturn();
            }

            // If payment already recorded, return success without re-processing
            var existingPayments = await paymentService.GetPaymentsForInvoiceAsync(invoice.Id, cancellationToken);
            if (invoice.IsCancelled)
            {
                return CreateCancelledOrderReturn(invoice, LatePaymentHandler.GetHeldGatewayMoney(existingPayments) > 0m);
            }

            var existingAmazonPayment = existingPayments.FirstOrDefault(p =>
                string.Equals(p.PaymentProviderAlias, providerAlias, StringComparison.OrdinalIgnoreCase) &&
                p.PaymentSuccess);

            if (existingAmazonPayment != null &&
                (await IsInvoiceCoveredAfterPaymentAsync(invoice, null, existingAmazonPayment, CancellationToken.None)).IsCovered)
            {
                var postAmazonCt = CancellationToken.None;
                await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoice.Id, postAmazonCt);
                guardService.SetConfirmationToken(invoice.Id);
                guardService.ClearBasketCookieAndSession(invoice.BasketId);
                var existingRedirectUrl = await ResolvePostPurchaseRedirectSafeAsync(
                    invoice.Id,
                    providerAlias,
                    null,
                    postAmazonCt);

                return new PaymentReturnResultDto
                {
                    Success = true,
                    Message = "Payment completed successfully.",
                    InvoiceId = invoice.Id,
                    PaymentId = existingAmazonPayment.Id,
                    RedirectUrl = existingRedirectUrl,
                    HasPostPurchaseOffers = IsPostPurchaseRedirect(existingRedirectUrl)
                };
            }

            var amazonPayableError = guardService.ValidateInvoicePayable(invoice);
            if (amazonPayableError != null)
            {
                return new PaymentReturnResultDto
                {
                    Success = false,
                    Message = amazonPayableError,
                    InvoiceId = invoice.Id
                };
            }

            var amazonStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = existingPayments,
                InvoiceTotal = invoice.Total,
                CurrencyCode = invoice.CurrencyCode,
                StoreCurrencyCode = invoice.StoreCurrencyCode
            });
            var amazonChargeAmount = amazonStatus.BalanceDue > 0m ? amazonStatus.BalanceDue : invoice.Total;

            var methodAlias = CurrentHttpContext.Request.Query["methodAlias"].FirstOrDefault();
            var processResult = await paymentService.ProcessPaymentAsync(
                new ProcessPaymentRequest
                {
                    InvoiceId = invoice.Id,
                    ProviderAlias = providerAlias,
                    MethodAlias = methodAlias,
                    SessionId = sessionId,
                    Amount = amazonChargeAmount,
                    CurrencyCode = invoice.CurrencyCode,
                    CustomerEmail = invoice.BillingAddress?.Email,
                    CustomerName = invoice.BillingAddress?.Name,
                    Description = $"Payment for Invoice {invoice.InvoiceNumber}"
                },
                cancellationToken);

            if (processResult.Success && processResult.ResultObject != null)
            {
                if (processResult.ResultObject.InvoiceId != invoice.Id)
                {
                    logger.LogError(
                        "HandleReturn (AmazonPay): payment {PaymentId} belongs to invoice {ActualInvoiceId}, not {ExpectedInvoiceId}.",
                        processResult.ResultObject.Id,
                        processResult.ResultObject.InvoiceId,
                        invoice.Id);

                    return new PaymentReturnResultDto
                    {
                        Success = false,
                        Message = "Payment could not be verified for this order.",
                        InvoiceId = invoice.Id
                    };
                }

                if (processResult.ResultObject.PaymentResult?.Status == PaymentResultStatus.Pending)
                {
                    return new PaymentReturnResultDto
                    {
                        Success = true,
                        Message = "Payment is being processed. Please wait for confirmation.",
                        InvoiceId = invoice.Id
                    };
                }

                var postAmazonPayCt = CancellationToken.None;
                var (isAmazonCovered, amazonPostStatus) = await IsInvoiceCoveredAfterPaymentAsync(
                    invoice,
                    amazonChargeAmount,
                    processResult.ResultObject,
                    postAmazonPayCt);
                if (!isAmazonCovered)
                {
                    if (giftCardService != null)
                    {
                        await CheckoutGiftCardHelper.CompensateUnpaidInvoiceGiftCardPaymentsAsync(
                            giftCardService,
                            paymentService,
                            logger,
                            invoice.Id,
                            CancellationToken.None);
                    }

                    logger.LogWarning(
                        "HandleReturn (AmazonPay): invoice {InvoiceId} is not fully paid after processing (Status={Status}).",
                        invoice.Id,
                        amazonPostStatus);

                    return new PaymentReturnResultDto
                    {
                        Success = false,
                        Message = "Payment did not cover the order total. Please contact support.",
                        InvoiceId = invoice.Id
                    };
                }

                // Publish deferred invoice/order notifications now that payment is confirmed
                await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoice.Id, postAmazonPayCt);
                guardService.SetConfirmationToken(invoice.Id);
                guardService.ClearBasketCookieAndSession(invoice.BasketId);
                var completedRedirectUrl = await ResolvePostPurchaseRedirectSafeAsync(
                    invoice.Id,
                    providerAlias,
                    null,
                    postAmazonPayCt);

                return new PaymentReturnResultDto
                {
                    Success = true,
                    Message = "Payment completed successfully.",
                    InvoiceId = invoice.Id,
                    PaymentId = processResult.ResultObject.Id,
                    RedirectUrl = completedRedirectUrl,
                    HasPostPurchaseOffers = IsPostPurchaseRedirect(completedRedirectUrl)
                };
            }

            var amazonOutcome = processResult.ResultObject?.PaymentResult;
            if (amazonOutcome is null || amazonOutcome.IsTransientFailure)
            {
                return await ResolveUnansweredReturnAsync(invoice, providerAlias);
            }

            await RecordFailedReturnAsync(invoice.Id, providerAlias, amazonOutcome, sessionId);

            if (amazonOutcome.Status != PaymentResultStatus.RequiresAction && giftCardService != null)
            {
                await CheckoutGiftCardHelper.CompensateUnpaidInvoiceGiftCardPaymentsAsync(
                    giftCardService,
                    paymentService,
                    logger,
                    invoice.Id,
                    CancellationToken.None);
            }

            var errorMessage = processResult.Messages
                .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message
                ?? "Payment processing failed.";

            return new PaymentReturnResultDto
            {
                Success = false,
                Message = errorMessage,
                InvoiceId = invoice.Id
            };
        }

        // TrueLayer Hosted Payment Page return (?payment_id={tlPaymentId} without dynamic query params on return_uri)
        if (isTrueLayerReturn)
        {
            var trueLayerProvider = await providerManager.GetProviderAsync(
                Core.Constants.PaymentProviders.Aliases.TrueLayer,
                requireEnabled: true,
                cancellationToken);
            if (trueLayerProvider != null)
            {
                var resolvedInvoiceId = query.InvoiceId;
                if (!resolvedInvoiceId.HasValue)
                {
                    var activeBasket = await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken);
                    if (activeBasket != null)
                    {
                        var activeSession = await checkoutSessionService.GetSessionAsync(activeBasket.Id, cancellationToken);
                        if (activeSession.InvoiceId.HasValue && activeSession.InvoiceId.Value != Guid.Empty)
                        {
                            resolvedInvoiceId = activeSession.InvoiceId.Value;
                        }
                    }
                }

                if (resolvedInvoiceId.HasValue)
                {
                    return await ReconcileRedirectReturnWithProviderAsync(
                        resolvedInvoiceId.Value,
                        Core.Constants.PaymentProviders.Aliases.TrueLayer,
                        Core.Constants.PaymentProviders.MethodAliases.TrueLayerPayByBank,
                        trueLayerPaymentId!,
                        "truelayer-return",
                        cancellationToken,
                        isInvoiceInferred: !query.InvoiceId.HasValue);
                }

                return CreateUnidentifiedTrueLayerReturn();
            }
        }

        // Stripe redirect return (Payment Element redirect e.g. Pay by Bank / 3DS2 with ?payment_intent=pi_*,
        // or Stripe Checkout Session redirect e.g. Pay by Bank / Cards with ?sessionId=cs_*)
        if (string.Equals(providerAlias, Core.Constants.PaymentProviders.Aliases.Stripe, StringComparison.OrdinalIgnoreCase) &&
            query.InvoiceId.HasValue)
        {
            var stripeReturnToken = !string.IsNullOrWhiteSpace(transactionId) &&
                                    transactionId.StartsWith("pi_", StringComparison.Ordinal)
                ? transactionId.Trim()
                : !string.IsNullOrWhiteSpace(query.SessionId) &&
                  query.SessionId.StartsWith("cs_", StringComparison.Ordinal)
                    ? query.SessionId.Trim()
                    : null;

            if (!string.IsNullOrWhiteSpace(stripeReturnToken))
            {
                var stripeProvider = await providerManager.GetProviderAsync(
                    Core.Constants.PaymentProviders.Aliases.Stripe,
                    requireEnabled: true,
                    cancellationToken);
                if (stripeProvider != null)
                {
                    return await ReconcileRedirectReturnWithProviderAsync(
                        query.InvoiceId.Value,
                        Core.Constants.PaymentProviders.Aliases.Stripe,
                        CurrentHttpContext.Request.Query["methodAlias"].FirstOrDefault(),
                        stripeReturnToken,
                        "stripe-return",
                        cancellationToken);
                }
            }
        }

        if (query.InvoiceId.HasValue && ResolveReturnedGatewayReference(providerAlias) is { } gatewayReference)
        {
            var redirectProvider = await providerManager.GetProviderAsync(providerAlias, requireEnabled: true, cancellationToken);
            if (redirectProvider != null)
            {
                return await ReconcileRedirectReturnWithProviderAsync(
                    query.InvoiceId.Value,
                    providerAlias.ToLowerInvariant(),
                    CurrentHttpContext.Request.Query["methodAlias"].FirstOrDefault(),
                    gatewayReference,
                    $"{providerAlias.ToLowerInvariant()}-return",
                    cancellationToken);
            }
        }

        // Generic redirect provider return: check by invoice ID for webhook-processed payments
        var returnedInvoiceId = query.InvoiceId ??
            (string.IsNullOrEmpty(transactionId) ? await FindPaidInvoiceOfBrowserAsync(cancellationToken) : null);
        if (returnedInvoiceId.HasValue)
        {
            var invoice = await invoiceService.GetInvoiceAsync(returnedInvoiceId.Value, cancellationToken);
            if (invoice != null)
            {
                var existingPayments = await paymentService.GetPaymentsForInvoiceAsync(invoice.Id, cancellationToken);
                var successfulPayment = existingPayments.FirstOrDefault(p =>
                    p.PaymentSuccess &&
                    (string.IsNullOrWhiteSpace(providerAlias) ||
                     string.Equals(p.PaymentProviderAlias, providerAlias, StringComparison.OrdinalIgnoreCase)));

                if (!invoice.IsCancelled &&
                    successfulPayment != null &&
                    (await IsInvoiceCoveredAfterPaymentAsync(invoice, null, successfulPayment, CancellationToken.None)).IsCovered)
                {
                    if (!await guardService.ValidateReturnOwnershipAsync(invoice, cancellationToken))
                    {
                        return CreateUnknownVisitorReturn();
                    }

                    var postGenericCt = CancellationToken.None;
                    await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoice.Id, postGenericCt);
                    guardService.SetConfirmationToken(invoice.Id);
                    guardService.ClearBasketCookieAndSession(invoice.BasketId);
                    var returnRedirectUrl = await ResolvePostPurchaseRedirectSafeAsync(
                        invoice.Id,
                        successfulPayment.PaymentProviderAlias ?? providerAlias ?? string.Empty,
                        null,
                        postGenericCt);

                    return new PaymentReturnResultDto
                    {
                        Success = true,
                        Message = "Payment completed successfully.",
                        InvoiceId = invoice.Id,
                        PaymentId = successfulPayment.Id,
                        RedirectUrl = returnRedirectUrl,
                        HasPostPurchaseOffers = IsPostPurchaseRedirect(returnRedirectUrl)
                    };
                }

                if (!await guardService.ValidateReturnOwnershipAsync(invoice, cancellationToken))
                {
                    var refusal = CreateUnknownVisitorReturn();
                    refusal.Message = invoice.IsCancelled ? "This order has been cancelled." : refusal.Message;
                    return refusal;
                }

                if (invoice.IsCancelled)
                {
                    // This gateway cannot be asked, so its webhook decides whether money was taken
                    return LatePaymentHandler.GetHeldGatewayMoney(existingPayments) > 0m
                        ? CreateCancelledOrderReturn(invoice, hasPaid: true)
                        : CreatePaymentProcessingReturn(invoice.Id);
                }

                // Payment not yet recorded - it may be processed asynchronously via webhook (e.g., SEPA/ACH/bank transfer).
                return await ResolveUnansweredReturnAsync(invoice, providerAlias, isPaidByLink);
            }

            return new PaymentReturnResultDto
            {
                Success = false,
                Message = "Order not found."
            };
        }

        // No invoiceId or transactionId present in return query. The gateway may have taken money all the same, and an
        // answer that sounds like a refusal would make the shopper pay again.
        return string.IsNullOrWhiteSpace(providerAlias)
            ? new PaymentReturnResultDto
            {
                Success = false,
                Message = "Unable to locate payment reference. Please check your order confirmation email."
            }
            : new PaymentReturnResultDto { Success = true, Message = PaymentProcessingMessage };
    }

    private async Task<bool> IsOwnOrderAsync(Guid? invoiceId, CancellationToken cancellationToken) =>
        invoiceId is { } id &&
        await invoiceService.GetInvoiceAsync(id, cancellationToken) is { } invoice &&
        await guardService.ValidateReturnOwnershipAsync(invoice, cancellationToken);

    /// <summary>
    /// A wallet payment whose answer got lost: the page never heard of its order, but the browser still has the cookie of
    /// the basket. A member who was signed in before shopping has no such cookie; the last order of the account is theirs.
    /// </summary>
    private async Task<Guid?> FindPaidInvoiceOfBrowserAsync(CancellationToken cancellationToken)
    {
        var cookieName = StorefrontCookieHelper.ResolveCookieName(Core.Constants.Cookies.BasketId, storeContext);
        if (Guid.TryParse(CurrentHttpContext.Request.Cookies[cookieName], out var cookieBasketId) &&
            await invoiceService.GetPaidInvoiceForBasketAsync(cookieBasketId, cancellationToken) is { } paid)
        {
            return paid.Id;
        }

        if (await CheckoutGiftCardHelper.ResolveAuthenticatedCustomerIdAsync(memberManager, customerService, cancellationToken) is not { } customerId)
        {
            return null;
        }

        var last = (await invoiceService.QueryInvoices(
            new InvoiceQueryParameters { CustomerId = customerId, AmountPerPage = 1, OrderBy = InvoiceOrderBy.DateDesc },
            cancellationToken))?.Items.FirstOrDefault();
        return last?.BasketId is { } basketId && last.DateCreated > DateTime.UtcNow - LostAnswerWindow
            ? (await invoiceService.GetPaidInvoiceForBasketAsync(basketId, cancellationToken))?.Id
            : null;
    }

    /// <summary>
    /// Handle cancel from payment gateway
    /// </summary>
    public async Task<PaymentReturnResultDto> HandleCancelAsync(
        PaymentReturnQueryDto query,
        CancellationToken cancellationToken = default)
    {
        logger.LogInformation(
            "Payment cancelled: InvoiceId={InvoiceId}, TransactionId={TransactionId}, Provider={Provider}",
            query.InvoiceId,
            query.TransactionId,
            query.Provider);

        var cancelInvoiceId = query.InvoiceId;
        if (!cancelInvoiceId.HasValue)
        {
            var activeBasket = await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken);
            if (activeBasket != null)
            {
                var activeSession = await checkoutSessionService.GetSessionAsync(activeBasket.Id, cancellationToken);
                if (activeSession.InvoiceId.HasValue && activeSession.InvoiceId.Value != Guid.Empty)
                {
                    cancelInvoiceId = activeSession.InvoiceId.Value;
                }
            }
        }

        if (cancelInvoiceId.HasValue && giftCardService != null)
        {
            var cancelledInvoice = await invoiceService.GetInvoiceAsync(cancelInvoiceId.Value, cancellationToken);
            if (cancelledInvoice != null &&
                await guardService.ValidateReturnOwnershipAsync(cancelledInvoice, cancellationToken))
            {
                await CheckoutGiftCardHelper.CompensateUnpaidInvoiceGiftCardPaymentsAsync(
                    giftCardService,
                    paymentService,
                    logger,
                    cancelInvoiceId.Value,
                    CancellationToken.None);
            }
            else
            {
                logger.LogWarning(
                    "HandleCancel: skipped gift card compensation for invoice {InvoiceId} because ownership validation failed.",
                    cancelInvoiceId.Value);
            }
        }

        return new PaymentReturnResultDto
        {
            Success = false,
            Message = "Payment was cancelled.",
            InvoiceId = cancelInvoiceId
        };
    }

    /// <summary>
    /// Initiate payment from checkout.
    /// Creates an invoice from the current basket, then creates a payment session.
    /// </summary>
    public async Task<CheckoutApiResult> InitiatePaymentAsync(
        InitiatePaymentDto request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.ProviderAlias))
        {
            return CheckoutApiResult.BadRequest(new PaymentSessionResultDto
            {
                Success = false,
                ErrorMessage = "ProviderAlias is required."
            });
        }

        if (string.IsNullOrWhiteSpace(request.ReturnUrl))
        {
            return CheckoutApiResult.BadRequest(new PaymentSessionResultDto
            {
                Success = false,
                ErrorMessage = "ReturnUrl is required."
            });
        }

        if (string.IsNullOrWhiteSpace(request.CancelUrl))
        {
            return CheckoutApiResult.BadRequest(new PaymentSessionResultDto
            {
                Success = false,
                ErrorMessage = "CancelUrl is required."
            });
        }

        if (!await IsSafeRedirectUrlAsync(request.ReturnUrl, cancellationToken))
        {
            return CheckoutApiResult.BadRequest(new PaymentSessionResultDto
            {
                Success = false,
                ErrorMessage = "ReturnUrl must be a valid relative path, same-origin HTTP(S) URL, or configured Store Website URL."
            });
        }

        if (!await IsSafeRedirectUrlAsync(request.CancelUrl, cancellationToken))
        {
            return CheckoutApiResult.BadRequest(new PaymentSessionResultDto
            {
                Success = false,
                ErrorMessage = "CancelUrl must be a valid relative path, same-origin HTTP(S) URL, or configured Store Website URL."
            });
        }

        // Get the current basket
        var basket = await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken);

        if (basket == null || basket.LineItems.Count == 0)
        {
            return CheckoutApiResult.BadRequest(new PaymentSessionResultDto
            {
                Success = false,
                ErrorMessage = "No items in basket."
            });
        }

        // Get checkout session
        var session = await BasketPickup.GetSessionAsync(checkoutSessionService, basket, cancellationToken);

        // Verify provider and storefront checkout method FIRST so DirectForm methods (e.g., Purchase Order)
        // can return their form field definitions immediately without prematurely requiring session progression or billing address completion.
        // ProcessDirectPaymentAsync enforces full address, digital auth, and stock validation before creating an invoice.
        var provider = await providerManager.GetProviderAsync(
            request.ProviderAlias,
            requireEnabled: true,
            cancellationToken);

        if (provider == null)
        {
            return CheckoutApiResult.BadRequest(new PaymentSessionResultDto
            {
                Success = false,
                ErrorMessage = $"Payment provider '{request.ProviderAlias}' is not available."
            });
        }

        var (methodDefinition, methodAuthError) = guardService.ResolveAuthorizedStorefrontMethod(provider, request.MethodAlias);
        if (methodDefinition == null)
        {
            return CheckoutApiResult.BadRequest(new PaymentSessionResultDto
            {
                Success = false,
                ErrorMessage = methodAuthError ?? "Selected payment method is not available in checkout."
            });
        }

        var resolvedMethodAlias = methodDefinition.Alias;

        // Check if this is a deferred DirectForm payment method (e.g., Purchase Order).
        // Deferred DirectForm types skip address/stock validation and invoice creation until ProcessDirectPayment.
        // Invoice-backed DirectForm types (RequiresInvoiceBeforeSession = true) create/reuse the invoice up front
        // so CreatePaymentSessionAsync receives the real InvoiceId, balance due, and currency.
        var deferInvoiceForDirectForm =
            methodDefinition.IntegrationType == PaymentIntegrationType.DirectForm &&
            !methodDefinition.RequiresInvoiceBeforeSession;

        UseBasketAddressesWhenSessionIsEmpty(basket, session);

        if (!deferInvoiceForDirectForm)
        {
            // Validate checkout session has progressed far enough for payment.
            // If the session is still at the Information step, the customer hasn't completed
            // address entry or shipping selection (prevents stage-skipping via direct API calls).
            if (session.CurrentStep < CheckoutStep.Shipping &&
                string.IsNullOrWhiteSpace(session.BillingAddress.Email))
            {
                return CheckoutApiResult.BadRequest(new PaymentSessionResultDto
                {
                    Success = false,
                    ErrorMessage = "Your checkout session has expired. Please restart checkout."
                });
            }

            // Validate digital products require an authenticated customer account
            if (await checkoutService.BasketHasDigitalProductsAsync(
                    new BasketHasDigitalProductsParameters { Basket = basket },
                    cancellationToken))
            {
                if (!await guardService.IsAuthenticatedCustomerAsync(cancellationToken))
                {
                    return CheckoutApiResult.BadRequest(new PaymentSessionResultDto
                    {
                        Success = false,
                        ErrorMessage = "An account is required to purchase digital products. Please sign in or create an account."
                    });
                }
            }

            // Enforce subscription account login (and required consent when InitiatePayment submits a Redirect payment)
            var initiateConsentError = await guardService.ValidateSubscriptionAndConsentRequirementsAsync(
                basket,
                invoice: null,
                request.AcceptedTerms,
                request.AcceptedRecurringBilling,
                requireConsent: methodDefinition.IntegrationType == PaymentIntegrationType.Redirect,
                cancellationToken);
            if (initiateConsentError != null)
            {
                return CheckoutApiResult.BadRequest(new PaymentSessionResultDto
                {
                    Success = false,
                    ErrorMessage = initiateConsentError
                });
            }

            // Validate checkout session has all required address data
            var validation = await guardService.ValidateCheckoutSessionAsync(session, cancellationToken);
            if (!validation.IsValid)
            {
                logger.LogWarning(
                    "Checkout session validation failed for basket {BasketId}: {Error}",
                    basket.Id,
                    validation.ErrorMessage);

                return CheckoutApiResult.BadRequest(new PaymentSessionResultDto
                {
                    Success = false,
                    ErrorMessage = validation.ErrorMessage
                });
            }

            if (agentCheckoutPaymentStarter != null)
            {
                if (await agentCheckoutPaymentStarter.RefuseAsync(cancellationToken) is { } refusal)
                {
                    return CheckoutApiResult.BadRequest(new PaymentSessionResultDto
                    {
                        Success = false,
                        ErrorMessage = refusal.ErrorMessage,
                        ErrorMessageKey = refusal.ErrorMessageKey
                    });
                }

                basket = await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken) ?? basket;
            }
        }

        var isInitiateSubscriptionOrder = guardService.BasketHasSubscriptionProducts(basket);
        if (isInitiateSubscriptionOrder)
        {
            if (!guardService.ProviderSupportsSubscriptions(provider) || !methodDefinition.SupportsSubscriptions)
            {
                return CheckoutApiResult.BadRequest(new PaymentSessionResultDto
                {
                    Success = false,
                    ErrorMessage = "The selected payment method does not support recurring subscriptions. Please choose a supported payment method."
                });
            }

            var initSubProviderError = await guardService.ValidateSubscriptionProviderForProductsAsync(provider, basket, invoice: null, cancellationToken);
            if (initSubProviderError != null)
            {
                return CheckoutApiResult.BadRequest(new PaymentSessionResultDto
                {
                    Success = false,
                    ErrorMessage = initSubProviderError
                });
            }
        }

        var shouldSavePaymentMethod = (request.SavePaymentMethod || isInitiateSubscriptionOrder)
            && provider.Metadata.SupportsVaultedPayments
            && provider.Setting?.IsVaultingEnabled == true;

        if (shouldSavePaymentMethod &&
            await guardService.IsGuestOnlyCheckoutAsync(basket, cancellationToken: cancellationToken))
        {
            shouldSavePaymentMethod = false;
        }

        if (shouldSavePaymentMethod)
        {
            var member = await memberManager.GetCurrentMemberAsync();
            if (member == null)
            {
                shouldSavePaymentMethod = false;
            }
        }

        // Sync basket display currency with active storefront currency context before reusing or creating an invoice
        var initiateCurrencyCtx = await storefrontContextService.GetCurrencyContextAsync(cancellationToken);
        if (initiateCurrencyCtx != null && !string.IsNullOrWhiteSpace(initiateCurrencyCtx.CurrencyCode))
        {
            basket = await checkoutService.EnsureBasketCurrencyAsync(new EnsureBasketCurrencyParameters
            {
                Basket = basket,
                CurrencyCode = initiateCurrencyCtx.CurrencyCode,
                CurrencySymbol = initiateCurrencyCtx.CurrencySymbol
            }, cancellationToken);
        }

        // Ensure server-side payment fee and payment-method discounts reflect the submitted provider/method
        if (!deferInvoiceForDirectForm)
        {
            await SyncSubmittedPaymentMethodAsync(
                basket,
                session,
                request.ProviderAlias,
                resolvedMethodAlias,
                cancellationToken);

            if (await QuoteTotalGuard.GetChangeAsync(
                    basket, session, checkoutSessionService, currencyService, cancellationToken, totalOnPage: request.QuoteTotalShown) is { } totalChange)
            {
                return CheckoutApiResult.BadRequest(new PaymentSessionResultDto
                {
                    Success = false,
                    ErrorMessage = totalChange,
                    ErrorMessageKey = QuoteTotalGuard.MessageKey
                });
            }
        }

        // Serialize invoice resolution, creation, and redirect gift-card redemption per basket
        // so concurrent initiate-payment calls cannot mint duplicate invoices or double-redeem gift cards.
        var result = await BasketCheckoutLocks.ExecuteLockedAsync(
            deferInvoiceForDirectForm ? Guid.Empty : basket.Id,
            async () =>
            {
        if (!deferInvoiceForDirectForm)
        {
            var existingPaidInvoice = await invoiceService.GetPaidInvoiceForBasketAsync(basket.Id, cancellationToken);
            if (existingPaidInvoice != null && guardService.ValidateInvoicePayable(existingPaidInvoice) != null)
            {
                return CheckoutApiResult.BadRequest(new PaymentSessionResultDto
                {
                    Success = false,
                    InvoiceId = existingPaidInvoice.Id,
                    ErrorMessage = AlreadyCompletedMessage,
                    ErrorMessageKey = AlreadyCompletedMessageKey
                });
            }

            if (await FindPaymentHoldAsync(basket.Id, cancellationToken) is { } paymentHold)
            {
                return CheckoutApiResult.BadRequest(new PaymentSessionResultDto
                {
                    Success = false,
                    ErrorMessage = paymentHold.Message,
                    ErrorMessageKey = paymentHold.MessageKey
                });
            }
        }

        // Check for an existing reusable unpaid invoice BEFORE stock availability check
        // so the customer's own unpaid reservation on the last remaining unit does not lock them out on retry.
        Invoice? existingUnpaidInvoice = !deferInvoiceForDirectForm
            ? CheckoutInvoicePricingParityHelper.ForThisBuyer(
                await invoiceService.GetUnpaidInvoiceForBasketAsync(basket.Id, cancellationToken), basket, session)
            : null;
        if (existingUnpaidInvoice != null &&
            guardService.ValidateInvoicePaymentMethodParity(existingUnpaidInvoice, request.ProviderAlias, resolvedMethodAlias) != null)
        {
            existingUnpaidInvoice = null;
        }

        // Re-validate stock availability before creating a new order (skip for deferred DirectForm field preview and
        // skip when reusing an invoice whose reservations already cover this basket's exact items).
        if (!deferInvoiceForDirectForm && existingUnpaidInvoice == null)
        {
            var availability = await storefrontContextService.GetBasketAvailabilityAsync(
                basket.LineItems,
                session.ShippingAddress.CountryCode,
                session.ShippingAddress.CountyState?.RegionCode,
                cancellationToken);

            if (!availability.AllItemsAvailable)
            {
                // If every item can ship to this location and the basket holds releasable unpaid invoice
                // reservations (e.g. customer edited shipping after an earlier attempt on the last unit),
                // defer stock enforcement to CreateOrderFromBasketAsync which atomically supersedes & reserves.
                var onlyStockBlocked = availability.Items.All(i => i.CanShipToLocation);
                var hasOwnReleasableReservations = onlyStockBlocked &&
                    await invoiceService.HasReleasableUnpaidInvoiceReservationsAsync(basket.Id, cancellationToken);

                if (!hasOwnReleasableReservations)
                {
                    var unavailableItems = availability.Items
                        .Where(i => !i.CanShipToLocation || !i.HasStock)
                        .Select(i => i.StatusMessage)
                        .ToList();

                    logger.LogWarning(
                        "Stock validation failed at checkout for basket {BasketId}: {UnavailableItems}",
                        basket.Id,
                        string.Join(", ", unavailableItems));

                    await notificationPublisher.PublishAsync(
                        new StockValidationFailedAtCheckoutNotification(basket.Id, unavailableItems),
                        cancellationToken);

                    return CheckoutApiResult.BadRequest(new PaymentSessionResultDto
                    {
                        Success = false,
                        ErrorMessage = "Some items in your basket are no longer available. Please review your basket and try again.",
                        UnavailableItems = unavailableItems
                    });
                }
            }
        }

        // What the page shows, before making the invoice changes the basket in memory
        var orderShown = CheckoutPaymentStateFingerprint.DescribeOrder(basket, session);

        // Get or create invoice from basket (skip for deferred DirectForm - will be created in ProcessDirectPayment)
        Invoice? invoice = null;
        if (!deferInvoiceForDirectForm)
        {
            // Release any prior unpaid gift-card-only holds on a superseded or abandoned redirect invoice
            // so customers who hit Back from a redirect gateway or changed basket items regain their balance immediately.
            if (giftCardService != null &&
                session.InvoiceId.HasValue &&
                session.InvoiceId.Value != Guid.Empty &&
                (existingUnpaidInvoice == null ||
                 session.InvoiceId.Value != existingUnpaidInvoice.Id ||
                 methodDefinition.IntegrationType != PaymentIntegrationType.Redirect))
            {
                await CheckoutGiftCardHelper.CompensateUnpaidInvoiceGiftCardPaymentsAsync(
                    giftCardService,
                    paymentService,
                    logger,
                    session.InvoiceId.Value,
                    CancellationToken.None);
            }

            invoice = existingUnpaidInvoice;

            if (invoice != null)
            {
                logger.LogInformation(
                    "Reusing existing unpaid invoice {InvoiceId} for basket {BasketId}",
                    invoice.Id,
                    basket.Id);
            }
            else
            {
                var createResult = await invoiceService.CreateOrderFromBasketAsync(basket, session, source: null, cancellationToken, suppressNotifications: true);
                if (!createResult.Success || createResult.ResultObject == null)
                {
                    var errorMsg = createResult.Messages.FirstOrDefault()?.Message ?? "Failed to create invoice";
                    logger.Log(QuoteAvailability.IsProblem(errorMsg) ? LogLevel.Information : LogLevel.Error, "Invoice creation failed for basket {BasketId}: {Error}", basket.Id, errorMsg);
                    return CheckoutApiResult.BadRequest(new PaymentSessionResultDto { Success = false, ErrorMessage = errorMsg });
                }

                invoice = createResult.ResultObject;
                logger.LogInformation(
                    "Invoice {InvoiceId} created from basket {BasketId}",
                    invoice.Id,
                    basket.Id);
            }

            // Store invoice ID in session for ownership validation during payment
            await checkoutSessionService.SetInvoiceIdAsync(basket.Id, invoice.Id, cancellationToken);

            if (OrderTotalGuard.GetNewTotal(
                    invoice, basket, request.OrderTotalShown, request.OrderCurrencyShown, currencyService) is { } newTotal)
            {
                return CheckoutApiResult.BadRequest(new PaymentSessionResultDto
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
        }
        else
        {
            logger.LogInformation(
                "DirectForm payment session for basket {BasketId} - invoice deferred until form validation",
                basket.Id);
        }

        // Only now is it known whose order it is
        var ownCustomerId = await FindOwnCustomerIdAsync(basket, invoice, cancellationToken);
        if (invoice != null && ownCustomerId == null && !isInitiateSubscriptionOrder)
        {
            shouldSavePaymentMethod = false;
        }

        // Split-tender gift card handling for redirect, hosted-fields, widget, and invoice-backed DirectForm sessions
        decimal? sessionAmountOverride = null;
        IReadOnlyList<CheckoutGiftCardHelper.GiftCardCoverage> giftCardCoverage = [];
        var redirectRedeemedGiftCards = new List<CheckoutGiftCardHelper.RedeemedGiftCardEntry>();
        if (invoice != null && !deferInvoiceForDirectForm && giftCardService != null && session.AppliedGiftCards.Count > 0)
        {
            var authCustomerId = await CheckoutGiftCardHelper.ResolveAuthenticatedCustomerIdAsync(memberManager, customerService, cancellationToken);
            if (methodDefinition.IntegrationType == PaymentIntegrationType.Redirect)
            {
                var gcOutcome = await CheckoutGiftCardHelper.RedeemSessionGiftCardsForInvoiceAsync(
                    giftCardService,
                    paymentService,
                    invoice,
                    session,
                    redirectRedeemedGiftCards,
                    authCustomerId,
                    cancellationToken).UnlessCancelledAsync(invoiceService, invoice.Id);
                if (!gcOutcome.Success)
                {
                    await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                        giftCardService,
                        paymentService,
                        logger,
                        invoice.Id,
                        redirectRedeemedGiftCards,
                        CancellationToken.None);
                    return CheckoutApiResult.BadRequest(new PaymentSessionResultDto
                    {
                        Success = false,
                        InvoiceId = invoice.Id,
                        ErrorMessage = gcOutcome.ErrorMessage ?? "Gift card redemption failed."
                    });
                }

                if (gcOutcome.RemainingBalanceDue <= 0m)
                {
                    if (isInitiateSubscriptionOrder)
                    {
                        if (shouldSavePaymentMethod && provider.Metadata.SupportsVaultedPayments)
                        {
                            // Allow $0 redirect vault setup (Stripe mode="setup" / PayPal Vault Setup)
                            // so gift-card-covered subscription orders still capture a recurring payment method.
                            sessionAmountOverride = 0m;
                        }
                        else
                        {
                            await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                                giftCardService,
                                paymentService,
                                logger,
                                invoice.Id,
                                redirectRedeemedGiftCards,
                                CancellationToken.None);
                            return CheckoutApiResult.BadRequest(new PaymentSessionResultDto
                            {
                                Success = false,
                                InvoiceId = invoice.Id,
                                ErrorMessage = "Subscription orders require a payment method on file for recurring billing."
                            });
                        }
                    }
                    else
                    {
                        await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoice.Id, CancellationToken.None);
                        guardService.SetConfirmationToken(invoice.Id);
                        guardService.ClearBasketCookieAndSession(invoice.BasketId);

                        return CheckoutApiResult.Ok(new PaymentSessionResultDto
                        {
                            Success = true,
                            InvoiceId = invoice.Id,
                            SessionId = $"gc-full-{invoice.Id:N}",
                            IntegrationType = PaymentIntegrationType.Redirect,
                            RedirectUrl = StoreRoutingHelper.BuildCheckoutUrl(httpContextAccessor.HttpContext, $"confirmation/{invoice.Id}"),
                            ProviderAlias = Core.Constants.PaymentProviders.Aliases.GiftCard,
                            MethodAlias = Core.Constants.PaymentProviders.Aliases.GiftCard
                        });
                    }
                }
                else
                {
                    sessionAmountOverride = gcOutcome.RemainingBalanceDue;
                }
            }
            else
            {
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
                        if (isInitiateSubscriptionOrder && shouldSavePaymentMethod && provider.Metadata.SupportsVaultedPayments)
                        {
                            sessionAmountOverride = 0m;
                        }
                        else
                        {
                            return CheckoutApiResult.BadRequest(new PaymentSessionResultDto
                            {
                                Success = false,
                                InvoiceId = invoice.Id,
                                ErrorMessage = "Your order is fully covered by gift cards. Complete the order directly without a payment gateway."
                            });
                        }
                    }
                    else
                    {
                        sessionAmountOverride = remainingAfterGc;
                    }
                }
            }
        }

        if (invoice != null && (sessionAmountOverride ?? invoice.Total) <= 0m &&
            !guardService.IsEligibleForZeroBalanceSubscriptionVaultCheckout(
                basket,
                invoice,
                hasVaultedPaymentMethod: shouldSavePaymentMethod,
                remainingBalanceDue: sessionAmountOverride ?? invoice.Total))
        {
            if (giftCardService != null && redirectRedeemedGiftCards.Count > 0)
            {
                await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                    giftCardService,
                    paymentService,
                    logger,
                    invoice.Id,
                    redirectRedeemedGiftCards,
                    CancellationToken.None);
            }

            return CheckoutApiResult.BadRequest(new PaymentSessionResultDto
            {
                Success = false,
                InvoiceId = invoice.Id,
                ErrorMessage = "Zero-total orders must be completed via the zero-total checkout flow, or require a saved payment method for recurring billing."
            });
        }

        if (invoice != null)
        {
            await CheckoutGiftCardHelper.SaveCoverageAsync(invoiceService, invoice, giftCardCoverage, cancellationToken);
        }

        var initiateWebhookUrl = await ResolveTrustedWebhookUrlAsync(provider.Metadata.WebhookPath, cancellationToken);

        // Create payment session
        PaymentSessionResult result;
        try
        {
            result = await paymentService.CreatePaymentSessionAsync(
                new CreatePaymentSessionParameters
                {
                    InvoiceId = invoice?.Id ?? Guid.Empty,
                    ProviderAlias = request.ProviderAlias,
                    MethodAlias = resolvedMethodAlias,
                    ReturnUrl = request.ReturnUrl,
                    CancelUrl = request.CancelUrl,
                    WebhookUrl = initiateWebhookUrl,
                    SavePaymentMethod = shouldSavePaymentMethod,
                    IsSavingOptional = !isInitiateSubscriptionOrder,
                    SignedInCustomerId = ownCustomerId,
                    CustomerEmail = session.BillingAddress.Email,
                    CustomerName = session.BillingAddress.Name,
                    AmountOverride = sessionAmountOverride
                },
                cancellationToken);
        }
        catch
        {
            if (invoice != null && giftCardService != null && redirectRedeemedGiftCards.Count > 0)
            {
                await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                    giftCardService,
                    paymentService,
                    logger,
                    invoice.Id,
                    redirectRedeemedGiftCards,
                    CancellationToken.None);
            }

            throw;
        }

        if (!result.Success && invoice != null && giftCardService != null && redirectRedeemedGiftCards.Count > 0)
        {
            await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                giftCardService,
                paymentService,
                logger,
                invoice.Id,
                redirectRedeemedGiftCards,
                CancellationToken.None);
        }

        // If a non-redirect method (e.g., PayPal Widget on a $0 trial subscription) dynamically switched to a
        // Redirect session, enforce mandatory Order Terms and Recurring Billing consent before returning RedirectUrl.
        if (result.Success &&
            result.IntegrationType == PaymentIntegrationType.Redirect &&
            methodDefinition.IntegrationType != PaymentIntegrationType.Redirect)
        {
            var dynamicRedirectConsentError = await guardService.ValidateSubscriptionAndConsentRequirementsAsync(
                basket,
                invoice,
                request.AcceptedTerms,
                request.AcceptedRecurringBilling,
                requireConsent: true,
                cancellationToken);
            if (dynamicRedirectConsentError != null)
            {
                if (invoice != null && giftCardService != null && redirectRedeemedGiftCards.Count > 0)
                {
                    await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                        giftCardService,
                        paymentService,
                        logger,
                        invoice.Id,
                        redirectRedeemedGiftCards,
                        CancellationToken.None);
                }

                return CheckoutApiResult.BadRequest(new PaymentSessionResultDto
                {
                    Success = false,
                    InvoiceId = invoice?.Id,
                    IntegrationType = PaymentIntegrationType.Redirect,
                    ProviderAlias = request.ProviderAlias,
                    MethodAlias = resolvedMethodAlias,
                    ErrorMessage = dynamicRedirectConsentError
                });
            }
        }

        var response = new PaymentSessionResultDto
        {
            Success = result.Success,
            InvoiceId = invoice?.Id,
            SessionId = result.SessionId,
            // A failed result has the default type, Redirect, which would tell checkout the method became a redirect
            IntegrationType = result.Success ? result.IntegrationType : methodDefinition.IntegrationType,
            RedirectUrl = result.RedirectUrl,
            ClientToken = result.ClientToken,
            ClientSecret = result.ClientSecret,
            JavaScriptSdkUrl = result.JavaScriptSdkUrl,
            SdkConfiguration = result.SdkConfiguration,
            AdapterUrl = result.AdapterUrl,
            // Use result values if set, otherwise fall back to request values
            ProviderAlias = result.ProviderAlias ?? request.ProviderAlias,
            MethodAlias = result.MethodAlias ?? request.MethodAlias,
            FormFields = result.FormFields?.Select(f => new CheckoutFormFieldDto
            {
                Key = f.Key,
                Label = f.Label,
                Description = f.Description,
                FieldType = f.FieldType.ToString(),
                IsRequired = f.IsRequired,
                DefaultValue = f.DefaultValue,
                Placeholder = f.Placeholder,
                ValidationPattern = f.ValidationPattern,
                ValidationMessage = f.ValidationMessage,
                Options = f.Options?.Select(o => new SelectOption
                {
                    Value = o.Value,
                    Label = o.Label
                }).ToList()
            }).ToList(),
            ErrorMessage = result.ErrorMessage,
            SupportsSessionCheck = true
        };

        if (!result.Success)
        {
            logger.LogWarning(
                "Payment session creation failed for {PaymentType} with provider {Provider}: {Error}",
                invoice != null ? $"invoice {invoice.Id}" : "DirectForm (no invoice yet)",
                request.ProviderAlias,
                result.ErrorMessage);
        }
        else
        {
            if (invoice != null)
            {
                guardService.RecordPaymentSessionReturnProof(invoice.Id, result.SessionId, result.ClientSecret);
                await SavePaymentSessionAsync(
                    invoice.Id,
                    request.ProviderAlias,
                    result.SessionId,
                    CheckoutPaymentStateFingerprint.Create(result.SessionId, orderShown, giftCardCoverage),
                    cancellationToken);
            }

            logger.LogInformation(
                "Payment session created for {PaymentType} with provider {Provider}, SessionId: {SessionId}",
                invoice != null ? $"invoice {invoice.Id}" : "DirectForm (invoice deferred)",
                request.ProviderAlias,
                result.SessionId);
        }

        return CheckoutApiResult.Ok(response);
            },
            cancellationToken);
        await OrderTotalGuard.RefreshBasketAsync(result, checkoutService, checkoutSessionService, cancellationToken);
        return result;
    }

    /// <inheritdoc />
    public async Task<CheckPaymentSessionResultDto> CheckPaymentSessionAsync(
        CheckPaymentSessionDto request,
        CancellationToken cancellationToken = default)
    {
        var basket = await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken);
        if (basket == null || basket.LineItems.Count == 0)
        {
            return new CheckPaymentSessionResultDto
            {
                ErrorMessage = "Your basket is empty, or this order has already been completed.",
                ErrorMessageKey = "checkout.basketEmptyOrCompleted"
            };
        }

        var paidInvoice = await invoiceService.GetPaidInvoiceForBasketAsync(basket.Id, cancellationToken);
        if (paidInvoice != null && guardService.ValidateInvoicePayable(paidInvoice) != null)
        {
            return new CheckPaymentSessionResultDto
            {
                ErrorMessage = AlreadyCompletedMessage,
                ErrorMessageKey = AlreadyCompletedMessageKey
            };
        }

        if (await FindPaymentHoldAsync(basket.Id, cancellationToken) is { } paymentHold)
        {
            return new CheckPaymentSessionResultDto
            {
                ErrorMessage = paymentHold.Message,
                ErrorMessageKey = paymentHold.MessageKey
            };
        }

        var session = await BasketPickup.GetSessionAsync(checkoutSessionService, basket, cancellationToken);
        UseBasketAddressesWhenSessionIsEmpty(basket, session);
        var invoice = await invoiceService.GetInvoiceAsync(request.InvoiceId, cancellationToken);
        if (invoice == null ||
            invoice.BasketId != basket.Id ||
            session.InvoiceId != invoice.Id ||
            guardService.ValidateInvoicePayable(invoice) != null ||
            guardService.ValidateInvoicePaymentMethodParity(invoice, request.ProviderAlias, request.MethodAlias) != null)
        {
            return new CheckPaymentSessionResultDto();
        }

        IReadOnlyList<CheckoutGiftCardHelper.GiftCardCoverage> giftCardCoverage = [];
        if (giftCardService != null && session.AppliedGiftCards.Count > 0)
        {
            var customerId = await CheckoutGiftCardHelper.ResolveAuthenticatedCustomerIdAsync(memberManager, customerService, cancellationToken);
            giftCardCoverage = await CheckoutGiftCardHelper.EstimateVerifiedCoverageAsync(
                giftCardService,
                invoice,
                session,
                customerId,
                cancellationToken);
        }

        var savedState = invoice.ExtendedData.GetValueOrDefault(CheckoutPaymentStateFingerprint.ExtendedDataKey)
            .UnwrapJsonElement()?.ToString();
        var isCurrent = string.Equals(
                            savedState,
                            CheckoutPaymentStateFingerprint.Create(
                                request.SessionId, CheckoutPaymentStateFingerprint.DescribeOrder(basket, session), giftCardCoverage),
                            StringComparison.Ordinal) &&
                        OrderTotalGuard.GetNewTotal(
                            invoice, basket, request.OrderTotalShown, request.OrderCurrencyShown, currencyService) == null;
        if (isCurrent && invoiceService is ICheckoutInvoiceService checkoutInvoiceService)
        {
            await checkoutInvoiceService.BeginPaymentAttemptAsync(
                invoice.Id,
                session.BillingAddress,
                session.ShippingAddress,
                cancellationToken);
        }

        if (isCurrent && await RefuseInBrowserAsync(invoice.Id, request, cancellationToken) is { } refusal)
        {
            var hold = await FindPaymentHoldAsync(basket.Id, cancellationToken);
            return new CheckPaymentSessionResultDto
            {
                ErrorMessage = hold?.Message ?? refusal.ErrorMessage,
                ErrorMessageKey = hold?.MessageKey
            };
        }

        return new CheckPaymentSessionResultDto { IsCurrent = isCurrent };
    }

    /// <summary>
    /// The browser confirms a Stripe payment itself, right after this check. Another tab may do the same, so only the
    /// payment that was checked last can still be confirmed.
    /// </summary>
    private async Task<PaymentResult?> RefuseInBrowserAsync(
        Guid invoiceId,
        CheckPaymentSessionDto request,
        CancellationToken cancellationToken) =>
        string.Equals(request.ProviderAlias, Core.Constants.PaymentProviders.Aliases.Stripe, StringComparison.OrdinalIgnoreCase) &&
        IsPaymentIntentToken(request.SessionId) &&
        (paymentService as PaymentService)?.Attempts is { } attempts
            ? await attempts.AllowInBrowserAsync(invoiceId, request.ProviderAlias, request.SessionId!, cancellationToken)
            : null;

    /// <summary>
    /// The HTTP session can expire or start again in another browser, but the basket keeps its addresses in the database.
    /// </summary>
    private void UseBasketAddressesWhenSessionIsEmpty(Basket basket, CheckoutSession session)
    {
        if (string.IsNullOrWhiteSpace(session.BillingAddress.Name) &&
            !string.IsNullOrWhiteSpace(basket.BillingAddress.Name))
        {
            logger.LogWarning(
                "Checkout session addresses empty, falling back to basket addresses for basket {BasketId}",
                basket.Id);
            session.BillingAddress = basket.BillingAddress;
            session.ShippingAddress = basket.ShippingAddress;
        }
    }

    private async Task SavePaymentSessionAsync(
        Guid invoiceId,
        string providerAlias,
        string? sessionId,
        string? checkoutState,
        CancellationToken cancellationToken)
    {
        if (invoiceService is ICheckoutInvoiceService checkoutInvoiceService)
        {
            await checkoutInvoiceService.StartPaymentSessionAsync(
                invoiceId,
                providerAlias,
                sessionId,
                checkoutState == null
                    ? null
                    : new Dictionary<string, string> { [CheckoutPaymentStateFingerprint.ExtendedDataKey] = checkoutState },
                cancellationToken);
        }
        else if (checkoutState != null)
        {
            await invoiceService.UpdateExtendedDataPropertyAsync(
                invoiceId,
                CheckoutPaymentStateFingerprint.ExtendedDataKey,
                checkoutState,
                cancellationToken);
        }
    }

    private async Task<PaymentHold?> FindPaymentHoldAsync(Guid basketId, CancellationToken cancellationToken) =>
        invoiceService is ICheckoutInvoiceService checkoutInvoiceService
            ? await checkoutInvoiceService.GetPaymentHoldAsync(basketId, cancellationToken)
            : null;

    private async Task<string?> GetPaymentHoldAsync(Guid basketId, CancellationToken cancellationToken) =>
        (await FindPaymentHoldAsync(basketId, cancellationToken))?.Message;

    /// <summary>
    /// The hold for an invoice paid by its own link, which may have no basket.
    /// </summary>
    private Task<PaymentHold?> FindInvoicePaymentHoldAsync(Invoice invoice, CancellationToken cancellationToken) =>
        invoice.BasketId is { } basketId && basketId != Guid.Empty
            ? FindPaymentHoldAsync(basketId, cancellationToken)
            : Task.FromResult(LatePaymentHandler.GetPaymentHold([invoice], DateTime.UtcNow));

    private async Task<string?> GetInvoicePaymentHoldAsync(Invoice invoice, CancellationToken cancellationToken) =>
        (await FindInvoicePaymentHoldAsync(invoice, cancellationToken))?.Message;

    /// <inheritdoc />
    public async Task<PaymentHoldDto> GetPaymentHoldAsync(Guid? invoiceId = null, CancellationToken cancellationToken = default)
    {
        if (invoiceService is not ICheckoutInvoiceService checkoutInvoiceService ||
            await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken) is not { } basket)
        {
            return new PaymentHoldDto();
        }

        var hold = invoiceId == null
            ? await checkoutInvoiceService.GetPaymentHoldAsync(basket.Id, cancellationToken)
            : null;
        var invoice = await FindInvoicePaidByIdAsync(basket, invoiceId, cancellationToken);
        if (hold == null && invoice != null)
        {
            hold = await FindInvoicePaymentHoldAsync(invoice, cancellationToken);
        }

        return await MapPaymentHoldAsync(checkoutInvoiceService, hold, basket, invoiceId, invoice, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<PaymentHoldDto> ReleasePaymentHoldAsync(Guid? invoiceId = null, CancellationToken cancellationToken = default)
    {
        if (invoiceService is not ICheckoutInvoiceService checkoutInvoiceService ||
            await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken) is not { } basket)
        {
            return new PaymentHoldDto();
        }

        var hold = invoiceId == null
            ? await BasketCheckoutLocks.ExecuteLockedAsync(
                basket.Id,
                () => checkoutInvoiceService.ReleasePaymentHoldAsync(basket.Id, cancellationToken),
                cancellationToken)
            : null;
        var invoice = await FindInvoicePaidByIdAsync(basket, invoiceId, cancellationToken);
        if (hold == null && invoice != null)
        {
            hold = await BasketCheckoutLocks.ExecuteLockedAsync(
                invoice.BasketId ?? Guid.Empty,
                () => checkoutInvoiceService.ReleaseInvoicePaymentHoldAsync(invoice.Id, cancellationToken),
                cancellationToken);
        }

        return await MapPaymentHoldAsync(checkoutInvoiceService, hold, basket, invoiceId, invoice, cancellationToken);
    }

    /// <summary>
    /// Finds an invoice that is paid by its own ID (<c>POST /{invoiceId}/pay</c>), which the basket says nothing about:
    /// the one asked for, or the one this checkout is paying when that has no basket. Null when the shopper may not pay it.
    /// </summary>
    private async Task<Invoice?> FindInvoicePaidByIdAsync(Basket basket, Guid? invoiceId, CancellationToken cancellationToken)
    {
        var session = await checkoutSessionService.GetSessionAsync(basket.Id, cancellationToken);
        if ((invoiceId ?? session.InvoiceId) is not { } id ||
            id == Guid.Empty ||
            await invoiceService.GetInvoiceAsync(id, cancellationToken) is not { } invoice ||
            (invoiceId == null && invoice.BasketId is { } basketId && basketId != Guid.Empty))
        {
            return null;
        }

        var ownership = await guardService.ValidateInvoiceCheckoutOwnershipAsync(
            invoice,
            id,
            "PaymentHold",
            basket,
            session,
            cancellationToken);
        return ownership.IsAuthorized ? invoice : null;
    }

    private static async Task<PaymentHoldDto> MapPaymentHoldAsync(
        ICheckoutInvoiceService checkoutInvoiceService,
        PaymentHold? hold,
        Basket basket,
        Guid? requestedInvoiceId,
        Invoice? invoice,
        CancellationToken cancellationToken) => new()
    {
        IsHeld = hold != null,
        Message = hold?.Message,
        MessageKey = hold?.MessageKey,
        CanPayAnotherWay = hold?.CanPayAnotherWay == true,
        OpenPaymentKeys = requestedInvoiceId != null && invoice == null
            ? null
            : await checkoutInvoiceService.GetOpenPaymentKeysAsync(
                requestedInvoiceId == null ? basket.Id : invoice!.BasketId,
                invoice?.Id,
                cancellationToken)
    };

    private async Task<string?> GetCurrentBasketPaymentHoldAsync(CancellationToken cancellationToken) =>
        invoiceService is ICheckoutInvoiceService &&
        await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken) is { } basket
            ? await GetPaymentHoldAsync(basket.Id, cancellationToken)
            : null;

    /// <summary>
    /// Process a payment after client-side tokenization (e.g., Braintree Drop-in, Stripe Elements).
    /// Used for HostedFields integration type where the client obtains a payment method token/nonce.
    /// </summary>
    public async Task<CheckoutApiResult> ProcessPaymentAsync(
        ProcessPaymentDto request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.ProviderAlias))
        {
            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                ErrorMessage = "ProviderAlias is required."
            });
        }

        if (string.IsNullOrWhiteSpace(request.PaymentMethodToken))
        {
            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                ErrorMessage = "PaymentMethodToken is required."
            });
        }

        // Fetch invoice first to determine basket lock key (acquiring BasketCheckoutLocks before charging
        // prevents concurrent CreateOrderFromBasketAsync from superseding this invoice mid-charge).
        var preLockInvoice = await invoiceService.GetInvoiceAsync(request.InvoiceId, cancellationToken);
        if (preLockInvoice == null)
        {
            return CheckoutApiResult.NotFound(new ProcessPaymentResultDto
            {
                Success = false,
                ErrorMessage = "Invoice not found."
            });
        }

        try
        {
            return await BasketCheckoutLocks.ExecuteLockedAsync(
                preLockInvoice.BasketId ?? Guid.Empty,
                () => ProcessPaymentLockedAsync(request, cancellationToken),
                cancellationToken);
        }
        catch (StoreSettingsUnavailableException ex) when (IsConfirmedInBrowser(request))
        {
            // The money was taken already. The return page keeps asking until the payment can be recorded.
            logger.LogError(ex, "Payment for invoice {InvoiceId} waits for the store settings.", request.InvoiceId);
            return CheckoutApiResult.Ok(CreateReturnPageCheck(request));
        }
    }

    private async Task<CheckoutApiResult> ProcessPaymentLockedAsync(
        ProcessPaymentDto request,
        CancellationToken cancellationToken)
    {
        // Reload fresh invoice inside basket lock
        var invoice = await invoiceService.GetInvoiceAsync(request.InvoiceId, cancellationToken);

        if (invoice == null)
        {
            return CheckoutApiResult.NotFound(new ProcessPaymentResultDto
            {
                Success = false,
                ErrorMessage = "Invoice not found."
            });
        }

        // Guard against cancelled, refunded, or already-paid invoices before charging
        var isAlreadyCharged = IsConfirmedInBrowser(request);
        var payableError = guardService.ValidateInvoicePayable(invoice);
        if (payableError != null)
        {
            logger.LogWarning("ProcessPayment blocked for invoice {InvoiceId}: {Reason}", request.InvoiceId, payableError);
            if (isAlreadyCharged)
            {
                return CheckoutApiResult.Ok(CreateReturnPageCheck(request));
            }

            if (await FindOwnRecordedPaymentAsync(invoice, request.IdempotencyKey, cancellationToken) is { } paid)
            {
                return CheckoutApiResult.Ok(paid);
            }

            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                InvoiceId = request.InvoiceId,
                ErrorMessage = payableError
            });
        }

        // Validate that the current checkout session owns this invoice.
        var currentBasket = await checkoutService.GetBasket(
            new GetBasketParameters(),
            cancellationToken);
        var ownership = await guardService.ValidateInvoiceCheckoutOwnershipAsync(
            invoice,
            request.InvoiceId,
            "ProcessPayment",
            currentBasket,
            session: null,
            cancellationToken);
        if (!ownership.IsAuthorized)
        {
            return CheckoutApiResult.Forbidden(new ProcessPaymentResultDto
            {
                Success = false,
                ErrorMessage = ownership.ErrorMessage
            });
        }

        if (!isAlreadyCharged && await GetInvoicePaymentHoldAsync(invoice, cancellationToken) is { } paymentHold)
        {
            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                InvoiceId = request.InvoiceId,
                ErrorMessage = paymentHold
            });
        }

        // Enforce subscription member login, recurring billing authorization, and required store order terms
        var processConsentError = await guardService.ValidateSubscriptionAndConsentRequirementsAsync(
            currentBasket,
            invoice,
            request.AcceptedTerms,
            request.AcceptedRecurringBilling,
            requireConsent: true,
            cancellationToken);
        if (processConsentError != null)
        {
            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                InvoiceId = request.InvoiceId,
                ErrorMessage = processConsentError
            });
        }

        // Verify provider and storefront checkout method are enabled and allowed
        var provider = await providerManager.GetProviderAsync(
            request.ProviderAlias,
            requireEnabled: true,
            cancellationToken);

        if (provider == null)
        {
            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                ErrorMessage = $"Payment provider '{request.ProviderAlias}' is not available."
            });
        }

        var (authorizedMethod, methodAuthError) = guardService.ResolveAuthorizedStorefrontMethod(provider, request.MethodAlias);
        if (authorizedMethod == null)
        {
            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                ErrorMessage = methodAuthError ?? "Selected payment method is not available in checkout."
            });
        }

        if (authorizedMethod.IntegrationType == PaymentIntegrationType.Redirect)
        {
            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                InvoiceId = request.InvoiceId,
                ErrorMessage = "Redirect payment methods must be completed via a payment session redirect."
            });
        }

        var processMethodParityError = guardService.ValidateInvoicePaymentMethodParity(
            invoice,
            request.ProviderAlias,
            authorizedMethod.Alias);
        if (processMethodParityError != null && !isAlreadyCharged)
        {
            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                InvoiceId = request.InvoiceId,
                ErrorMessage = processMethodParityError
            });
        }

        var processPricingError = await ValidateUnstampedInvoicePricingAsync(
            invoice,
            currentBasket,
            request.ProviderAlias,
            authorizedMethod.Alias,
            cancellationToken);
        if (processPricingError != null && !isAlreadyCharged)
        {
            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                InvoiceId = request.InvoiceId,
                ErrorMessage = processPricingError
            });
        }

        var processSessionForParity = currentBasket != null
            ? await checkoutSessionService.GetSessionAsync(currentBasket.Id, cancellationToken)
            : null;
        var processJurisdictionError = CheckoutInvoicePricingParityHelper.ValidateBasketInvoiceJurisdictionAndTotalsParity(
            invoice,
            currentBasket,
            processSessionForParity);
        if (processJurisdictionError != null && !isAlreadyCharged)
        {
            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                InvoiceId = request.InvoiceId,
                ErrorMessage = processJurisdictionError
            });
        }

        // Check if vaulting is available and requested (or required for subscription renewals)
        var vaultingEnabled = provider.Metadata.SupportsVaultedPayments
            && provider.Setting?.IsVaultingEnabled == true;
        var isProcessSubscription = guardService.BasketHasSubscriptionProducts(currentBasket) ||
                                    guardService.InvoiceHasSubscriptionProducts(invoice);
        if (isProcessSubscription)
        {
            if (!guardService.ProviderSupportsSubscriptions(provider) || !authorizedMethod.SupportsSubscriptions)
            {
                return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                {
                    Success = false,
                    InvoiceId = request.InvoiceId,
                    ErrorMessage = "The selected payment method does not support recurring subscriptions. Please choose a supported payment method."
                });
            }

            var procSubProviderError = await guardService.ValidateSubscriptionProviderForProductsAsync(provider, currentBasket, invoice, cancellationToken);
            if (procSubProviderError != null)
            {
                return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                {
                    Success = false,
                    InvoiceId = request.InvoiceId,
                    ErrorMessage = procSubProviderError
                });
            }
        }

        var shouldSavePaymentMethod = (request.SavePaymentMethod || isProcessSubscription) && vaultingEnabled;

        if (shouldSavePaymentMethod &&
            await guardService.IsGuestOnlyCheckoutAsync(currentBasket, invoice, cancellationToken: cancellationToken))
        {
            shouldSavePaymentMethod = false;
        }

        // Get customer ID if logged in (required for vaulting)
        Guid? customerId = null;
        var isKeptForOrder = false;
        if (shouldSavePaymentMethod)
        {
            var member = await memberManager.GetCurrentMemberAsync();
            if (member != null)
            {
                var customer = await customerService.GetByMemberKeyAsync(member.Key, cancellationToken);
                customerId = customer?.Id;
            }

            // If customer not found, can't save payment method. A subscription still needs it for its renewals.
            isKeptForOrder = !customerId.HasValue && isProcessSubscription && member != null;
            if (!customerId.HasValue && !isKeptForOrder)
            {
                shouldSavePaymentMethod = false;
                logger.LogDebug("SavePaymentMethod requested but customer not found. Skipping vault.");
            }
        }

        // Sanitize untrusted client Metadata/FormData so attackers cannot spoof EMV 3DSv2 client IP
        // or hijack 3DS ACS callback URLs (WorldPay Challenge.ReturnUrl / Opayo notificationURL).
        Dictionary<string, string>? metadata = request.Metadata != null
            ? new Dictionary<string, string>(request.Metadata, StringComparer.OrdinalIgnoreCase)
            : null;
        Dictionary<string, string>? formData = request.FormData != null
            ? new Dictionary<string, string>(request.FormData, StringComparer.OrdinalIgnoreCase)
            : null;

        // The adapter-supplied 3DS bridge URL (WorldPay metadata.returnUrl / Opayo formData.notificationURL) is only
        // a candidate: it is re-validated against the bridge path and trusted hosts before use.
        string? threeDsUrlKey = null;
        string? threeDsBridgePath = null;
        if (string.Equals(request.ProviderAlias, "worldpay", StringComparison.OrdinalIgnoreCase))
        {
            threeDsUrlKey = "returnUrl";
            threeDsBridgePath = "/api/merchello/checkout/worldpay/3ds-return";
        }
        else if (string.Equals(request.ProviderAlias, Core.Constants.PaymentProviders.Aliases.Opayo, StringComparison.OrdinalIgnoreCase))
        {
            threeDsUrlKey = "notificationURL";
            threeDsBridgePath = "/api/merchello/checkout/opayo/3ds-return";
        }

        string? clientThreeDsUrl = null;
        if (threeDsUrlKey != null &&
            metadata?.TryGetValue(threeDsUrlKey, out clientThreeDsUrl) != true)
        {
            formData?.TryGetValue(threeDsUrlKey, out clientThreeDsUrl);
        }

        metadata?.Remove("ipAddress");
        metadata?.Remove("browserIP");
        metadata?.Remove("returnUrl");
        metadata?.Remove("notificationURL");
        formData?.Remove("ipAddress");
        formData?.Remove("browserIP");
        formData?.Remove("returnUrl");
        formData?.Remove("notificationURL");

        var remoteIp = CurrentHttpContext.Connection.RemoteIpAddress?.ToString();
        if (!string.IsNullOrWhiteSpace(remoteIp))
        {
            metadata ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            metadata["ipAddress"] = remoteIp;
        }

        if (threeDsUrlKey != null && threeDsBridgePath != null)
        {
            var threeDsUrl = await ResolveThreeDsBridgeUrlAsync(clientThreeDsUrl, threeDsBridgePath, cancellationToken);
            if (!string.IsNullOrWhiteSpace(threeDsUrl))
            {
                metadata ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                metadata[threeDsUrlKey] = threeDsUrl;
            }
        }

        // Apply any session gift cards first for split-tender checkout and charge only remaining balance due
        var redeemedGiftCards = new List<CheckoutGiftCardHelper.RedeemedGiftCardEntry>();
        var chargeAmount = invoice.Total;
        var gcSession = currentBasket != null
            ? await checkoutSessionService.GetSessionAsync(currentBasket.Id, cancellationToken)
            : null;
        if (giftCardService != null && gcSession != null && gcSession.AppliedGiftCards.Count > 0)
        {
            var authCustomerId = customerId ?? await CheckoutGiftCardHelper.ResolveAuthenticatedCustomerIdAsync(memberManager, customerService, cancellationToken);
            var gcOutcome = await CheckoutGiftCardHelper.RedeemSessionGiftCardsForInvoiceAsync(
                giftCardService,
                paymentService,
                invoice,
                gcSession,
                redeemedGiftCards,
                authCustomerId,
                cancellationToken).UnlessCancelledAsync(invoiceService, invoice.Id);
            if (!gcOutcome.Success)
            {
                await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                    giftCardService,
                    paymentService,
                    logger,
                    invoice.Id,
                    redeemedGiftCards,
                    CancellationToken.None);
                return CheckoutApiResult.Ok(new ProcessPaymentResultDto
                {
                    Success = false,
                    InvoiceId = request.InvoiceId,
                    ErrorMessage = gcOutcome.ErrorMessage ?? "Gift card redemption failed."
                });
            }

            chargeAmount = gcOutcome.RemainingBalanceDue;
            if (chargeAmount <= 0m)
            {
                if (isProcessSubscription)
                {
                    if (!shouldSavePaymentMethod)
                    {
                        await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                            giftCardService,
                            paymentService,
                            logger,
                            invoice.Id,
                            redeemedGiftCards,
                            CancellationToken.None);
                        return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                        {
                            Success = false,
                            InvoiceId = invoice.Id,
                            ErrorMessage = "Subscription orders require a payment method on file for recurring billing."
                        });
                    }
                    // Fall through to process the $0 vaulted setup (e.g. Stripe SetupIntent) while keeping gift cards applied.
                }
                else
                {
                    await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoice.Id, CancellationToken.None);
                    guardService.SetConfirmationToken(invoice.Id);
                    guardService.ClearBasketCookieAndSession(invoice.BasketId);

                    return CheckoutApiResult.Ok(new ProcessPaymentResultDto
                    {
                        Success = true,
                        InvoiceId = invoice.Id,
                        PaymentId = redeemedGiftCards.FirstOrDefault()?.PaymentId,
                        TransactionId = $"gc-full-{invoice.Id:N}",
                        RedirectUrl = StoreRoutingHelper.BuildCheckoutUrl(httpContextAccessor.HttpContext, $"confirmation/{invoice.Id}"),
                        HasPostPurchaseOffers = false
                    });
                }
            }
        }
        else if (invoice.Payments is { Count: > 0 })
        {
            var existingStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = invoice.Payments,
                InvoiceTotal = invoice.Total,
                CurrencyCode = invoice.CurrencyCode,
                StoreCurrencyCode = invoice.StoreCurrencyCode
            });
            chargeAmount = existingStatus.BalanceDue > 0m ? existingStatus.BalanceDue : invoice.Total;
        }

        if (chargeAmount <= 0m &&
            !guardService.IsEligibleForZeroBalanceSubscriptionVaultCheckout(
                currentBasket,
                invoice,
                hasVaultedPaymentMethod: shouldSavePaymentMethod,
                remainingBalanceDue: chargeAmount))
        {
            if (giftCardService != null && redeemedGiftCards.Count > 0)
            {
                await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                    giftCardService,
                    paymentService,
                    logger,
                    invoice.Id,
                    redeemedGiftCards,
                    CancellationToken.None);
            }

            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                InvoiceId = request.InvoiceId,
                ErrorMessage = "Zero-total orders must be completed via the zero-total checkout flow, or require a saved payment method for recurring billing."
            });
        }

        // Build the process payment request
        var processRequest = new ProcessPaymentRequest
        {
            InvoiceId = request.InvoiceId,
            ProviderAlias = request.ProviderAlias,
            MethodAlias = authorizedMethod.Alias,
            PaymentMethodToken = request.PaymentMethodToken,
            Amount = chargeAmount,
            FormData = formData,
            Metadata = metadata,
            IdempotencyKey = request.IdempotencyKey,
            // Vault fields
            CustomerId = OrderPaymentMethod.GetGatewayCustomerId(customerId, invoice.Id, isKeptForOrder),
            CurrencyCode = invoice.CurrencyCode,
            CustomerEmail = invoice.BillingAddress?.Email,
            CustomerName = invoice.BillingAddress?.Name,
            SavePaymentMethod = shouldSavePaymentMethod,
            SetAsDefaultMethod = request.SetAsDefaultMethod,
            IsConfirmation = isAlreadyCharged
        };

        var preparedPendingVault = shouldSavePaymentMethod && customerId.HasValue;
        if (preparedPendingVault)
        {
            await guardService.PreparePendingVaultForPostPurchaseAsync(
                request.InvoiceId,
                request.ProviderAlias,
                cancellationToken);
        }

        var primaryPaymentCommitted = false;
        try
        {
        // Process the payment
        var result = await paymentService.ProcessPaymentAsync(processRequest, cancellationToken);

        // Surface 3DS / additional-action challenges cleanly to the client adapter
        if (result.ResultObject?.PaymentResult is { Status: PaymentResultStatus.RequiresAction, ActionRequired: not null } actionPaymentResult)
        {
            var action = actionPaymentResult.ActionRequired;
            logger.LogInformation(
                "Payment for invoice {InvoiceId} with provider {Provider} requires additional action ({ActionType})",
                request.InvoiceId,
                request.ProviderAlias,
                action.Type);

            return CheckoutApiResult.Ok(new ProcessPaymentResultDto
            {
                Success = false,
                InvoiceId = request.InvoiceId,
                Status = "requiresAction",
                ErrorMessage = actionPaymentResult.ErrorMessage ?? "Additional authentication is required.",
                ActionRequired = PaymentActionMapper.ToDto(action)
            });
        }

        // Another payment for this order is not finished. Its gift cards stay with it.
        if (UnconfirmedPaymentResults.WasNotSent(result.ResultObject))
        {
            return CheckoutApiResult.BadRequest(UnconfirmedPaymentResults.CreateNotSent(request.InvoiceId, result.ResultObject!.PaymentResult!));
        }

        if (!result.Success && UnconfirmedPaymentResults.IsUnconfirmed(result.ResultObject))
        {
            if (!IsPaymentIntentToken(request.PaymentMethodToken))
            {
                return CheckoutApiResult.Ok(UnconfirmedPaymentResults.Create(request.InvoiceId));
            }

            return CheckoutApiResult.Ok(CreateReturnPageCheck(request));
        }

        if (!result.Success || result.ResultObject == null)
        {
            if (giftCardService != null)
            {
                if (redeemedGiftCards.Count > 0)
                {
                    await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                        giftCardService,
                        paymentService,
                        logger,
                        request.InvoiceId,
                        redeemedGiftCards,
                        CancellationToken.None);
                }
                else
                {
                    // Also reverse any gift card payments redeemed during a prior RequiresAction attempt on this invoice
                    await CheckoutGiftCardHelper.CompensateUnpaidInvoiceGiftCardPaymentsAsync(
                        giftCardService,
                        paymentService,
                        logger,
                        request.InvoiceId,
                        CancellationToken.None);
                }
            }

            var errorMessage = result.Messages
                .Where(m => m.ResultMessageType == Merchello.Core.Shared.Models.Enums.ResultMessageType.Error)
                .Select(m => m.Message)
                .FirstOrDefault() ?? "Payment processing failed.";

            logger.LogWarning(
                "Payment processing failed for invoice {InvoiceId} with provider {Provider}: {Error}",
                request.InvoiceId,
                request.ProviderAlias,
                errorMessage);

            return CheckoutApiResult.Ok(new ProcessPaymentResultDto
            {
                Success = false,
                InvoiceId = request.InvoiceId,
                // Without an answer from the gateway this says nothing about an earlier attempt with the same key
                Status = result.ResultObject == null ? UnconfirmedPaymentResults.NotChargedStatus : null,
                IsPaymentAttemptOver = result.ResultObject != null,
                ErrorMessage = errorMessage
            });
        }

        var paymentResult = result.ResultObject;

        // Fail closed for $0 free trials: payment provider MUST return a verified vaulted payment method
        if (chargeAmount <= 0m && paymentResult.PaymentResult?.VaultedMethodDetails is not { Success: true })
        {
            logger.LogWarning(
                "ProcessPayment blocked $0 trial confirmation for invoice {InvoiceId} via {Provider}: no vaulted payment method was returned.",
                request.InvoiceId,
                request.ProviderAlias);
            return CheckoutApiResult.Ok(new ProcessPaymentResultDto
            {
                Success = false,
                InvoiceId = request.InvoiceId,
                IsPaymentAttemptOver = true,
                ErrorMessage = "A saved payment method is required to start a free trial."
            });
        }

        // Async payment methods (e.g., SEPA Direct Debit, ACH) settle asynchronously via webhook.
        // Redirect customer to /checkout/return without publishing Paid notifications prematurely.
        if (paymentResult.PaymentResult?.Status == PaymentResultStatus.Pending)
        {
            logger.LogInformation(
                "Payment pending async confirmation for invoice {InvoiceId} with provider {Provider}, TransactionId: {TransactionId}",
                request.InvoiceId,
                request.ProviderAlias,
                paymentResult.TransactionId);

            var pendingReturnUrl = StoreRoutingHelper.BuildCheckoutUrl(
                httpContextAccessor.HttpContext,
                $"return?invoiceId={request.InvoiceId}&provider={Uri.EscapeDataString(request.ProviderAlias)}");
            if (!string.IsNullOrWhiteSpace(paymentResult.TransactionId))
            {
                pendingReturnUrl += $"&transactionId={Uri.EscapeDataString(paymentResult.TransactionId)}";
            }

            return CheckoutApiResult.Ok(new ProcessPaymentResultDto
            {
                Success = true,
                InvoiceId = request.InvoiceId,
                TransactionId = paymentResult.TransactionId,
                Status = "pending",
                RedirectUrl = pendingReturnUrl
            });
        }

        if (paymentResult.InvoiceId != request.InvoiceId)
        {
            if (giftCardService != null && redeemedGiftCards.Count > 0)
            {
                await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                    giftCardService,
                    paymentService,
                    logger,
                    request.InvoiceId,
                    redeemedGiftCards,
                    CancellationToken.None);
            }

            logger.LogError(
                "Payment {PaymentId} returned for invoice {RequestedInvoiceId} belongs to invoice {ActualInvoiceId}.",
                paymentResult.Id,
                request.InvoiceId,
                paymentResult.InvoiceId);

            return CheckoutApiResult.Ok(new ProcessPaymentResultDto
            {
                Success = false,
                InvoiceId = request.InvoiceId,
                ErrorMessage = "Payment could not be verified for this order."
            });
        }

        // Primary payment is now recorded: switch to CancellationToken.None so client disconnect
        // never aborts post-payment verification, deferred notifications, or vault saving, and never
        // triggers spurious gift-card compensation after money has already settled.
        var postPaymentCt = CancellationToken.None;
        var (isSettledOrAuthorized, postPaymentStatus) = await IsInvoiceCoveredAfterPaymentAsync(
            invoice,
            chargeAmount,
            paymentResult,
            postPaymentCt);
        if (!isSettledOrAuthorized)
        {
            if (giftCardService != null && redeemedGiftCards.Count > 0)
            {
                await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                    giftCardService,
                    paymentService,
                    logger,
                    request.InvoiceId,
                    redeemedGiftCards,
                    CancellationToken.None);
            }

            logger.LogWarning(
                "Payment {PaymentId} for invoice {InvoiceId} did not settle full invoice total (Status={Status}, Recorded={Amount}, InvoiceTotal={InvoiceTotal}).",
                paymentResult.Id,
                request.InvoiceId,
                postPaymentStatus,
                paymentResult.Amount,
                invoice.Total);

            return CheckoutApiResult.Ok(new ProcessPaymentResultDto
            {
                Success = false,
                InvoiceId = request.InvoiceId,
                ErrorMessage = "Payment did not cover the order total. Please contact support."
            });
        }

        primaryPaymentCommitted = true;

        logger.LogInformation(
            "Payment processed successfully for invoice {InvoiceId} with provider {Provider}, PaymentId: {PaymentId}, TransactionId: {TransactionId}",
            request.InvoiceId,
            request.ProviderAlias,
            paymentResult.Id,
            paymentResult.TransactionId);

        // Publish deferred invoice/order notifications now that payment is confirmed
        await invoiceService.PublishDeferredInvoiceNotificationsAsync(request.InvoiceId, postPaymentCt);

        // If payment succeeded and vault details returned, save to database (best-effort)
        var paymentMethodSaved = false;
        Guid? savedPaymentMethodId = null;
        if (shouldSavePaymentMethod
            && customerId.HasValue
            && paymentResult.PaymentResult?.VaultedMethodDetails is { Success: true } vaultDetails)
        {
            try
            {
                var saveResult = await savedPaymentMethodService.SaveFromCheckoutAsync(
                    new SavePaymentMethodFromCheckoutParameters
                    {
                        CustomerId = customerId.Value,
                        ProviderAlias = request.ProviderAlias,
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
                    postPaymentCt);

                if (saveResult.Success)
                {
                    paymentMethodSaved = true;
                    savedPaymentMethodId = saveResult.ResultObject?.Id;
                    logger.LogInformation(
                        "Payment method saved for customer {CustomerId} with provider {Provider}",
                        customerId.Value,
                        request.ProviderAlias);

                    if (isProcessSubscription && savedPaymentMethodId.HasValue && subscriptionService != null)
                    {
                        try
                        {
                            await subscriptionService.LinkSavedPaymentMethodForInvoiceAsync(
                                request.InvoiceId,
                                savedPaymentMethodId.Value,
                                vaultDetails.ProviderCustomerId,
                                postPaymentCt);
                        }
                        catch (Exception linkEx)
                        {
                            logger.LogWarning(
                                linkEx,
                                "Failed to backfill SavedPaymentMethodId {SavedPaymentMethodId} onto subscriptions for invoice {InvoiceId}.",
                                savedPaymentMethodId.Value,
                                request.InvoiceId);
                        }
                    }
                }
                else
                {
                    // Log but don't fail payment if vault save fails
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
                    "Exception saving payment method after checkout for customer {CustomerId}. Payment remains committed.",
                    customerId.Value);
            }
        }
        else if (shouldSavePaymentMethod && !isKeptForOrder)
        {
            logger.LogDebug(
                "SavePaymentMethod requested for provider {Provider}, but no vault details were returned.",
                request.ProviderAlias);
        }

        // Set confirmation token to authorize viewing the confirmation page
        guardService.SetConfirmationToken(request.InvoiceId);

        // Clear basket after successful payment
        guardService.ClearBasketCookieAndSession(invoice.BasketId);

        string redirectUrl;
        if (preparedPendingVault && !savedPaymentMethodId.HasValue)
        {
            // Vaulting did not yield a saved payment method: release any provisional hold and proceed to confirmation
            await guardService.ClearPendingVaultForPostPurchaseAsync(
                request.InvoiceId,
                releaseProvisionalHold: true,
                CancellationToken.None);
            preparedPendingVault = false;
            redirectUrl = StoreRoutingHelper.BuildCheckoutUrl(httpContextAccessor.HttpContext, $"confirmation/{request.InvoiceId}");
        }
        else
        {
            redirectUrl = await ResolvePostPurchaseRedirectSafeAsync(
                request.InvoiceId,
                request.ProviderAlias,
                savedPaymentMethodId,
                postPaymentCt);
        }

        return CheckoutApiResult.Ok(new ProcessPaymentResultDto
        {
            Success = true,
            InvoiceId = request.InvoiceId,
            PaymentId = paymentResult.Id,
            TransactionId = paymentResult.TransactionId,
            RedirectUrl = redirectUrl,
            HasPostPurchaseOffers = IsPostPurchaseRedirect(redirectUrl),
            PaymentMethodSaved = paymentMethodSaved
        });
        }
        catch
        {
            if (!primaryPaymentCommitted && giftCardService != null && redeemedGiftCards.Count > 0)
            {
                await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                    giftCardService,
                    paymentService,
                    logger,
                    request.InvoiceId,
                    redeemedGiftCards,
                    CancellationToken.None);
            }

            throw;
        }
        finally
        {
            if (preparedPendingVault)
            {
                await guardService.ClearPendingVaultForPostPurchaseAsync(
                    request.InvoiceId,
                    releaseProvisionalHold: true,
                    CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// Process a DirectForm payment (e.g., Purchase Order, Manual Payment).
    /// Used for payment methods that require form data instead of a payment token.
    /// </summary>
    public async Task<CheckoutApiResult> ProcessDirectPaymentAsync(
        ProcessDirectPaymentDto request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.ProviderAlias))
        {
            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                ErrorMessage = "ProviderAlias is required."
            });
        }

        // Verify provider and storefront DirectForm method BEFORE touching or creating an invoice.
        var provider = await providerManager.GetProviderAsync(
            request.ProviderAlias,
            requireEnabled: true,
            cancellationToken);

        if (provider == null)
        {
            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                ErrorMessage = "Payment provider '" + request.ProviderAlias + "' is not available."
            });
        }

        var (authorizedMethod, methodAuthError) = guardService.ResolveAuthorizedStorefrontMethod(
            provider,
            request.MethodAlias,
            requireDirectForm: true);
        if (authorizedMethod == null)
        {
            logger.LogWarning(
                "Blocked unauthorized storefront DirectForm payment attempt for provider {Provider}, method {Method}: {Reason}",
                request.ProviderAlias,
                request.MethodAlias ?? "(null)",
                methodAuthError);

            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                ErrorMessage = methodAuthError ?? "Selected payment method is not available in checkout."
            });
        }

        var resolvedMethodAlias = authorizedMethod.Alias;

        // Sanitize form data up front so invoice creation and payment processing use the same values.
        var sanitizedFormData = SanitizeFormData(request.FormData);
        var purchaseOrderNumber = ExtractPurchaseOrderNumber(
            request.ProviderAlias,
            resolvedMethodAlias,
            sanitizedFormData);

        // Get current basket and session first (needed for invoice lookup/creation)
        var currentBasket = await checkoutService.GetBasket(
            new GetBasketParameters(),
            cancellationToken);

        if (currentBasket == null || currentBasket.LineItems.Count == 0)
        {
            return CheckoutApiResult.Forbidden(new ProcessPaymentResultDto
            {
                Success = false,
                ErrorMessage = "No active checkout session."
            });
        }

        // Enforce digital product account requirement on DirectForm path as well
        if (await checkoutService.BasketHasDigitalProductsAsync(
                new BasketHasDigitalProductsParameters { Basket = currentBasket },
                cancellationToken))
        {
            if (!await guardService.IsAuthenticatedCustomerAsync())
            {
                return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                {
                    Success = false,
                    ErrorMessage = "An account is required to purchase digital products. Please sign in or create an account."
                });
            }
        }

        // Enforce subscription account login, recurring billing consent, and required store order terms on DirectForm path
        var isDirectSubscription = guardService.BasketHasSubscriptionProducts(currentBasket);
        if (isDirectSubscription)
        {
            if (!guardService.ProviderSupportsSubscriptions(provider) || !authorizedMethod.SupportsSubscriptions)
            {
                return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                {
                    Success = false,
                    ErrorMessage = "The selected payment method does not support recurring subscriptions. Please choose a supported payment method."
                });
            }

            var directSubProviderError = await guardService.ValidateSubscriptionProviderForProductsAsync(provider, currentBasket, invoice: null, cancellationToken);
            if (directSubProviderError != null)
            {
                return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                {
                    Success = false,
                    ErrorMessage = directSubProviderError
                });
            }
        }

        var directConsentError = await guardService.ValidateSubscriptionAndConsentRequirementsAsync(
            currentBasket,
            invoice: null,
            request.AcceptedTerms,
            request.AcceptedRecurringBilling,
            requireConsent: true,
            cancellationToken);
        if (directConsentError != null)
        {
            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                ErrorMessage = directConsentError
            });
        }

        var session = await BasketPickup.GetSessionAsync(checkoutSessionService, currentBasket, cancellationToken);

        // Fallback to basket addresses if volatile HTTP session expired
        if (string.IsNullOrWhiteSpace(session.BillingAddress.Name) &&
            !string.IsNullOrWhiteSpace(currentBasket.BillingAddress.Name))
        {
            session.BillingAddress = currentBasket.BillingAddress;
            session.ShippingAddress = currentBasket.ShippingAddress;
        }

        // Enforce authenticated ownership on Purchase Order submissions; serialize credit-limit evaluation
        // under CustomerCreditLocks (outer) -> BasketCheckoutLocks (inner) so concurrent PO calls cannot bypass CreditLimit.
        Core.Customers.Models.Customer? creditLockedPoCustomer = null;
        if (string.Equals(request.ProviderAlias, Core.Constants.PaymentProviders.Aliases.Manual, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(resolvedMethodAlias, Core.Constants.PaymentProviders.Aliases.PurchaseOrder, StringComparison.OrdinalIgnoreCase))
        {
            var poBillingEmail = !string.IsNullOrWhiteSpace(session.BillingAddress?.Email)
                ? session.BillingAddress.Email.Trim()
                : currentBasket.BillingAddress?.Email?.Trim();

            if (!string.IsNullOrWhiteSpace(poBillingEmail))
            {
                var poCustomer = await customerService.GetByEmailAsync(poBillingEmail, cancellationToken);
                if (poCustomer != null && PurchaseOrderAccount.NeedsSignIn(poCustomer))
                {
                    var currentMember = await memberManager.GetCurrentMemberAsync();
                    // The basket of a quote stays the merchant's, also after the buyer signs in. The sign-in proves who pays.
                    var isVerifiedPoOwner = currentMember != null &&
                        poCustomer.MemberKey.HasValue &&
                        poCustomer.MemberKey.Value == currentMember.Key &&
                        (currentBasket.CustomerId == poCustomer.Id || QuotedBasket.IsQuote(currentBasket));

                    if (!isVerifiedPoOwner)
                    {
                        logger.LogWarning(
                            "Blocked unauthenticated or mismatched Purchase Order attempt for B2B/member customer {CustomerId}.",
                            poCustomer.Id);
                        return CheckoutApiResult.Forbidden(new ProcessPaymentResultDto
                        {
                            Success = false,
                            ErrorMessage = "Please sign in to your account to submit a purchase order for this email address."
                        });
                    }

                    if (poCustomer is { HasAccountTerms: true, CreditLimit: not null } && statementService != null)
                    {
                        creditLockedPoCustomer = poCustomer;
                    }
                }
            }
        }

        // Enforce shipping selection requirement when physical items require shipping
        if (guardService.BasketRequiresShipping(currentBasket) && session.SelectedShippingOptions.Count == 0)
        {
            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                ErrorMessage = "Please select a shipping method before continuing."
            });
        }

        var directResult = await CustomerCreditLocks.ExecuteLockedAsync(
            creditLockedPoCustomer?.Id ?? Guid.Empty,
            () => BasketCheckoutLocks.ExecuteLockedAsync(
                currentBasket.Id,
                async () =>
                {
        if (!request.InvoiceId.HasValue || request.InvoiceId.Value == Guid.Empty)
        {
            var existingSettledDirect = await invoiceService.GetPaidInvoiceForBasketAsync(currentBasket.Id, cancellationToken);
            if (existingSettledDirect != null && guardService.ValidateInvoicePayable(existingSettledDirect) != null)
            {
                var settledDirectCt = CancellationToken.None;
                await invoiceService.PublishDeferredInvoiceNotificationsAsync(existingSettledDirect.Id, settledDirectCt);
                guardService.SetConfirmationToken(existingSettledDirect.Id);
                guardService.ClearBasketCookieAndSession(existingSettledDirect.BasketId);

                var settledDirectPayment = existingSettledDirect.Payments?
                    .Where(p => p.PaymentSuccess && p.PaymentType == PaymentType.Payment)
                    .OrderByDescending(p => p.DateCreated)
                    .FirstOrDefault();

                return CheckoutApiResult.Ok(new ProcessPaymentResultDto
                {
                    Success = true,
                    InvoiceId = existingSettledDirect.Id,
                    PaymentId = settledDirectPayment?.Id,
                    TransactionId = settledDirectPayment?.TransactionId,
                    RedirectUrl = StoreRoutingHelper.BuildCheckoutUrl(httpContextAccessor.HttpContext, $"confirmation/{existingSettledDirect.Id}"),
                    HasPostPurchaseOffers = false
                });
            }
        }

        if (await GetPaymentHoldAsync(currentBasket.Id, cancellationToken) is { } directPaymentHold)
        {
            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                InvoiceId = request.InvoiceId ?? Guid.Empty,
                ErrorMessage = directPaymentHold
            });
        }

        // Get or create invoice. Always check GetUnpaidInvoiceForBasketAsync so basket changes
        // invalidate stale session invoices rather than charging/submitting an outdated invoice.
        Invoice? invoice = null;
        var invoiceCreatedInThisRequest = false;

        // Sync basket display currency with active storefront currency context before reusing or creating an invoice
        var directCurrencyCtx = await storefrontContextService.GetCurrencyContextAsync(cancellationToken);
        if (directCurrencyCtx != null && !string.IsNullOrWhiteSpace(directCurrencyCtx.CurrencyCode))
        {
            currentBasket = await checkoutService.EnsureBasketCurrencyAsync(new EnsureBasketCurrencyParameters
            {
                Basket = currentBasket,
                CurrencyCode = directCurrencyCtx.CurrencyCode,
                CurrencySymbol = directCurrencyCtx.CurrencySymbol
            }, cancellationToken);
        }

        // Ensure server-side payment fee and payment-method discounts reflect the submitted DirectForm method
        await SyncSubmittedPaymentMethodAsync(
            currentBasket,
            session,
            request.ProviderAlias,
            resolvedMethodAlias,
            cancellationToken);

        if (await QuoteTotalGuard.GetChangeAsync(
                currentBasket, session, checkoutSessionService, currencyService, cancellationToken, totalOnPage: request.QuoteTotalShown) is { } directTotalChange)
        {
            return CreateTotalChangedResult(directTotalChange);
        }

        if (request.InvoiceId.HasValue && request.InvoiceId.Value != Guid.Empty)
        {
            invoice = await invoiceService.GetInvoiceAsync(request.InvoiceId.Value, cancellationToken);
            if (invoice == null && authorizedMethod.RequiresInvoiceBeforeSession)
            {
                return CheckoutApiResult.NotFound(new ProcessPaymentResultDto
                {
                    Success = false,
                    InvoiceId = request.InvoiceId.Value,
                    ErrorMessage = "Invoice not found."
                });
            }

            if (invoice != null)
            {
                var directMethodParityError = guardService.ValidateInvoicePaymentMethodParity(
                    invoice,
                    request.ProviderAlias,
                    resolvedMethodAlias);
                if (directMethodParityError != null)
                {
                    return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                    {
                        Success = false,
                        InvoiceId = invoice.Id,
                        ErrorMessage = directMethodParityError
                    });
                }

                var directJurisdictionError = CheckoutInvoicePricingParityHelper.ValidateBasketInvoiceJurisdictionAndTotalsParity(
                    invoice,
                    currentBasket,
                    session);
                if (directJurisdictionError != null)
                {
                    return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                    {
                        Success = false,
                        InvoiceId = invoice.Id,
                        ErrorMessage = directJurisdictionError
                    });
                }

                // Guard legacy/unstamped invoices whose payment fee or discount differs from the synced DirectForm basket
                var directPricingError = CheckoutInvoicePricingParityHelper.ValidateUnstampedInvoicePricing(invoice, currentBasket);
                if (directPricingError != null)
                {
                    return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                    {
                        Success = false,
                        InvoiceId = invoice.Id,
                        ErrorMessage = directPricingError
                    });
                }
            }
        }
        else
        {
            invoice = CheckoutInvoicePricingParityHelper.ForThisBuyer(
                await invoiceService.GetUnpaidInvoiceForBasketAsync(currentBasket.Id, cancellationToken), currentBasket, session);
            if (invoice != null &&
                guardService.ValidateInvoicePaymentMethodParity(invoice, request.ProviderAlias, resolvedMethodAlias) != null)
            {
                invoice = null;
            }
            if (invoice != null)
            {
                logger.LogInformation(
                    "Reusing existing unpaid invoice {InvoiceId} for basket {BasketId} in DirectForm payment",
                    invoice.Id,
                    currentBasket.Id);
                await checkoutSessionService.SetInvoiceIdAsync(currentBasket.Id, invoice.Id, cancellationToken);
            }
        }

        // Re-verify B2B Purchase Order credit limit INSIDE CustomerCreditLocks immediately before committing a new invoice.
        if (creditLockedPoCustomer?.CreditLimit is { } enforcedCreditLimit && statementService != null)
        {
            // An earlier try at this basket is no debt: the refused press or the card form before it left an unpaid invoice
            var balance = await statementService.GetOutstandingBalanceDuringCheckoutAsync(
                creditLockedPoCustomer.Id, currentBasket.Id, invoice?.Id, cancellationToken);
            var additionalExposure = invoice != null && invoice.CustomerId == creditLockedPoCustomer.Id
                ? 0m
                : currentBasket.Total;
            if (balance.CreditLimitExceeded ||
                balance.TotalOutstanding + additionalExposure > enforcedCreditLimit)
            {
                return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                {
                    Success = false,
                    ErrorMessage = "This order exceeds your account credit limit. Please contact accounts or choose another payment method."
                });
            }
        }

        // If no invoice exists, create one now (DirectForm flow - validation passed on frontend)
        if (invoice == null)
        {
            logger.LogInformation(
                "Creating invoice from basket {BasketId} during DirectForm payment submission",
                currentBasket.Id);

            // Validate checkout session has all required address data
            var validation = await guardService.ValidateCheckoutSessionAsync(session, cancellationToken);
            if (!validation.IsValid)
            {
                return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                {
                    Success = false,
                    ErrorMessage = validation.ErrorMessage
                });
            }

            // Re-validate stock before creating invoice
            var availability = await storefrontContextService.GetBasketAvailabilityAsync(
                currentBasket.LineItems,
                session.ShippingAddress.CountryCode,
                session.ShippingAddress.CountyState?.RegionCode,
                cancellationToken);

            if (!availability.AllItemsAvailable)
            {
                var onlyStockBlocked = availability.Items.All(i => i.CanShipToLocation);
                var hasOwnReleasableReservations = onlyStockBlocked &&
                    await invoiceService.HasReleasableUnpaidInvoiceReservationsAsync(currentBasket.Id, cancellationToken);

                if (!hasOwnReleasableReservations)
                {
                    return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                    {
                        Success = false,
                        ErrorMessage = "Some items in your basket are no longer available."
                    });
                }
            }

            var createResult = creditLockedPoCustomer?.CreditLimit != null &&
                               invoiceService is ICheckoutInvoiceService checkoutInvoiceForCreate
                ? await checkoutInvoiceForCreate.CreateOrderFromBasketWithCreditLimitAsync(
                    currentBasket,
                    session,
                    creditLockedPoCustomer.Id,
                    source: null,
                    cancellationToken: cancellationToken,
                    purchaseOrder: request.OrderTotalShown == null ? purchaseOrderNumber : null, // Its number makes an order final
                    suppressNotifications: true)
                : await invoiceService.CreateOrderFromBasketAsync(
                    currentBasket,
                    session,
                    source: null,
                    cancellationToken: cancellationToken,
                    purchaseOrder: request.OrderTotalShown == null ? purchaseOrderNumber : null, // Its number makes an order final
                    suppressNotifications: true);
            if (!createResult.Success || createResult.ResultObject == null)
            {
                var errorMsg = createResult.Messages.FirstOrDefault()?.Message ?? "Failed to create invoice";
                logger.Log(QuoteAvailability.IsProblem(errorMsg) ? LogLevel.Information : LogLevel.Error, "Invoice creation failed for basket {BasketId}: {Error}", currentBasket.Id, errorMsg);
                return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto { Success = false, ErrorMessage = errorMsg });
            }

            invoice = createResult.ResultObject;
            await checkoutSessionService.SetInvoiceIdAsync(currentBasket.Id, invoice.Id, cancellationToken);
            invoiceCreatedInThisRequest = true;

            logger.LogInformation(
                "Invoice {InvoiceId} created from basket {BasketId} during DirectForm payment",
                invoice.Id,
                currentBasket.Id);
        }

        // Always guard against cancelled, refunded, or already-paid invoices
        var directPayableError = guardService.ValidateInvoicePayable(invoice);
        if (directPayableError != null)
        {
            logger.LogWarning("ProcessDirectPayment blocked for invoice {InvoiceId}: {Reason}", invoice.Id, directPayableError);
            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                InvoiceId = invoice.Id,
                ErrorMessage = directPayableError
            });
        }

        // Validate ownership with multiple checks for defense in depth.
        // Skip this check if we just created the invoice - we know it's valid.
        if (!invoiceCreatedInThisRequest)
        {
            var ownership = await guardService.ValidateInvoiceCheckoutOwnershipAsync(
                invoice,
                invoice.Id,
                "ProcessDirectPayment",
                currentBasket,
                session,
                cancellationToken);
            if (!ownership.IsAuthorized)
            {
                return CheckoutApiResult.Forbidden(new ProcessPaymentResultDto
                {
                    Success = false,
                    ErrorMessage = ownership.ErrorMessage
                });
            }
        }

        if (OrderTotalGuard.GetNewTotal(
                invoice, currentBasket, request.OrderTotalShown, request.OrderCurrencyShown, currencyService) is { } newDirectTotal)
        {
            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                InvoiceId = invoice.Id,
                Status = UnconfirmedPaymentResults.NotChargedStatus,
                ErrorMessage = QuoteTotalGuard.CreateMessage(newDirectTotal),
                ErrorMessageKey = QuoteTotalGuard.MessageKey,
                OrderTotal = invoice.Total,
                OrderCurrency = invoice.CurrencyCode,
                FormattedTotal = newDirectTotal
            });
        }

        if (purchaseOrderNumber != null && string.IsNullOrWhiteSpace(invoice.PurchaseOrder))
        {
            var purchaseOrderResult = creditLockedPoCustomer?.CreditLimit != null &&
                                      invoiceService is ICheckoutInvoiceService checkoutInvoiceForPo
                ? await checkoutInvoiceForPo.SetPurchaseOrderWithCreditLimitAsync(
                    invoice.Id,
                    purchaseOrderNumber,
                    creditLockedPoCustomer.Id,
                    currentBasket.Id,
                    cancellationToken)
                : await invoiceService.UpdatePurchaseOrderAsync(invoice.Id, purchaseOrderNumber, cancellationToken);
            if (!purchaseOrderResult.Success)
            {
                return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                {
                    Success = false,
                    InvoiceId = invoice.Id,
                    Status = UnconfirmedPaymentResults.NotChargedStatus,
                    ErrorMessage = purchaseOrderResult.Messages.FirstOrDefault()?.Message ?? "The purchase order number could not be saved."
                });
            }

            invoice.PurchaseOrder = purchaseOrderNumber;
        }

        // Log form fields being processed (for security monitoring)
        if (sanitizedFormData.Any())
        {
            logger.LogInformation(
                "Processing DirectForm payment for invoice {InvoiceId} with provider {Provider}, method {Method}, fields: {Fields}",
                invoice.Id,
                request.ProviderAlias,
                resolvedMethodAlias,
                string.Join(", ", sanitizedFormData.Keys));
        }

        // Apply any session gift cards first for split-tender checkout and charge only remaining balance due
        var directRedeemedGiftCards = new List<CheckoutGiftCardHelper.RedeemedGiftCardEntry>();
        var directChargeAmount = invoice.Total;
        if (giftCardService != null && session.AppliedGiftCards.Count > 0)
        {
            var authCustomerId = await CheckoutGiftCardHelper.ResolveAuthenticatedCustomerIdAsync(memberManager, customerService, cancellationToken);
            var gcOutcome = await CheckoutGiftCardHelper.RedeemSessionGiftCardsForInvoiceAsync(
                giftCardService,
                paymentService,
                invoice,
                session,
                directRedeemedGiftCards,
                authCustomerId,
                cancellationToken).UnlessCancelledAsync(invoiceService, invoice.Id);
            if (!gcOutcome.Success)
            {
                await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                    giftCardService,
                    paymentService,
                    logger,
                    invoice.Id,
                    directRedeemedGiftCards,
                    CancellationToken.None);
                return CheckoutApiResult.Ok(new ProcessPaymentResultDto
                {
                    Success = false,
                    InvoiceId = invoice.Id,
                    ErrorMessage = gcOutcome.ErrorMessage ?? "Gift card redemption failed."
                });
            }

            directChargeAmount = gcOutcome.RemainingBalanceDue;
            if (directChargeAmount <= 0m)
            {
                if (isDirectSubscription || guardService.InvoiceHasSubscriptionProducts(invoice))
                {
                    await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                        giftCardService,
                        paymentService,
                        logger,
                        invoice.Id,
                        directRedeemedGiftCards,
                        CancellationToken.None);
                    return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                    {
                        Success = false,
                        InvoiceId = invoice.Id,
                        ErrorMessage = "Subscription orders require a payment method on file for recurring billing."
                    });
                }

                await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoice.Id, CancellationToken.None);
                guardService.SetConfirmationToken(invoice.Id);
                guardService.ClearBasketCookieAndSession(invoice.BasketId);

                return CheckoutApiResult.Ok(new ProcessPaymentResultDto
                {
                    Success = true,
                    InvoiceId = invoice.Id,
                    PaymentId = directRedeemedGiftCards.FirstOrDefault()?.PaymentId,
                    TransactionId = $"gc-full-{invoice.Id:N}",
                    RedirectUrl = StoreRoutingHelper.BuildCheckoutUrl(httpContextAccessor.HttpContext, $"confirmation/{invoice.Id}"),
                    HasPostPurchaseOffers = false
                });
            }
        }

        // Build the process payment request for DirectForm
        var processRequest = new ProcessPaymentRequest
        {
            InvoiceId = invoice.Id,
            ProviderAlias = request.ProviderAlias,
            MethodAlias = resolvedMethodAlias,
            Amount = directChargeAmount,
            CurrencyCode = invoice.CurrencyCode,
            CustomerEmail = invoice.BillingAddress?.Email,
            CustomerName = invoice.BillingAddress?.Name,
            FormData = sanitizedFormData,
            IdempotencyKey = request.IdempotencyKey
        };

        // Process the payment
        CrudResult<Payment> result;
        try
        {
            result = await paymentService.ProcessPaymentAsync(processRequest, cancellationToken);
        }
        catch
        {
            if (giftCardService != null && directRedeemedGiftCards.Count > 0)
            {
                await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                    giftCardService,
                    paymentService,
                    logger,
                    invoice.Id,
                    directRedeemedGiftCards,
                    CancellationToken.None);
            }

            throw;
        }

        if (UnconfirmedPaymentResults.WasNotSent(result.ResultObject))
        {
            return CheckoutApiResult.BadRequest(UnconfirmedPaymentResults.CreateNotSent(invoice.Id, result.ResultObject!.PaymentResult!));
        }

        if (!result.Success && UnconfirmedPaymentResults.IsUnconfirmed(result.ResultObject))
        {
            return CheckoutApiResult.Ok(UnconfirmedPaymentResults.Create(invoice.Id));
        }

        if (!result.Success)
        {
            if (giftCardService != null && directRedeemedGiftCards.Count > 0)
            {
                await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                    giftCardService,
                    paymentService,
                    logger,
                    invoice.Id,
                    directRedeemedGiftCards,
                    CancellationToken.None);
            }

            var errorMessage = result.Messages
                .Where(m => m.ResultMessageType == Merchello.Core.Shared.Models.Enums.ResultMessageType.Error)
                .Select(m => m.Message)
                .FirstOrDefault() ?? "Payment processing failed.";

            logger.LogWarning(
                "DirectForm payment processing failed for invoice {InvoiceId} with provider {Provider}: {Error}",
                invoice.Id,
                request.ProviderAlias,
                errorMessage);

            return CheckoutApiResult.Ok(new ProcessPaymentResultDto
            {
                Success = false,
                InvoiceId = invoice.Id,
                Status = result.ResultObject == null ? UnconfirmedPaymentResults.NotChargedStatus : null,
                IsPaymentAttemptOver = result.ResultObject != null,
                ErrorMessage = errorMessage
            });
        }

        // Check if payment was recorded (may be skipped for Purchase Order)
        if (result.ResultObject == null)
        {
            // Publish deferred invoice/order notifications now that order is confirmed (SkipPaymentRecording)
            await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoice.Id, CancellationToken.None);

            // Set confirmation token to authorize viewing the confirmation page
            guardService.SetConfirmationToken(invoice.Id);

            // Clear basket after successful order submission
            guardService.ClearBasketCookieAndSession(invoice.BasketId);

            logger.LogInformation(
                "DirectForm payment accepted for invoice {InvoiceId} with provider {Provider} (no payment recorded - awaiting payment)",
                invoice.Id,
                request.ProviderAlias);

            return CheckoutApiResult.Ok(new ProcessPaymentResultDto
            {
                Success = true,
                InvoiceId = invoice.Id,
                PaymentId = null,
                TransactionId = null,
                RedirectUrl = StoreRoutingHelper.BuildCheckoutUrl(httpContextAccessor.HttpContext, $"confirmation/{invoice.Id}")
            });
        }

        if (result.ResultObject.InvoiceId != invoice.Id)
        {
            if (giftCardService != null && directRedeemedGiftCards.Count > 0)
            {
                await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                    giftCardService,
                    paymentService,
                    logger,
                    invoice.Id,
                    directRedeemedGiftCards,
                    CancellationToken.None);
            }

            logger.LogError(
                "DirectForm payment {PaymentId} returned for invoice {RequestedInvoiceId} belongs to invoice {ActualInvoiceId}.",
                result.ResultObject.Id,
                invoice.Id,
                result.ResultObject.InvoiceId);

            return CheckoutApiResult.Ok(new ProcessPaymentResultDto
            {
                Success = false,
                InvoiceId = invoice.Id,
                ErrorMessage = "Payment could not be verified for this order."
            });
        }

        if (result.ResultObject.PaymentResult?.Status == PaymentResultStatus.Pending)
        {
            logger.LogInformation(
                "DirectForm payment pending async confirmation for invoice {InvoiceId} with provider {Provider}, TransactionId: {TransactionId}",
                invoice.Id,
                request.ProviderAlias,
                result.ResultObject.TransactionId);

            var pendingReturnUrl = StoreRoutingHelper.BuildCheckoutUrl(
                httpContextAccessor.HttpContext,
                $"return?invoiceId={invoice.Id}&provider={Uri.EscapeDataString(request.ProviderAlias)}");
            if (!string.IsNullOrWhiteSpace(result.ResultObject.TransactionId))
            {
                pendingReturnUrl += $"&transactionId={Uri.EscapeDataString(result.ResultObject.TransactionId)}";
            }

            return CheckoutApiResult.Ok(new ProcessPaymentResultDto
            {
                Success = true,
                InvoiceId = invoice.Id,
                TransactionId = result.ResultObject.TransactionId,
                Status = "pending",
                RedirectUrl = pendingReturnUrl
            });
        }

        var postDirectCt = CancellationToken.None;
        var (isDirectSettledOrAuthorized, directPostPaymentStatus) = await IsInvoiceCoveredAfterPaymentAsync(
            invoice,
            directChargeAmount,
            result.ResultObject,
            postDirectCt);
        if (!isDirectSettledOrAuthorized)
        {
            if (giftCardService != null && directRedeemedGiftCards.Count > 0)
            {
                await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                    giftCardService,
                    paymentService,
                    logger,
                    invoice.Id,
                    directRedeemedGiftCards,
                    CancellationToken.None);
            }

            logger.LogWarning(
                "DirectForm payment {PaymentId} for invoice {InvoiceId} did not settle full invoice total (Status={Status}, Recorded={Amount}, InvoiceTotal={InvoiceTotal}).",
                result.ResultObject.Id,
                invoice.Id,
                directPostPaymentStatus,
                result.ResultObject.Amount,
                invoice.Total);

            return CheckoutApiResult.Ok(new ProcessPaymentResultDto
            {
                Success = false,
                InvoiceId = invoice.Id,
                ErrorMessage = "Payment did not cover the order total. Please contact support."
            });
        }

        // Publish deferred invoice/order notifications now that payment is confirmed
        await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoice.Id, postDirectCt);

        // Set confirmation token to authorize viewing the confirmation page
        guardService.SetConfirmationToken(invoice.Id);

        // Clear basket after successful payment
        guardService.ClearBasketCookieAndSession(invoice.BasketId);

        logger.LogInformation(
            "DirectForm payment processed successfully for invoice {InvoiceId} with provider {Provider}, PaymentId: {PaymentId}, TransactionId: {TransactionId}",
            invoice.Id,
            request.ProviderAlias,
            result.ResultObject.Id,
            result.ResultObject.TransactionId);

        var redirectUrl = await ResolvePostPurchaseRedirectSafeAsync(
            invoice.Id,
            request.ProviderAlias,
            null,
            postDirectCt);

        return CheckoutApiResult.Ok(new ProcessPaymentResultDto
        {
            Success = true,
            InvoiceId = invoice.Id,
            PaymentId = result.ResultObject.Id,
            TransactionId = result.ResultObject.TransactionId,
            RedirectUrl = redirectUrl,
            HasPostPurchaseOffers = IsPostPurchaseRedirect(redirectUrl)
        });
                },
                cancellationToken),
            cancellationToken);
        await OrderTotalGuard.RefreshBasketAsync(directResult, checkoutService, checkoutSessionService, cancellationToken);
        return directResult;
    }

    // =====================================================
    // Express, Widget & Saved Checkout Delegation
    // =====================================================

    /// <inheritdoc />
    public Task<IReadOnlyCollection<ExpressCheckoutMethodDto>> GetExpressCheckoutMethodsAsync(
        CancellationToken cancellationToken = default)
        => expressPaymentService.GetExpressCheckoutMethodsAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<CheckoutApiResult> ProcessExpressCheckoutAsync(
        ExpressCheckoutRequestDto request,
        CancellationToken cancellationToken = default) =>
        // A confirmed Stripe intent has been charged already, so the express service has to deal with it either way
        !IsPaymentIntentToken(request.PaymentToken) &&
        await GetCurrentBasketPaymentHoldAsync(cancellationToken) is { } paymentHold
            ? CheckoutApiResult.BadRequest(new ExpressCheckoutResponseDto { Success = false, ErrorMessage = paymentHold })
            : await expressPaymentService.ProcessExpressCheckoutAsync(request, cancellationToken);

    /// <inheritdoc />
    public Task<ExpressCheckoutConfigDto> GetExpressCheckoutConfigAsync(
        CancellationToken cancellationToken = default)
        => expressPaymentService.GetExpressCheckoutConfigAsync(cancellationToken);

    /// <inheritdoc />
    public Task<ExpressCheckoutConfigDto> BuildExpressConfigFromBasketAsync(
        Basket basket,
        CancellationToken ct = default)
        => expressPaymentService.BuildExpressConfigFromBasketAsync(basket, ct);

    /// <inheritdoc />
    public Task<CheckoutApiResult> QuoteExpressCheckoutAsync(
        ExpressQuoteRequestDto request,
        CancellationToken ct = default)
        => expressPaymentService.QuoteExpressCheckoutAsync(request, ct);

    /// <inheritdoc />
    public async Task<CheckoutApiResult> CreateExpressPaymentIntentAsync(
        ExpressPaymentIntentRequestDto request,
        CancellationToken cancellationToken = default) =>
        await GetCurrentBasketPaymentHoldAsync(cancellationToken) is { } paymentHold
            ? CheckoutApiResult.BadRequest(new ExpressPaymentIntentResponseDto { Success = false, ErrorMessage = paymentHold })
            : await expressPaymentService.CreateExpressPaymentIntentAsync(request, cancellationToken);

    /// <inheritdoc />
    public async Task<CheckoutApiResult> CreateWidgetOrderAsync(
        string providerAlias,
        CreateWidgetOrderDto request,
        CancellationToken cancellationToken = default) =>
        await GetCurrentBasketPaymentHoldAsync(cancellationToken) is { } paymentHold
            ? CheckoutApiResult.Ok(new CreateWidgetOrderResultDto { Success = false, ErrorMessage = paymentHold })
            : await expressPaymentService.CreateWidgetOrderAsync(providerAlias, request, cancellationToken);

    /// <inheritdoc />
    public async Task<CheckoutApiResult> CaptureWidgetOrderAsync(
        string providerAlias,
        CaptureWidgetOrderDto request,
        CancellationToken cancellationToken = default)
    {
        // The page stays usable while the wallet is open, so the basket can change before the shopper approves.
        // Capturing would then charge the old total, so check first, as ProcessPayment does.
        if (request.InvoiceId is { } invoiceId &&
            await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken) is { } basket &&
            await invoiceService.GetInvoiceAsync(invoiceId, cancellationToken) is { } invoice &&
            guardService.ValidateInvoicePayable(invoice) == null)
        {
            var parityError = CheckoutInvoicePricingParityHelper.ValidateBasketInvoiceJurisdictionAndTotalsParity(
                invoice,
                basket,
                await checkoutSessionService.GetSessionAsync(basket.Id, cancellationToken));
            if (parityError != null)
            {
                return CheckoutApiResult.Ok(new CaptureWidgetOrderResultDto
                {
                    Success = false,
                    InvoiceId = invoice.Id,
                    ErrorMessage = parityError
                });
            }
        }

        return await expressPaymentService.CaptureWidgetOrderAsync(providerAlias, request, cancellationToken);
    }

    /// <inheritdoc />
    public Task<CheckoutApiResult> ValidateWorldPayApplePayMerchantAsync(
        ApplePayValidationRequestDto request,
        CancellationToken cancellationToken = default)
        => expressPaymentService.ValidateWorldPayApplePayMerchantAsync(request, cancellationToken);

    /// <inheritdoc />
    public Task<CheckoutApiResult> PatchPayPalExpressOrderAsync(
        PatchPayPalExpressOrderDto request,
        CancellationToken cancellationToken = default)
        => expressPaymentService.PatchPayPalExpressOrderAsync(request, cancellationToken);

    /// <inheritdoc />
    public Task<CheckoutApiResult> GetPaymentOptionsAsync(CancellationToken cancellationToken = default)
        => savedPaymentService.GetPaymentOptionsAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<CheckoutApiResult> ProcessSavedPaymentAsync(
        ProcessSavedPaymentMethodDto request,
        CancellationToken cancellationToken = default) =>
        // After a 3D Secure check the request finishes a payment that was already made
        string.IsNullOrWhiteSpace(request.ConfirmedPaymentIntentId) &&
        await GetCurrentBasketPaymentHoldAsync(cancellationToken) is { } paymentHold
            ? CheckoutApiResult.BadRequest(new ProcessPaymentResultDto { Success = false, InvoiceId = request.InvoiceId ?? Guid.Empty, ErrorMessage = paymentHold })
            : await savedPaymentService.ProcessSavedPaymentAsync(request, cancellationToken);

    /// <summary>
    /// Completes a zero-value ($0.00) checkout order after server-side total re-verification.
    /// </summary>
    public async Task<CheckoutApiResult> CompleteZeroTotalCheckoutAsync(
        CompleteZeroTotalCheckoutDto? request = null,
        CancellationToken cancellationToken = default)
    {
        var currentBasket = await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken);
        if (currentBasket == null || currentBasket.LineItems.Count == 0)
        {
            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                ErrorMessage = "No items in basket."
            });
        }

        // Serialize concurrent zero-total and 100%-gift-card submissions per basket so parallel clicks/retries
        // cannot mint duplicate orders or debit a gift card balance twice.
        return await BasketCheckoutLocks.ExecuteLockedAsync(
            currentBasket.Id,
            () => CompleteZeroTotalCheckoutLockedAsync(currentBasket, request, cancellationToken),
            cancellationToken);
    }

    private async Task<CheckoutApiResult> CompleteZeroTotalCheckoutLockedAsync(
        Basket currentBasket,
        CompleteZeroTotalCheckoutDto? request,
        CancellationToken cancellationToken)
    {
        // Idempotent guard: if an earlier concurrent call already settled this basket, return its confirmation.
        var existingSettledZero = await invoiceService.GetPaidInvoiceForBasketAsync(currentBasket.Id, cancellationToken);
        if (existingSettledZero != null && guardService.ValidateInvoicePayable(existingSettledZero) != null)
        {
            var settledZeroCt = CancellationToken.None;
            await invoiceService.PublishDeferredInvoiceNotificationsAsync(existingSettledZero.Id, settledZeroCt);
            guardService.SetConfirmationToken(existingSettledZero.Id);
            guardService.ClearBasketCookieAndSession(existingSettledZero.BasketId);

            var settledZeroPayment = existingSettledZero.Payments?
                .Where(p => p.PaymentSuccess && p.PaymentType == PaymentType.Payment)
                .OrderByDescending(p => p.DateCreated)
                .FirstOrDefault();

            return CheckoutApiResult.Ok(new ProcessPaymentResultDto
            {
                Success = true,
                InvoiceId = existingSettledZero.Id,
                PaymentId = settledZeroPayment?.Id,
                TransactionId = settledZeroPayment?.TransactionId ?? $"zero-{existingSettledZero.Id:N}",
                RedirectUrl = StoreRoutingHelper.BuildCheckoutUrl(httpContextAccessor.HttpContext, $"confirmation/{existingSettledZero.Id}"),
                HasPostPurchaseOffers = false
            });
        }

        var session = await BasketPickup.GetSessionAsync(checkoutSessionService, currentBasket, cancellationToken);

        // Fallback to basket addresses if volatile HTTP session expired
        if (string.IsNullOrWhiteSpace(session.BillingAddress.Name) &&
            !string.IsNullOrWhiteSpace(currentBasket.BillingAddress.Name))
        {
            session.BillingAddress = currentBasket.BillingAddress;
            session.ShippingAddress = currentBasket.ShippingAddress;
        }

        // Validate digital products require an authenticated customer account
        if (await checkoutService.BasketHasDigitalProductsAsync(
                new BasketHasDigitalProductsParameters { Basket = currentBasket },
                cancellationToken))
        {
            if (!await guardService.IsAuthenticatedCustomerAsync(cancellationToken))
            {
                return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                {
                    Success = false,
                    ErrorMessage = "An account is required to purchase digital products. Please sign in or create an account."
                });
            }
        }

        // Enforce subscription account login, recurring billing consent, and required store order terms
        if (guardService.BasketHasSubscriptionProducts(currentBasket))
        {
            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                ErrorMessage = "Subscription orders require a payment method on file for recurring billing."
            });
        }

        var zeroConsentError = await guardService.ValidateSubscriptionAndConsentRequirementsAsync(
            currentBasket,
            invoice: null,
            request?.AcceptedTerms,
            request?.AcceptedRecurringBilling,
            requireConsent: true,
            cancellationToken);
        if (zeroConsentError != null)
        {
            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                ErrorMessage = zeroConsentError
            });
        }

        // Validate addresses
        var validation = await guardService.ValidateCheckoutSessionAsync(session, cancellationToken);
        if (!validation.IsValid)
        {
            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                ErrorMessage = validation.ErrorMessage
            });
        }

        // Enforce shipping selection requirement when physical items require shipping
        var requiresShipping = guardService.BasketRequiresShipping(currentBasket);
        if (requiresShipping && session.SelectedShippingOptions.Count == 0)
        {
            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                ErrorMessage = "Please select a shipping method before continuing."
            });
        }

        // Clear any selected payment method fee before recalculating for zero-value verification
        session.SelectedPaymentProviderAlias = null;
        session.SelectedPaymentMethodAlias = null;
        await checkoutSessionService.SaveSelectedPaymentMethodAsync(
            currentBasket.Id,
            null,
            null,
            cancellationToken);

        // Authoritatively resolve shipping cost and recalculate basket server-side (tamper guard)
        decimal? shippingOverride = 0m;
        decimal? taxableShippingOverride = 0m;
        if (requiresShipping)
        {
            var groupingResult = await checkoutService.GetOrderGroupsAsync(
                new GetOrderGroupsParameters
                {
                    Basket = currentBasket,
                    Session = session
                },
                cancellationToken);

            if (!groupingResult.Success || groupingResult.Groups.Count == 0)
            {
                return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                {
                    Success = false,
                    ErrorMessage = groupingResult.Errors.FirstOrDefault()
                        ?? "Unable to calculate shipping for your address. Please review your shipping selection."
                });
            }

            decimal resolvedShipping = 0m;
            decimal resolvedTaxableShipping = 0m;
            var providerRatesIncludeTaxCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var group in groupingResult.Groups)
            {
                if (!session.SelectedShippingOptions.TryGetValue(group.GroupId, out var selectedKey) ||
                    string.IsNullOrWhiteSpace(selectedKey))
                {
                    return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                    {
                        Success = false,
                        ErrorMessage = "Please select a shipping method for all items before continuing."
                    });
                }

                var matchedOption = group.AvailableShippingOptions.FirstOrDefault(o =>
                    string.Equals(o.SelectionKey, selectedKey, StringComparison.OrdinalIgnoreCase));
                if (matchedOption == null)
                {
                    return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                    {
                        Success = false,
                        ErrorMessage = "Selected shipping method is no longer available. Please review your shipping selection."
                    });
                }

                // The price the page showed, while it is still valid, as on the order
                var optionCost = Math.Max(0m, matchedOption.Cost);
                if (session.QuotedShippingCosts.TryGetValue(group.GroupId, out var shownCost) &&
                    shownCost.IsValidFor(selectedKey, QuotedShippingCost.ComputeBasketFingerprint(currentBasket, session.ShippingAddress)))
                {
                    optionCost = Math.Clamp(shownCost.Cost, 0m, optionCost);
                }
                resolvedShipping += optionCost;

                var ratesIncludeTax = basketCalculationService != null
                    ? await basketCalculationService.DoesShippingProviderIncludeTaxAsync(
                        matchedOption.ProviderKey,
                        providerRatesIncludeTaxCache,
                        cancellationToken)
                    : (session.QuotedShippingCosts.TryGetValue(group.GroupId, out var quoted) &&
                       string.Equals(quoted.SelectionKey, selectedKey, StringComparison.OrdinalIgnoreCase) &&
                       quoted.RatesIncludeTax);
                if (!ratesIncludeTax)
                {
                    resolvedTaxableShipping += optionCost;
                }
            }

            shippingOverride = resolvedShipping;
            taxableShippingOverride = resolvedTaxableShipping;
        }

        await checkoutService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = currentBasket,
            CountryCode = session.ShippingAddress.CountryCode ?? session.BillingAddress.CountryCode,
            RegionCode = session.ShippingAddress.CountyState?.RegionCode ?? session.BillingAddress.CountyState?.RegionCode,
            ShippingAmountOverride = shippingOverride,
            TaxableShippingAmountOverride = taxableShippingOverride,
            ClearPaymentMethodSelection = true
        }, cancellationToken);

        // Strict server-side zero-total (or 100%-gift-card-covered) tamper guard using presentment currency math
        var hasGiftCardsCoveringTotal = false;
        if (currentBasket.Total > 0m &&
            giftCardService != null &&
            session.AppliedGiftCards.Count > 0 &&
            !currentBasket.LineItems.Any(li => li.LineItemType == LineItemType.GiftCard))
        {
            var displayCtx = await storefrontContextService.GetDisplayContextAsync(cancellationToken);
            var expectedCurrency = displayCtx.CurrencyCode;
            var expectedDisplayTotal = currencyService != null
                ? currentBasket.GetDisplayAmounts(displayCtx, currencyService).Total
                : Math.Round(
                    currentBasket.Total * displayCtx.ExchangeRate,
                    displayCtx.DecimalPlaces,
                    MidpointRounding.AwayFromZero);

            decimal verifiedGiftCardBalance = 0m;
            foreach (var gc in session.AppliedGiftCards)
            {
                var check = await giftCardService.CheckBalanceAsync(gc.Code, gc.Pin, cancellationToken);
                if (check.IsValid &&
                    string.Equals(check.CurrencyCode, expectedCurrency, StringComparison.OrdinalIgnoreCase))
                {
                    var applyCap = gc.MaxApplyAmount is > 0m
                        ? Math.Min(gc.MaxApplyAmount.Value, check.CurrentBalance)
                        : check.CurrentBalance;
                    verifiedGiftCardBalance += Math.Max(0m, applyCap);
                }
            }

            hasGiftCardsCoveringTotal = verifiedGiftCardBalance >= expectedDisplayTotal;
        }

        if (currentBasket.Total != 0m && !hasGiftCardsCoveringTotal)
        {
            logger.LogWarning(
                "Rejected zero-total checkout for basket {BasketId}: recalculated total is {Total}",
                currentBasket.Id,
                currentBasket.Total);

            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                ErrorMessage = "Order total is not zero. Please select a payment method to complete your order."
            });
        }

        if (await QuoteTotalGuard.GetChangeAsync(currentBasket, session, checkoutSessionService, currencyService, cancellationToken) is { } zeroTotalChange)
        {
            return CreateTotalChangedResult(zeroTotalChange);
        }

        // Sync display currency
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

        // Check for reusable unpaid invoice or validate stock before creating invoice
        var existingUnpaidInvoice = CheckoutInvoicePricingParityHelper.ForThisBuyer(
            await invoiceService.GetUnpaidInvoiceForBasketAsync(currentBasket.Id, cancellationToken), currentBasket, session);
        Invoice invoice;
        if (existingUnpaidInvoice != null && existingUnpaidInvoice.Total == 0m)
        {
            invoice = existingUnpaidInvoice;
            await checkoutSessionService.SetInvoiceIdAsync(currentBasket.Id, invoice.Id, cancellationToken);
        }
        else
        {
            var availability = await storefrontContextService.GetBasketAvailabilityAsync(
                currentBasket.LineItems,
                session.ShippingAddress.CountryCode,
                session.ShippingAddress.CountyState?.RegionCode,
                cancellationToken);

            if (!availability.AllItemsAvailable)
            {
                var onlyStockBlocked = availability.Items.All(i => i.CanShipToLocation);
                var hasOwnReleasableReservations = onlyStockBlocked &&
                    await invoiceService.HasReleasableUnpaidInvoiceReservationsAsync(currentBasket.Id, cancellationToken);

                if (!hasOwnReleasableReservations)
                {
                    var unavailableItems = availability.Items
                        .Where(i => !i.CanShipToLocation || !i.HasStock)
                        .Select(i => i.StatusMessage)
                        .ToList();

                    await notificationPublisher.PublishAsync(
                        new StockValidationFailedAtCheckoutNotification(currentBasket.Id, unavailableItems),
                        cancellationToken);

                    return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                    {
                        Success = false,
                        ErrorMessage = "Some items in your basket are no longer available. Please review your basket and try again."
                    });
                }
            }

            var createResult = await invoiceService.CreateOrderFromBasketAsync(
                currentBasket,
                session,
                source: null,
                cancellationToken: cancellationToken,
                suppressNotifications: true);

            if (!createResult.Success || createResult.ResultObject == null)
            {
                var errorMsg = createResult.Messages.FirstOrDefault()?.Message ?? "Failed to create order.";
                return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                {
                    Success = false,
                    ErrorMessage = errorMsg
                });
            }

            invoice = createResult.ResultObject;
            await checkoutSessionService.SetInvoiceIdAsync(currentBasket.Id, invoice.Id, cancellationToken);
        }

        // Belt-and-suspenders check against finalized invoice total (zero-total OR 100%-gift-card-covered),
        // serialized under InvoicePaymentLocks so concurrent invoice-level settlement cannot double-redeem gift cards.
        return await InvoicePaymentLocks.ExecuteLockedAsync(invoice.Id, async () =>
        {
            var freshZeroInvoice = await invoiceService.GetInvoiceAsync(invoice.Id, cancellationToken) ?? invoice;
            var zeroPayableError = guardService.ValidateInvoicePayable(freshZeroInvoice);
            if (zeroPayableError != null)
            {
                var existingPaid = await invoiceService.GetPaidInvoiceForBasketAsync(currentBasket.Id, cancellationToken);
                if (existingPaid != null && existingPaid.Id == freshZeroInvoice.Id)
                {
                    await invoiceService.PublishDeferredInvoiceNotificationsAsync(existingPaid.Id, CancellationToken.None);
                    guardService.SetConfirmationToken(existingPaid.Id);
                    guardService.ClearBasketCookieAndSession(existingPaid.BasketId);
                    var existingPayment = existingPaid.Payments?
                        .Where(p => p.PaymentSuccess && p.PaymentType == PaymentType.Payment)
                        .OrderByDescending(p => p.DateCreated)
                        .FirstOrDefault();
                    return CheckoutApiResult.Ok(new ProcessPaymentResultDto
                    {
                        Success = true,
                        InvoiceId = existingPaid.Id,
                        PaymentId = existingPayment?.Id,
                        TransactionId = existingPayment?.TransactionId ?? $"zero-{existingPaid.Id:N}",
                        RedirectUrl = StoreRoutingHelper.BuildCheckoutUrl(httpContextAccessor.HttpContext, $"confirmation/{existingPaid.Id}"),
                        HasPostPurchaseOffers = false
                    });
                }

                return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                {
                    Success = false,
                    InvoiceId = freshZeroInvoice.Id,
                    ErrorMessage = zeroPayableError
                });
            }

            invoice = freshZeroInvoice;

            if (invoice.Total != 0m && hasGiftCardsCoveringTotal && giftCardService != null)
            {
                var authCustomerId = await CheckoutGiftCardHelper.ResolveAuthenticatedCustomerIdAsync(memberManager, customerService, cancellationToken);
                var redeemed = new List<CheckoutGiftCardHelper.RedeemedGiftCardEntry>();
                var gcOutcome = await CheckoutGiftCardHelper.RedeemSessionGiftCardsForInvoiceAsync(
                    giftCardService,
                    paymentService,
                    invoice,
                    session,
                    redeemed,
                    authCustomerId,
                    cancellationToken).UnlessCancelledAsync(invoiceService, invoice.Id);
                if (!gcOutcome.Success || gcOutcome.RemainingBalanceDue > 0m)
                {
                    await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
                        giftCardService,
                        paymentService,
                        logger,
                        invoice.Id,
                        redeemed,
                        CancellationToken.None);
                    return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                    {
                        Success = false,
                        InvoiceId = invoice.Id,
                        ErrorMessage = gcOutcome.ErrorMessage ?? "Gift card balance is no longer sufficient to cover the order total."
                    });
                }

                await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoice.Id, CancellationToken.None);
                guardService.SetConfirmationToken(invoice.Id);
                guardService.ClearBasketCookieAndSession(invoice.BasketId);

                return CheckoutApiResult.Ok(new ProcessPaymentResultDto
                {
                    Success = true,
                    InvoiceId = invoice.Id,
                    PaymentId = redeemed.FirstOrDefault()?.PaymentId,
                    TransactionId = $"gc-full-{invoice.Id:N}",
                    RedirectUrl = StoreRoutingHelper.BuildCheckoutUrl(httpContextAccessor.HttpContext, $"confirmation/{invoice.Id}"),
                    HasPostPurchaseOffers = false
                });
            }

            if (invoice.Total != 0m)
            {
                logger.LogWarning(
                    "Rejected zero-total checkout for invoice {InvoiceId}: finalized invoice total is {Total}",
                    invoice.Id,
                    invoice.Total);

                return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                {
                    Success = false,
                    InvoiceId = invoice.Id,
                    ErrorMessage = "Order total is not zero. Please select a payment method to complete your order."
                });
            }

            var idempotencyKey = string.IsNullOrWhiteSpace(request?.IdempotencyKey)
                ? $"zero-{invoice.Id:N}"
                : request.IdempotencyKey.Trim();

            var recordResult = await paymentService.RecordPaymentAsync(new RecordPaymentParameters
            {
                InvoiceId = invoice.Id,
                ProviderAlias = Core.Constants.PaymentProviders.Aliases.Zero,
                MethodAlias = Core.Constants.PaymentProviders.Aliases.Zero,
                MethodDisplayName = "No Payment Required",
                TransactionId = $"zero-{invoice.Id:N}",
                IdempotencyKey = idempotencyKey,
                Amount = 0m,
                CurrencyCode = invoice.CurrencyCode,
                CaptureStatus = PaymentCaptureStatus.Captured
            }, cancellationToken);

            if (!recordResult.Success || recordResult.ResultObject == null)
            {
                var errorMsg = recordResult.Messages.FirstOrDefault()?.Message ?? "Failed to complete free order.";
                return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                {
                    Success = false,
                    InvoiceId = invoice.Id,
                    ErrorMessage = errorMsg
                });
            }

            if (await OrderCancelledWhilePaying.IsCancelledAsync(invoiceService, invoice.Id))
            {
                return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
                {
                    Success = false,
                    InvoiceId = invoice.Id,
                    ErrorMessage = OrderCancelledWhilePaying.Message
                });
            }

            await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoice.Id, CancellationToken.None);
            guardService.SetConfirmationToken(invoice.Id);
            guardService.ClearBasketCookieAndSession(invoice.BasketId);

            var redirectUrl = StoreRoutingHelper.BuildCheckoutUrl(httpContextAccessor.HttpContext, $"confirmation/{invoice.Id}");
            return CheckoutApiResult.Ok(new ProcessPaymentResultDto
            {
                Success = true,
                InvoiceId = invoice.Id,
                PaymentId = recordResult.ResultObject.Id,
                TransactionId = recordResult.ResultObject.TransactionId,
                RedirectUrl = redirectUrl,
                HasPostPurchaseOffers = false
            });
        }, cancellationToken);
    }

    private async Task<Guid?> FindOwnCustomerIdAsync(Basket? basket, Invoice? invoice, CancellationToken cancellationToken) =>
        await guardService.IsGuestOnlyCheckoutAsync(basket, invoice, cancellationToken: cancellationToken)
            ? null
            : await SignedInBuyer.FindOwnCustomerIdAsync(memberManager, customerService, invoice, cancellationToken);

    /// <summary>
    /// Applies the shopper's "save payment method" choice to the payment session that is already on screen, when the
    /// provider can do that without a new session. The invoice comes from the server-side checkout session (never
    /// from the client) and the provider verifies its session belongs to that invoice.
    /// </summary>
    public async Task<CheckoutApiResult> UpdatePaymentSessionVaultAsync(
        UpdatePaymentSessionVaultDto request,
        CancellationToken cancellationToken = default)
    {
        static CheckoutApiResult Rejected(string message) =>
            CheckoutApiResult.BadRequest(new UpdatePaymentSessionVaultResultDto { Success = false, ErrorMessage = message });

        if (string.IsNullOrWhiteSpace(request.ProviderAlias) || string.IsNullOrWhiteSpace(request.SessionId))
        {
            return Rejected("ProviderAlias and SessionId are required.");
        }

        var basket = await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken);
        if (basket == null || basket.LineItems.Count == 0)
        {
            return Rejected("No items in basket.");
        }

        var session = await checkoutSessionService.GetSessionAsync(basket.Id, cancellationToken);
        if (session.InvoiceId is not { } invoiceId || invoiceId == Guid.Empty)
        {
            return Rejected("There is no payment session to update.");
        }

        var provider = await providerManager.GetProviderAsync(request.ProviderAlias, requireEnabled: true, cancellationToken);
        if (provider == null)
        {
            return Rejected($"Payment provider '{request.ProviderAlias}' is not available.");
        }

        var (methodDefinition, methodAuthError) = guardService.ResolveAuthorizedStorefrontMethod(provider, request.MethodAlias);
        if (methodDefinition == null)
        {
            return Rejected(methodAuthError ?? "Selected payment method is not available in checkout.");
        }

        if (provider.Provider is not IPaymentSessionVaultUpdateProvider vaultUpdateProvider)
        {
            return Rejected("This payment provider cannot update a payment session in place.");
        }

        var invoice = await invoiceService.GetInvoiceAsync(invoiceId, cancellationToken);
        if (invoice == null ||
            invoice.BasketId != basket.Id ||
            invoice.IsCancelled ||
            invoice.Payments?.Any(p => p.PaymentSuccess && p.PaymentType == PaymentType.Payment) == true)
        {
            return Rejected("There is no payment session to update.");
        }

        // Same eligibility rules as creating the session: vaulting enabled for the provider and a signed-in member.
        var shouldSavePaymentMethod = (request.SavePaymentMethod || guardService.BasketHasSubscriptionProducts(basket))
            && provider.Metadata.SupportsVaultedPayments
            && provider.Setting?.IsVaultingEnabled == true;
        var ownCustomerId = await FindOwnCustomerIdAsync(basket, invoice, cancellationToken);
        if (shouldSavePaymentMethod && ownCustomerId == null)
        {
            shouldSavePaymentMethod = guardService.BasketHasSubscriptionProducts(basket) &&
                                      await memberManager.GetCurrentMemberAsync() != null;
        }

        PaymentSessionVaultUpdateResult result;
        try
        {
            result = await vaultUpdateProvider.UpdatePaymentSessionVaultAsync(
                new PaymentSessionVaultUpdateRequest
                {
                    InvoiceId = invoice.Id,
                    SessionId = request.SessionId.Trim(),
                    MethodAlias = methodDefinition.Alias,
                    SavePaymentMethod = shouldSavePaymentMethod,
                    CustomerId = OrderPaymentMethod.GetGatewayCustomerId(ownCustomerId, invoice.Id, shouldSavePaymentMethod),
                    CustomerEmail = string.IsNullOrWhiteSpace(session.BillingAddress.Email)
                        ? invoice.BillingAddress?.Email
                        : session.BillingAddress.Email,
                    CustomerName = string.IsNullOrWhiteSpace(session.BillingAddress.Name)
                        ? invoice.BillingAddress?.Name
                        : session.BillingAddress.Name
                },
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(
                ex,
                "Failed to update save-payment-method on the payment session for invoice {InvoiceId} via {Provider}",
                invoice.Id,
                request.ProviderAlias);
            return Rejected("Unable to update the payment session.");
        }

        return result.Success
            ? CheckoutApiResult.Ok(new UpdatePaymentSessionVaultResultDto { Success = true, SavePaymentMethod = shouldSavePaymentMethod })
            : Rejected(result.ErrorMessage ?? "Unable to update the payment session.");
    }

    /// <summary>
    /// Saves the selected payment method in the checkout session and recalculates basket totals
    /// including any configured payment method fee.
    /// </summary>
    public async Task<CheckoutApiResult> SelectPaymentMethodAsync(
        SelectPaymentMethodDto request,
        CancellationToken cancellationToken = default)
    {
        var basket = await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken);
        if (basket == null || basket.LineItems.Count == 0)
        {
            return CheckoutApiResult.BadRequest("No items in basket.");
        }

        var providerAlias = string.IsNullOrWhiteSpace(request.ProviderAlias) ? null : request.ProviderAlias.Trim();
        var methodAlias = string.IsNullOrWhiteSpace(request.MethodAlias) ? null : request.MethodAlias.Trim();

        await checkoutSessionService.SaveSelectedPaymentMethodAsync(
            basket.Id,
            providerAlias,
            methodAlias,
            cancellationToken);

        var session = await checkoutSessionService.GetSessionAsync(basket.Id, cancellationToken);
        var clearPaymentSelection = providerAlias == null && methodAlias == null;

        const int maxConcurrencyRetries = 3;
        List<string> discountWarnings = [];
        var currentBasket = basket;
        for (var attempt = 0; attempt < maxConcurrencyRetries; attempt++)
        {
            if (attempt > 0)
            {
                currentBasket = await checkoutService.GetBasketByIdAsync(
                    new GetBasketByIdParameters { BasketId = basket.Id }, cancellationToken);
                if (currentBasket == null || currentBasket.LineItems.Count == 0)
                {
                    return CheckoutApiResult.BadRequest("No items in basket.");
                }

                QuoteBuyer.UseIn(currentBasket, session);
            }

            var shippingOverride = currentBasket.Shipping > 0m || !guardService.BasketRequiresShipping(currentBasket)
                ? currentBasket.Shipping
                : (decimal?)null;

            var calcCountry = session.ShippingAddress.CountryCode ?? currentBasket.ShippingAddress.CountryCode;
            var calcRegion = session.ShippingAddress.CountyState?.RegionCode ?? currentBasket.ShippingAddress.CountyState?.RegionCode;

            await checkoutService.CalculateBasketAsync(new CalculateBasketParameters
            {
                Basket = currentBasket,
                CountryCode = calcCountry,
                RegionCode = calcRegion,
                ShippingAmountOverride = shippingOverride,
                SelectedPaymentProviderAlias = providerAlias,
                SelectedPaymentMethodAlias = methodAlias,
                ClearPaymentMethodSelection = clearPaymentSelection
            }, cancellationToken);

            // Refresh promotional discounts so PaymentMethodDiscountRule and PaymentFeeReward discounts
            // activate or clear immediately when the customer switches payment methods.
            discountWarnings = [];
            if (checkoutDiscountService != null)
            {
                var refreshResult = await checkoutDiscountService.RefreshPromotionalDiscountsAsync(
                    currentBasket,
                    calcCountry,
                    cancellationToken);
                if (refreshResult?.Messages != null)
                {
                    discountWarnings = refreshResult.Messages
                        .Where(m => m.ResultMessageType is ResultMessageType.Warning or ResultMessageType.Error)
                        .Select(m => m.Message)
                        .Where(m => !string.IsNullOrWhiteSpace(m))
                        .Select(m => m!)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }

                await checkoutService.CalculateBasketAsync(new CalculateBasketParameters
                {
                    Basket = currentBasket,
                    CountryCode = calcCountry,
                    RegionCode = calcRegion,
                    ShippingAmountOverride = shippingOverride,
                    SelectedPaymentProviderAlias = providerAlias,
                    SelectedPaymentMethodAlias = methodAlias,
                    ClearPaymentMethodSelection = clearPaymentSelection
                }, cancellationToken);
            }

            currentBasket.DateUpdated = DateTime.UtcNow;
            try
            {
                await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = currentBasket }, cancellationToken);
                basket = currentBasket;
                break;
            }
            catch (Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException) when (attempt < maxConcurrencyRetries - 1)
            {
                logger.LogWarning(
                    "Basket {BasketId} was modified concurrently during SelectPaymentMethodAsync (attempt {Attempt}). Reloading.",
                    basket.Id, attempt + 1);
            }
        }

        if (checkoutDtoMapper != null)
        {
            var dto = await checkoutDtoMapper.MapBasketToDtoWithCurrencyAsync(basket, cancellationToken);
            if (discountWarnings.Count > 0)
            {
                dto.Warnings.AddRange(discountWarnings);
            }
            return CheckoutApiResult.Ok(dto);
        }

        return CheckoutApiResult.Ok(new CheckoutBasketDto
        {
            Id = basket.Id,
            SubTotal = basket.SubTotal,
            Discount = basket.Discount,
            AdjustedSubTotal = basket.AdjustedSubTotal,
            Tax = basket.Tax,
            Shipping = basket.Shipping,
            PaymentFee = basket.PaymentFee ?? 0m,
            Total = basket.Total,
            Warnings = discountWarnings
        });
    }

    // =====================================================
    // Helper Methods
    // =====================================================

    private static string? ExtractPurchaseOrderNumber(
        string providerAlias,
        string? methodAlias,
        IReadOnlyDictionary<string, string> formData)
    {
        var effectiveMethodAlias = methodAlias ?? providerAlias;
        if (!string.Equals(effectiveMethodAlias, Core.Constants.PaymentProviders.Aliases.PurchaseOrder, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!formData.TryGetValue(Core.Constants.FormFields.PurchaseOrderNumber, out var purchaseOrderNumber) ||
            string.IsNullOrWhiteSpace(purchaseOrderNumber))
        {
            return null;
        }

        return purchaseOrderNumber.Trim();
    }

    /// <summary>
    /// Sanitizes form data values to prevent injection attacks.
    /// Trims whitespace and limits string length for security.
    /// </summary>
    private static Dictionary<string, string> SanitizeFormData(Dictionary<string, string>? formData)
    {
        if (formData == null || formData.Count == 0)
        {
            return new Dictionary<string, string>();
        }

        const int maxValueLength = 10000; // Reasonable limit for form field values

        return formData
            .Where(kvp => !string.IsNullOrEmpty(kvp.Key))
            .ToDictionary(
                kvp => kvp.Key.Trim(),
                kvp => kvp.Value?.Trim().Length > maxValueLength
                    ? kvp.Value.Trim()[..maxValueLength]
                    : kvp.Value?.Trim() ?? string.Empty
            );
    }

    private static bool IsPostPurchaseRedirect(string? redirectUrl) =>
        StoreRoutingHelper.IsPostPurchaseRedirect(redirectUrl);

    private async Task<bool> IsSafeRedirectUrlAsync(string? candidate, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        var trimmed = candidate.Trim();
        if (trimmed.Any(char.IsControl))
        {
            return false;
        }

        if (trimmed.StartsWith('/'))
        {
            return !trimmed.StartsWith("//", StringComparison.Ordinal) &&
                   !trimmed.StartsWith("/\\", StringComparison.Ordinal);
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        var httpContext = httpContextAccessor.HttpContext;
        if (httpContext?.Request.Host.HasValue != true)
        {
            return true;
        }

        var requestScheme = string.IsNullOrWhiteSpace(httpContext.Request.Scheme) ? Uri.UriSchemeHttps : httpContext.Request.Scheme;
        if (Uri.TryCreate($"{requestScheme}://{httpContext.Request.Host}", UriKind.Absolute, out var requestOrigin) &&
            OriginsMatch(uri, requestOrigin))
        {
            return true;
        }

        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
            var websiteUrl = runtime?.Merchello?.Store?.WebsiteUrl;
            if (!string.IsNullOrWhiteSpace(websiteUrl) &&
                Uri.TryCreate(websiteUrl.Trim(), UriKind.Absolute, out var storeOrigin) &&
                OriginsMatch(uri, storeOrigin))
            {
                return true;
            }
        }

        return false;
    }

    private static bool OriginsMatch(Uri candidate, Uri allowedOrigin) =>
        string.Equals(candidate.Scheme, allowedOrigin.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(candidate.Host, allowedOrigin.Host, StringComparison.OrdinalIgnoreCase) &&
        candidate.Port == allowedOrigin.Port;

    /// <summary>
    /// Origin of the host serving the checkout bridge endpoints: the current request origin (the Store Website URL may
    /// be a split-origin SPA, a www/apex variant or a production URL on a staging clone, none of which serve the bridge),
    /// falling back to the Store Website URL origin only when there is no request to derive it from.
    /// </summary>
    private async Task<string?> ResolveTrustedOriginAsync(CancellationToken ct)
    {
        var httpContext = httpContextAccessor.HttpContext;
        if (httpContext?.Request.Host.HasValue == true &&
            !string.IsNullOrWhiteSpace(httpContext.Request.Scheme))
        {
            return $"{httpContext.Request.Scheme}://{httpContext.Request.Host}".TrimEnd('/');
        }

        var configuredUri = await GetStoreWebsiteUriAsync(ct);
        if (configuredUri != null &&
            (configuredUri.Scheme == Uri.UriSchemeHttps ||
             (configuredUri.Scheme == Uri.UriSchemeHttp && configuredUri.IsLoopback)))
        {
            return configuredUri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        }

        return null;
    }

    /// <summary>
    /// Resolves the 3DS ACS return URL for a checkout bridge endpoint. The client-supplied URL is used only when it is
    /// an absolute https (http for loopback) URL without user-info, query or fragment, whose path is exactly
    /// <paramref name="bridgePath"/> and whose host[:port] is the current request host or the Store Website URL host.
    /// Otherwise the URL is built from <see cref="ResolveTrustedOriginAsync"/>.
    /// </summary>
    private async Task<string?> ResolveThreeDsBridgeUrlAsync(
        string? clientSuppliedUrl,
        string bridgePath,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(clientSuppliedUrl) &&
            Uri.TryCreate(clientSuppliedUrl.Trim(), UriKind.Absolute, out var candidate) &&
            (candidate.Scheme == Uri.UriSchemeHttps ||
             (candidate.Scheme == Uri.UriSchemeHttp && candidate.IsLoopback)) &&
            string.IsNullOrEmpty(candidate.UserInfo) &&
            string.IsNullOrEmpty(candidate.Query) &&
            string.IsNullOrEmpty(candidate.Fragment) &&
            string.Equals(candidate.AbsolutePath, bridgePath, StringComparison.Ordinal))
        {
            var requestHost = httpContextAccessor.HttpContext?.Request.Host ?? default;
            if (requestHost.HasValue && HostMatches(candidate, requestHost.Host, requestHost.Port))
            {
                return candidate.AbsoluteUri;
            }

            var websiteUri = await GetStoreWebsiteUriAsync(ct);
            if (websiteUri != null &&
                HostMatches(candidate, websiteUri.Host, websiteUri.IsDefaultPort ? null : websiteUri.Port))
            {
                return candidate.AbsoluteUri;
            }
        }

        var trustedOrigin = await ResolveTrustedOriginAsync(ct);
        return string.IsNullOrWhiteSpace(trustedOrigin) ? null : $"{trustedOrigin}{bridgePath}";
    }

    private static bool HostMatches(Uri candidate, string host, int? explicitPort) =>
        string.Equals(candidate.Host, host, StringComparison.OrdinalIgnoreCase) &&
        (explicitPort.HasValue ? candidate.Port == explicitPort.Value : candidate.IsDefaultPort);

    private async Task<Uri?> GetStoreWebsiteUriAsync(CancellationToken ct)
    {
        if (storeSettingsService == null)
        {
            return null;
        }

        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var websiteUrl = runtime?.Merchello?.Store?.WebsiteUrl;
        return !string.IsNullOrWhiteSpace(websiteUrl) &&
               Uri.TryCreate(websiteUrl.Trim(), UriKind.Absolute, out var websiteUri)
            ? websiteUri
            : null;
    }

    private async Task<string?> ResolveTrustedWebhookUrlAsync(string? webhookPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(webhookPath))
        {
            return null;
        }

        // Prefer configured store WebsiteUrl (handled authoritatively by PaymentService) over request host headers
        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
            if (!string.IsNullOrWhiteSpace(runtime.Merchello.Store.WebsiteUrl))
            {
                return null;
            }
        }

        var httpContext = httpContextAccessor.HttpContext;
        if (httpContext?.Request.Host.HasValue != true || string.IsNullOrWhiteSpace(httpContext.Request.Scheme))
        {
            return null;
        }

        var normalizedPath = webhookPath.StartsWith('/') ? webhookPath.TrimEnd('/') : $"/{webhookPath.TrimEnd('/')}";
        if (storeContext != null &&
            !storeContext.IsDefaultStore &&
            !string.IsNullOrWhiteSpace(storeContext.CurrentStoreKey) &&
            !string.Equals(storeContext.CurrentStoreKey.Trim(), "default", StringComparison.OrdinalIgnoreCase))
        {
            normalizedPath = $"{normalizedPath}/{Uri.EscapeDataString(storeContext.CurrentStoreKey.Trim())}";
        }

        return $"{httpContext.Request.Scheme}://{httpContext.Request.Host}{normalizedPath}";
    }

    /// <summary>
    /// Unstamped basket invoices carry no record of the payment method they were priced for: price the current
    /// basket for the submitted method and require the invoice fee/discount to match before paying it by id.
    /// </summary>
    private async Task<string?> ValidateUnstampedInvoicePricingAsync(
        Invoice invoice,
        Basket? currentBasket,
        string providerAlias,
        string? methodAlias,
        CancellationToken cancellationToken)
    {
        if (currentBasket == null || !CheckoutInvoicePricingParityHelper.IsUnstampedBasketInvoice(invoice, currentBasket))
        {
            return null;
        }

        var session = await checkoutSessionService.GetSessionAsync(currentBasket.Id, cancellationToken)
                      ?? new CheckoutSession
                      {
                          BasketId = currentBasket.Id,
                          BillingAddress = currentBasket.BillingAddress,
                          ShippingAddress = currentBasket.ShippingAddress
                      };
        await SyncSubmittedPaymentMethodAsync(currentBasket, session, providerAlias, methodAlias, cancellationToken);
        return CheckoutInvoicePricingParityHelper.ValidateUnstampedInvoicePricing(invoice, currentBasket);
    }

    private static CheckoutApiResult CreateTotalChangedResult(string message) =>
        CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
        {
            Success = false,
            Status = UnconfirmedPaymentResults.NotChargedStatus,
            ErrorMessage = message,
            ErrorMessageKey = QuoteTotalGuard.MessageKey
        });

    private async Task SyncSubmittedPaymentMethodAsync(
        Basket basket,
        CheckoutSession session,
        string? providerAlias,
        string? methodAlias,
        CancellationToken cancellationToken)
    {
        var normalizedProvider = string.IsNullOrWhiteSpace(providerAlias) ? null : providerAlias.Trim();
        var normalizedMethod = string.IsNullOrWhiteSpace(methodAlias) ? null : methodAlias.Trim();

        if (string.Equals(session.SelectedPaymentProviderAlias, normalizedProvider, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(session.SelectedPaymentMethodAlias, normalizedMethod, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        session.SelectedPaymentProviderAlias = normalizedProvider;
        session.SelectedPaymentMethodAlias = normalizedMethod;
        await checkoutSessionService.SaveSelectedPaymentMethodAsync(
            basket.Id,
            normalizedProvider,
            normalizedMethod,
            cancellationToken);

        var clearSelection = normalizedProvider == null && normalizedMethod == null;
        const int maxConcurrencyRetries = 3;
        var currentBasket = basket;
        for (var attempt = 0; attempt < maxConcurrencyRetries; attempt++)
        {
            if (attempt > 0)
            {
                var reloaded = await checkoutService.GetBasketByIdAsync(
                    new GetBasketByIdParameters { BasketId = basket.Id }, cancellationToken);
                if (reloaded == null)
                {
                    return;
                }
                currentBasket = reloaded;
                QuoteBuyer.UseIn(currentBasket, session);
            }

            var shippingOverride = currentBasket.Shipping > 0m || !guardService.BasketRequiresShipping(currentBasket)
                ? currentBasket.Shipping
                : (decimal?)null;
            var calcCountry = session.ShippingAddress.CountryCode ?? currentBasket.ShippingAddress.CountryCode;
            var calcRegion = session.ShippingAddress.CountyState?.RegionCode ?? currentBasket.ShippingAddress.CountyState?.RegionCode;

            await checkoutService.CalculateBasketAsync(new CalculateBasketParameters
            {
                Basket = currentBasket,
                CountryCode = calcCountry,
                RegionCode = calcRegion,
                ShippingAmountOverride = shippingOverride,
                SelectedPaymentProviderAlias = normalizedProvider,
                SelectedPaymentMethodAlias = normalizedMethod,
                ClearPaymentMethodSelection = clearSelection
            }, cancellationToken);

            if (checkoutDiscountService != null)
            {
                await checkoutDiscountService.RefreshPromotionalDiscountsAsync(
                    currentBasket,
                    calcCountry,
                    cancellationToken);

                await checkoutService.CalculateBasketAsync(new CalculateBasketParameters
                {
                    Basket = currentBasket,
                    CountryCode = calcCountry,
                    RegionCode = calcRegion,
                    ShippingAmountOverride = shippingOverride,
                    SelectedPaymentProviderAlias = normalizedProvider,
                    SelectedPaymentMethodAlias = normalizedMethod,
                    ClearPaymentMethodSelection = clearSelection
                }, cancellationToken);
            }

            currentBasket.DateUpdated = DateTime.UtcNow;
            try
            {
                await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = currentBasket }, cancellationToken);
                if (!ReferenceEquals(currentBasket, basket))
                {
                    basket.LineItems = currentBasket.LineItems;
                    basket.SubTotal = currentBasket.SubTotal;
                    basket.Discount = currentBasket.Discount;
                    basket.AdjustedSubTotal = currentBasket.AdjustedSubTotal;
                    basket.Tax = currentBasket.Tax;
                    basket.Shipping = currentBasket.Shipping;
                    basket.PaymentFee = currentBasket.PaymentFee;
                    basket.PaymentFeeTax = currentBasket.PaymentFeeTax;
                    basket.Total = currentBasket.Total;
                    basket.ConcurrencyStamp = currentBasket.ConcurrencyStamp;
                    basket.DateUpdated = currentBasket.DateUpdated;
                }
                break;
            }
            catch (Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException) when (attempt < maxConcurrencyRetries - 1)
            {
                logger.LogWarning(
                    "Basket {BasketId} was modified concurrently during SyncSubmittedPaymentMethodAsync (attempt {Attempt}). Reloading.",
                    basket.Id, attempt + 1);
            }
        }
    }

    /// <summary>
    /// Evaluates whether an invoice's total is fully covered by settled payments and/or authorized holds,
    /// including split-tender checkouts where a captured gift card is combined with an authorize-only primary payment.
    /// </summary>
    private async Task<(bool IsCovered, InvoicePaymentStatus Status)> IsInvoiceCoveredAfterPaymentAsync(
        Invoice invoice,
        decimal? latestChargeAmount,
        Payment? latestPayment,
        CancellationToken cancellationToken)
    {
        var postPaymentStatus = await paymentService.GetInvoicePaymentStatusAsync(invoice.Id, cancellationToken);
        if (postPaymentStatus == InvoicePaymentStatus.Paid ||
            UnconfirmedPaymentResults.IsPaidWithLaterRefund(postPaymentStatus, latestPayment))
        {
            return (true, postPaymentStatus);
        }

        if (postPaymentStatus is InvoicePaymentStatus.Refunded or InvoicePaymentStatus.PartiallyRefunded)
        {
            return (false, postPaymentStatus);
        }

        if (postPaymentStatus is InvoicePaymentStatus.Authorized or InvoicePaymentStatus.PartiallyPaid)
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

                var roundingTolerance = currencyService != null
                    ? PaymentService.GetProviderCurrencyRoundingTolerance(payments, invoice.CurrencyCode, currencyService)
                    : 0m;
                if (details.TotalAuthorized > 0m && details.TotalAuthorized + roundingTolerance >= details.BalanceDue)
                {
                    return (true, details.Status);
                }

                return (false, details.Status);
            }

            // Fallback for unit tests that mock GetInvoicePaymentStatusAsync without GetPaymentsForInvoiceAsync
            if (postPaymentStatus == InvoicePaymentStatus.Authorized &&
                (!latestChargeAmount.HasValue || (latestPayment != null && latestPayment.Amount >= latestChargeAmount.Value)))
            {
                return (true, postPaymentStatus);
            }
        }

        return (false, postPaymentStatus);
    }

    private async Task<PaymentReturnResultDto> ReconcileRedirectReturnWithProviderAsync(
        Guid invoiceId,
        string providerAlias,
        string? methodAlias,
        string providerSessionOrToken,
        string idempotencyPrefix,
        CancellationToken cancellationToken,
        bool isInvoiceInferred = false)
    {
        var invoiceLock = GetReturnInvoiceLock(invoiceId);
        await invoiceLock.WaitAsync(cancellationToken);
        try
        {
            var invoice = await invoiceService.GetInvoiceAsync(invoiceId, cancellationToken);
            if (invoice == null)
            {
                return new PaymentReturnResultDto
                {
                    Success = false,
                    Message = "Order not found.",
                    InvoiceId = invoiceId
                };
            }

            if (!await guardService.ValidateReturnOwnershipAsync(invoice, cancellationToken))
            {
                logger.LogWarning(
                    "HandleReturn ({Provider}): ownership check failed for invoice {InvoiceId}.",
                    providerAlias,
                    invoice.Id);
                return CreateUnknownVisitorReturn();
            }

            // Re-check inside lock in case a webhook recorded the payment before or during browser return
            var existingPayments = (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id, cancellationToken)).ToList();
            if (invoice.IsCancelled)
            {
                return await HandleCancelledInvoiceReturnAsync(
                    invoice,
                    existingPayments,
                    providerAlias,
                    methodAlias,
                    providerSessionOrToken,
                    cancellationToken);
            }

            // The shopper paid this order in another tab, and now comes back from a page that was still open
            if (guardService.ValidateInvoicePayable(invoice) != null &&
                !existingPayments.Any(p => p.TransactionId == providerSessionOrToken) &&
                await LookUpReturnedPaymentAsync(invoice, providerAlias, methodAlias, providerSessionOrToken, cancellationToken) is { } answer &&
                IsPaidAtGateway(answer) &&
                !existingPayments.Any(p => p.TransactionId == answer.TransactionId) &&
                await RecordReturnedPaymentAsync(invoice, providerAlias, methodAlias, answer) is { } secondPayment)
            {
                var paidInvoice = await invoiceService.GetInvoiceAsync(invoice.Id, CancellationToken.None) ?? invoice;
                return await CompleteRecordedPaymentReturnAsync(paidInvoice, secondPayment, isInvoiceLocked: true);
            }

            var existingPayment = existingPayments.FirstOrDefault(p =>
                p.PaymentSuccess &&
                string.Equals(p.PaymentProviderAlias, providerAlias, StringComparison.OrdinalIgnoreCase));

            if (existingPayment != null &&
                (await IsInvoiceCoveredAfterPaymentAsync(invoice, null, existingPayment, CancellationToken.None)).IsCovered)
            {
                var postExistingCt = CancellationToken.None;
                await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoice.Id, postExistingCt);
                guardService.SetConfirmationToken(invoice.Id);
                guardService.ClearBasketCookieAndSession(invoice.BasketId);
                var existingRedirectUrl = await ResolvePostPurchaseRedirectSafeAsync(
                    invoice.Id,
                    providerAlias,
                    null,
                    postExistingCt);

                return new PaymentReturnResultDto
                {
                    Success = true,
                    Message = "Payment completed successfully.",
                    InvoiceId = invoice.Id,
                    PaymentId = existingPayment.Id,
                    RedirectUrl = existingRedirectUrl,
                    HasPostPurchaseOffers = IsPostPurchaseRedirect(existingRedirectUrl)
                };
            }

            var payableError = guardService.ValidateInvoicePayable(invoice);
            if (payableError != null)
            {
                return new PaymentReturnResultDto
                {
                    Success = false,
                    Message = payableError,
                    InvoiceId = invoice.Id
                };
            }

            var paymentStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = existingPayments,
                InvoiceTotal = invoice.Total,
                CurrencyCode = invoice.CurrencyCode,
                StoreCurrencyCode = invoice.StoreCurrencyCode
            });
            // $0 trial subscriptions paid through Stripe's hosted page return a setup-mode session with nothing to charge
            var isZeroBalanceSetup = paymentStatus.BalanceDue <= 0m &&
                                     providerSessionOrToken.StartsWith("cs_", StringComparison.Ordinal) &&
                                     guardService.IsEligibleForZeroBalanceSubscriptionVaultCheckout(
                                         null,
                                         invoice,
                                         hasVaultedPaymentMethod: true,
                                         remainingBalanceDue: 0m);
            var chargeAmount = isZeroBalanceSetup
                ? 0m
                : paymentStatus.BalanceDue > 0m ? paymentStatus.BalanceDue : invoice.Total;

            var tokenHash = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes($"{idempotencyPrefix}:{invoice.Id:N}:{providerSessionOrToken}")))[..24].ToLowerInvariant();
            var boundedIdempotencyKey = $"return:{tokenHash}";

            Task<CrudResult<Payment>> ProcessReturnAsync(decimal amount) => paymentService.ProcessPaymentAsync(
                new ProcessPaymentRequest
                {
                    InvoiceId = invoice.Id,
                    ProviderAlias = providerAlias,
                    MethodAlias = methodAlias,
                    SessionId = providerSessionOrToken,
                    PaymentMethodToken = providerSessionOrToken,
                    Amount = amount,
                    CurrencyCode = invoice.CurrencyCode,
                    CustomerId = invoice.CustomerId,
                    CustomerEmail = invoice.BillingAddress?.Email,
                    CustomerName = invoice.BillingAddress?.Name,
                    Description = $"Payment for Invoice {invoice.InvoiceNumber}",
                    SavePaymentMethod = isZeroBalanceSetup,
                    SetAsDefaultMethod = isZeroBalanceSetup,
                    IdempotencyKey = boundedIdempotencyKey,
                    IsConfirmation = true
                },
                cancellationToken);

            var processResult = await ProcessReturnAsync(chargeAmount);

            // Payment Element charges are created net of the session's gift cards, which are only redeemed once the
            // shopper returns. Redeem them now and verify the charge against what is left.
            var redeemedGiftCards = new List<CheckoutGiftCardHelper.RedeemedGiftCardEntry>();
            if (!processResult.Success &&
                IsPaymentIntentToken(providerSessionOrToken) &&
                processResult.ResultObject?.PaymentResult?.ErrorCode == "amount_mismatch" &&
                !HasGiftCardPayment(existingPayments) &&
                await RedeemReturnSessionGiftCardsAsync(invoice, redeemedGiftCards, cancellationToken) is { Success: true, RemainingBalanceDue: > 0m } gcOutcome)
            {
                chargeAmount = gcOutcome.RemainingBalanceDue;
                try
                {
                    processResult = await ProcessReturnAsync(chargeAmount);
                }
                catch
                {
                    await CompensateReturnGiftCardsAsync(invoice.Id, redeemedGiftCards);
                    throw;
                }
            }

            if (processResult.Success && processResult.ResultObject != null)
            {
                if (processResult.ResultObject.InvoiceId != invoice.Id)
                {
                    logger.LogError(
                        "HandleReturn ({Provider}): payment {PaymentId} belongs to invoice {ActualInvoiceId}, not {ExpectedInvoiceId}.",
                        providerAlias,
                        processResult.ResultObject.Id,
                        processResult.ResultObject.InvoiceId,
                        invoice.Id);

                    return new PaymentReturnResultDto
                    {
                        Success = false,
                        Message = "Payment could not be verified for this order.",
                        InvoiceId = invoice.Id
                    };
                }

                if (processResult.ResultObject.PaymentResult is { Status: PaymentResultStatus.Pending } pendingResult)
                {
                    // TrueLayer appends this error when the shopper leaves its page before their bank confirms
                    if (providerAlias == Core.Constants.PaymentProviders.Aliases.TrueLayer &&
                        CurrentHttpContext.Request.Query["error"].FirstOrDefault() == "tl_hpp_abandoned" &&
                        pendingResult.ProviderData?.GetValueOrDefault("status")?.ToString() == "authorizing")
                    {
                        // They gave up on this payment, so let them check out again
                        if (invoiceService is ICheckoutInvoiceService checkoutInvoiceService)
                        {
                            await checkoutInvoiceService.AbandonPaymentAsync(invoice.Id, CancellationToken.None);
                        }

                        return new PaymentReturnResultDto
                        {
                            Success = false,
                            Message = "Payment was cancelled.",
                            InvoiceId = invoice.Id
                        };
                    }

                    return CreatePaymentProcessingReturn(invoice.Id);
                }

                var postReturnCt = CancellationToken.None;
                var (isCovered, postStatus) = await IsInvoiceCoveredAfterPaymentAsync(
                    invoice,
                    chargeAmount,
                    processResult.ResultObject,
                    postReturnCt);
                if (!isCovered)
                {
                    if (giftCardService != null)
                    {
                        await CheckoutGiftCardHelper.CompensateUnpaidInvoiceGiftCardPaymentsAsync(
                            giftCardService,
                            paymentService,
                            logger,
                            invoice.Id,
                            CancellationToken.None);
                    }

                    logger.LogWarning(
                        "HandleReturn ({Provider}): invoice {InvoiceId} is not fully paid after reconciliation (Status={Status}).",
                        providerAlias,
                        invoice.Id,
                        postStatus);

                    return new PaymentReturnResultDto
                    {
                        Success = false,
                        Message = "Payment did not cover the order total. Please contact support.",
                        InvoiceId = invoice.Id
                    };
                }

                var savedMethodId = isZeroBalanceSetup
                    ? await SaveReturnedStripeMethodAsync(
                        invoice,
                        processResult.ResultObject.PaymentResult?.VaultedMethodDetails,
                        postReturnCt)
                    : null;

                await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoice.Id, postReturnCt);
                guardService.SetConfirmationToken(invoice.Id);
                guardService.ClearBasketCookieAndSession(invoice.BasketId);
                var completedRedirectUrl = await ResolvePostPurchaseRedirectSafeAsync(
                    invoice.Id,
                    providerAlias,
                    savedMethodId,
                    postReturnCt);

                return new PaymentReturnResultDto
                {
                    Success = true,
                    Message = "Payment completed successfully.",
                    InvoiceId = invoice.Id,
                    PaymentId = processResult.ResultObject.Id,
                    RedirectUrl = completedRedirectUrl,
                    HasPostPurchaseOffers = IsPostPurchaseRedirect(completedRedirectUrl)
                };
            }

            var errorMessage = processResult.Messages
                .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message
                ?? "Payment was not completed.";
            var outcome = processResult.ResultObject?.PaymentResult;

            // No verdict from the provider: the shopper may well have paid, so never report a failure (which invites a
            // second payment) or release gift card holds the webhook still needs to settle the invoice.
            if (outcome is null || outcome.IsTransientFailure)
            {
                logger.LogWarning(
                    "HandleReturn ({Provider}): outcome for invoice {InvoiceId} could not be verified ({Error}). Awaiting webhook confirmation.",
                    providerAlias,
                    invoice.Id,
                    errorMessage);
                return await ResolveUnansweredReturnAsync(invoice, providerAlias);
            }

            await CompensateReturnGiftCardsAsync(invoice.Id, redeemedGiftCards);

            // The reference doesn't belong to this order, so it says nothing about the order's own payment
            if (outcome.ErrorCode is "invoice_mismatch" or "currency_mismatch" or "amount_mismatch" or "resource_missing" or "payment_not_found")
            {
                if (isInvoiceInferred)
                {
                    return CreateUnidentifiedTrueLayerReturn();
                }

                return new PaymentReturnResultDto
                {
                    Success = false,
                    Message = errorMessage,
                    InvoiceId = invoice.Id
                };
            }

            await RecordFailedReturnAsync(invoice.Id, providerAlias, outcome, providerSessionOrToken);

            if (outcome.Status != PaymentResultStatus.RequiresAction && giftCardService != null)
            {
                await CheckoutGiftCardHelper.CompensateUnpaidInvoiceGiftCardPaymentsAsync(
                    giftCardService,
                    paymentService,
                    logger,
                    invoice.Id,
                    CancellationToken.None);
            }

            return new PaymentReturnResultDto
            {
                Success = false,
                Message = errorMessage,
                InvoiceId = invoice.Id
            };
        }
        finally
        {
            invoiceLock.Release();
        }
    }

    /// <summary>
    /// Finishes a return for a payment that is already recorded: confirms the order once it is covered, or tells the
    /// shopper their money is safe when the order it was for no longer stands.
    /// </summary>
    private async Task<PaymentReturnResultDto> CompleteRecordedPaymentReturnAsync(
        Invoice invoice,
        Payment payment,
        bool isInvoiceLocked)
    {
        if (invoice.IsCancelled)
        {
            return CreateCancelledOrderReturn(invoice, payment.PaymentSuccess);
        }

        var postReturnCt = CancellationToken.None;
        var (isSettledPaid, _) = payment.PaymentSuccess
            ? await IsInvoiceCoveredAfterPaymentAsync(invoice, null, payment, postReturnCt)
            : (false, InvoicePaymentStatus.Unpaid);
        if (!isSettledPaid && payment.PaymentSuccess && IsPaymentIntentToken(payment.TransactionId))
        {
            isSettledPaid = await TryCoverRemainderWithSessionGiftCardsAsync(invoice, payment, isInvoiceLocked, postReturnCt);
        }

        if (!isSettledPaid && payment.PaymentSuccess && invoice.ExtendedData.ContainsKey(Core.Constants.ExtendedDataKeys.LatePaymentReceivedUtc))
        {
            return CreateCancelledOrderReturn(invoice, hasPaid: true);
        }

        string? redirectUrl = null;
        if (isSettledPaid)
        {
            await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoice.Id, postReturnCt);
            guardService.SetConfirmationToken(invoice.Id);
            guardService.ClearBasketCookieAndSession(invoice.BasketId);
            redirectUrl = await ResolvePostPurchaseRedirectSafeAsync(
                invoice.Id,
                payment.PaymentProviderAlias ?? string.Empty,
                null,
                postReturnCt);
        }

        return new PaymentReturnResultDto
        {
            Success = isSettledPaid,
            Message = isSettledPaid
                ? "Payment completed successfully."
                : (payment.PaymentSuccess
                    ? "Payment did not cover the order total. Please contact support."
                    : "Payment was not successful."),
            InvoiceId = invoice.Id,
            PaymentId = payment.Id,
            RedirectUrl = redirectUrl,
            HasPostPurchaseOffers = IsPostPurchaseRedirect(redirectUrl)
        };
    }

    /// <summary>
    /// The shopper is back from a payment page, but their order was cancelled in the meantime. Asks the gateway whether
    /// it took the money, and records it if so. The webhook does the same if it arrives first.
    /// </summary>
    private async Task<PaymentReturnResultDto> HandleCancelledInvoiceReturnAsync(
        Invoice invoice,
        IReadOnlyList<Payment> existingPayments,
        string providerAlias,
        string? methodAlias,
        string providerSessionOrToken,
        CancellationToken cancellationToken)
    {
        if (LatePaymentHandler.GetHeldGatewayMoney(existingPayments) > 0m)
        {
            return CreateCancelledOrderReturn(invoice, hasPaid: true);
        }

        var outcome = await LookUpReturnedPaymentAsync(invoice, providerAlias, methodAlias, providerSessionOrToken, cancellationToken);
        if (outcome.IsTransientFailure || outcome is { Success: true, Status: PaymentResultStatus.Pending })
        {
            return CreatePaymentProcessingReturn(invoice.Id);
        }

        if (!IsPaidAtGateway(outcome))
        {
            return CreateCancelledOrderReturn(invoice, hasPaid: false);
        }

        var recorded = await RecordReturnedPaymentAsync(invoice, providerAlias, methodAlias, outcome);
        if (recorded == null)
        {
            return CreatePaymentProcessingReturn(invoice.Id);
        }

        var current = await invoiceService.GetInvoiceAsync(invoice.Id, CancellationToken.None) ?? invoice;
        return await CompleteRecordedPaymentReturnAsync(current, recorded, isInvoiceLocked: true);
    }

    private static bool IsPaidAtGateway(PaymentResult answer) =>
        answer is { Success: true, Status: PaymentResultStatus.Completed or PaymentResultStatus.Authorized, Amount: > 0m } && !string.IsNullOrWhiteSpace(answer.TransactionId);

    /// <summary>
    /// Asks the gateway about the payment a shopper comes back from. No answer is an unclear one.
    /// </summary>
    private async Task<PaymentResult> LookUpReturnedPaymentAsync(
        Invoice invoice,
        string providerAlias,
        string? methodAlias,
        string providerSessionOrToken,
        CancellationToken cancellationToken)
    {
        try
        {
            var registeredProvider = await providerManager.GetProviderAsync(providerAlias, requireEnabled: true, cancellationToken);
            if (registeredProvider == null)
            {
                return PaymentResult.Failed("The payment provider is not available.");
            }

            await storeSettingsService.EnsureReadableAsync(cancellationToken);

            // For a session or payment reference these providers only look the payment up. None of them charges here.
            return await registeredProvider.Provider.ProcessPaymentAsync(
                new ProcessPaymentRequest
                {
                    InvoiceId = invoice.Id,
                    ProviderAlias = providerAlias,
                    MethodAlias = methodAlias,
                    SessionId = providerSessionOrToken,
                    PaymentMethodToken = providerSessionOrToken,
                    CurrencyCode = invoice.CurrencyCode
                },
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "HandleReturn ({Provider}): could not look up the payment for invoice {InvoiceId}.", providerAlias, invoice.Id);
            return PaymentResult.TransientFailure("The payment could not be looked up.");
        }
    }

    private async Task<Payment?> RecordReturnedPaymentAsync(Invoice invoice, string providerAlias, string? methodAlias, PaymentResult outcome)
    {
        var recorded = await paymentService.RecordPaymentAsync(
            new RecordPaymentParameters
            {
                InvoiceId = invoice.Id,
                ProviderAlias = providerAlias,
                MethodAlias = methodAlias,
                TransactionId = outcome.TransactionId!,
                Amount = outcome.Amount ?? 0m,
                CurrencyCode = invoice.CurrencyCode,
                Description = $"Payment for Invoice {invoice.InvoiceNumber}",
                SettlementCurrencyCode = outcome.SettlementCurrency,
                SettlementExchangeRate = outcome.SettlementExchangeRate,
                SettlementAmount = outcome.SettlementAmount,
                SettlementExchangeRateSource = outcome.SettlementAmount.HasValue ? providerAlias : null,
                RiskScore = outcome.RiskScore,
                RiskScoreSource = outcome.RiskScoreSource,
                Refunds = outcome.Refunds,
                CaptureStatus = outcome.Status == PaymentResultStatus.Authorized
                    ? PaymentCaptureStatus.Authorized
                    : PaymentCaptureStatus.Captured,
                AllowRecordOnExpiredInvoice = true
            },
            CancellationToken.None);
        if (!recorded.Success || recorded.ResultObject == null)
        {
            logger.LogCritical(
                "HandleReturn ({Provider}): payment {TransactionId} was taken for invoice {InvoiceId} but could not be recorded: {Error}",
                providerAlias,
                outcome.TransactionId,
                invoice.Id,
                recorded.Messages.FirstOrDefault()?.Message);
            return null;
        }

        return recorded.ResultObject;
    }

    /// <summary>
    /// Money for an order that no longer stands is reported as received, never as a failure that invites a second payment.
    /// </summary>
    private static PaymentReturnResultDto CreateCancelledOrderReturn(Invoice invoice, bool hasPaid) => hasPaid
        ? new PaymentReturnResultDto
        {
            Success = true,
            Message = "We received your payment, but your order changed while it was being confirmed. You don't need to pay again. We'll check it and contact you.",
            InvoiceId = invoice.Id
        }
        : new PaymentReturnResultDto
        {
            Success = false,
            Message = "This order was cancelled and no payment was taken.",
            InvoiceId = invoice.Id
        };

    /// <summary>
    /// The gateway's own payment reference on the return URL of a hosted page, for gateways that can be asked about it.
    /// </summary>
    private string? ResolveReturnedGatewayReference(string? providerAlias)
    {
        string[] parameterNames = providerAlias?.ToLowerInvariant() switch
        {
            Core.Constants.PaymentProviders.Aliases.NetsEasy => ["paymentid"],
            Core.Constants.PaymentProviders.Aliases.Klarna => ["order_id"],
            Core.Constants.PaymentProviders.Aliases.Kustom => ["kustomOrderId", "kustom_order_id"],
            _ => []
        };

        // Klarna and Kustom fill in a {placeholder}, which stays as is when there is no order yet
        return parameterNames
            .Select(name => CurrentHttpContext.Request.Query[name].FirstOrDefault()?.Trim())
            .FirstOrDefault(value => !string.IsNullOrEmpty(value) && !value.Contains('{'));
    }

    /// <summary>
    /// Stripe takes the money in the browser and only then calls the server. A mismatch found at that point can no
    /// longer stop the charge, so it must never stop the payment being recorded: Stripe is asked what it charged.
    /// </summary>
    private static bool IsConfirmedInBrowser(ProcessPaymentDto request) =>
        string.Equals(request.ProviderAlias, Core.Constants.PaymentProviders.Aliases.Stripe, StringComparison.OrdinalIgnoreCase) &&
        IsPaymentIntentToken(request.PaymentMethodToken);

    /// <summary>
    /// Sends the shopper to the return page, which asks the gateway about the payment and settles or explains it.
    /// </summary>
    private ProcessPaymentResultDto CreateReturnPageCheck(ProcessPaymentDto request) => new()
    {
        Success = true,
        InvoiceId = request.InvoiceId,
        TransactionId = request.PaymentMethodToken,
        Status = "pending",
        RedirectUrl = StoreRoutingHelper.BuildCheckoutUrl(
            httpContextAccessor.HttpContext,
            $"return?invoiceId={request.InvoiceId}&provider={Uri.EscapeDataString(request.ProviderAlias)}&payment_intent={Uri.EscapeDataString(request.PaymentMethodToken!)}")
    };

    /// <summary>
    /// A webhook can be faster than the page. The shopper then goes on as if the page had been first.
    /// </summary>
    private async Task<ProcessPaymentResultDto?> FindOwnRecordedPaymentAsync(Invoice invoice, string? idempotencyKey, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) ||
            paymentService is not PaymentService { Attempts: var attempts } ||
            await attempts.FindPaymentAsync(invoice.Id, idempotencyKey, reference: null, cancellationToken) is not { } payment)
        {
            return null;
        }

        var ownership = await guardService.ValidateInvoiceCheckoutOwnershipAsync(
            invoice,
            invoice.Id,
            "ProcessPayment",
            await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken),
            session: null,
            cancellationToken);
        return ownership.IsAuthorized
            ? new ProcessPaymentResultDto
            {
                Success = true,
                InvoiceId = payment.InvoiceId,
                TransactionId = payment.TransactionId,
                Status = "pending",
                RedirectUrl = StoreRoutingHelper.BuildCheckoutUrl(
                    httpContextAccessor.HttpContext,
                    $"return?invoiceId={payment.InvoiceId}&provider={Uri.EscapeDataString(payment.PaymentProviderAlias ?? string.Empty)}&transactionId={Uri.EscapeDataString(payment.TransactionId ?? string.Empty)}")
            }
            : null;
    }

    private static bool IsPaymentIntentToken(string? token) =>
        token?.StartsWith("pi_", StringComparison.Ordinal) == true;

    private static bool HasGiftCardPayment(IEnumerable<Payment> payments) =>
        payments.Any(p =>
            p.PaymentSuccess &&
            p.PaymentType == PaymentType.Payment &&
            string.Equals(p.PaymentProviderAlias, Core.Constants.PaymentProviders.Aliases.GiftCard, StringComparison.OrdinalIgnoreCase) &&
            !payments.Any(r => r.PaymentSuccess && r.ParentPaymentId == p.Id));

    private const string PaymentProcessingMessage = "Payment is being processed. Please wait for confirmation.";

    private const string PaidByLinkMessage = "Thank you. Your payment is being confirmed. You don't need to pay again.";

    /// <summary>How long ago an order can have been made for a page that still waits for the answer to its payment.</summary>
    private static readonly TimeSpan LostAnswerWindow = TimeSpan.FromHours(1);

    /// <summary>This browser may not see the order. Whether the payment went through is another matter.</summary>
    private static PaymentReturnResultDto CreateUnknownVisitorReturn(Guid? invoiceId = null) => new()
    {
        Success = false,
        Message = "Unable to verify payment ownership.",
        InvoiceId = invoiceId,
        IsUnknownVisitor = true
    };

    private static PaymentReturnResultDto CreatePaymentProcessingReturn(Guid invoiceId) => new()
    {
        Success = true,
        Message = PaymentProcessingMessage,
        InvoiceId = invoiceId
    };

    /// <summary>
    /// TrueLayer returns carry no order reference, so a shopper whose bank app opens a different browser cannot be
    /// matched to an order. The webhook still completes it, so never report a failure that invites a second payment.
    /// </summary>
    private PaymentReturnResultDto CreateUnidentifiedTrueLayerReturn() =>
        string.IsNullOrWhiteSpace(CurrentHttpContext.Request.Query["error"].FirstOrDefault())
            ? new PaymentReturnResultDto
            {
                Success = true,
                Message = "Your bank is confirming your payment. You don't need to pay again. We'll email your order confirmation as soon as it completes."
            }
            : new PaymentReturnResultDto
            {
                Success = false,
                Message = "Your bank payment was not completed."
            };

    /// <summary>
    /// The gateway said that the payment failed, so it no longer keeps the shopper waiting.
    /// </summary>
    private async Task RecordFailedReturnAsync(Guid invoiceId, string? providerAlias, PaymentResult outcome, string? reference)
    {
        if (outcome.Status is not (PaymentResultStatus.Failed or PaymentResultStatus.Cancelled) ||
            invoiceService is not ICheckoutInvoiceService checkoutInvoiceService)
        {
            return;
        }

        try
        {
            await checkoutInvoiceService.RecordFailedReturnAsync(
                invoiceId,
                providerAlias,
                string.IsNullOrWhiteSpace(outcome.TransactionId) ? reference : outcome.TransactionId,
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "HandleReturn: could not end the wait for a failed payment on invoice {InvoiceId}.", invoiceId);
        }
    }

    /// <summary>
    /// Answers a shopper who came back from a gateway that cannot say what happened. The payment counts as in flight,
    /// so the invoice is kept and no second payment is invited, unless the gateway already reported that it failed. Such a
    /// report is about a payment in the checkout, so it does not count for a payment link.
    /// </summary>
    private async Task<PaymentReturnResultDto> ResolveUnansweredReturnAsync(Invoice invoice, string? providerAlias, bool isPaidByLink = false)
    {
        var isInFlight = true;
        try
        {
            if (!isPaidByLink && invoiceService is ICheckoutInvoiceService checkoutInvoiceService)
            {
                isInFlight = await checkoutInvoiceService.ResolveReturnedPaymentAsync(invoice.Id, providerAlias, CancellationToken.None);
            }
            else
            {
                await paymentService.MarkInvoicePendingPaymentAsync(
                    invoice.Id,
                    providerAlias ?? string.Empty,
                    transactionId: null,
                    CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "HandleReturn: failed to persist pending async payment marker for invoice {InvoiceId}.",
                invoice.Id);
        }

        if (isInFlight)
        {
            return CreatePaymentProcessingReturn(invoice.Id);
        }

        if (giftCardService != null)
        {
            await CheckoutGiftCardHelper.CompensateUnpaidInvoiceGiftCardPaymentsAsync(
                giftCardService,
                paymentService,
                logger,
                invoice.Id,
                CancellationToken.None);
        }

        return new PaymentReturnResultDto
        {
            Success = false,
            Message = "Your payment was not completed. You can try again or choose another payment method.",
            InvoiceId = invoice.Id
        };
    }

    /// <summary>
    /// Redeems the gift cards applied to the invoice's checkout session. A failed redemption is compensated here;
    /// a successful one is tracked in <paramref name="redeemed"/> for the caller to compensate if payment fails.
    /// Returns null when there is nothing to redeem.
    /// </summary>
    private async Task<(bool Success, decimal RemainingBalanceDue, string? ErrorMessage)?> RedeemReturnSessionGiftCardsAsync(
        Invoice invoice,
        List<CheckoutGiftCardHelper.RedeemedGiftCardEntry> redeemed,
        CancellationToken cancellationToken)
    {
        if (giftCardService == null)
        {
            return null;
        }

        Guid? basketId = invoice.BasketId is { } invoiceBasketId && invoiceBasketId != Guid.Empty
            ? invoiceBasketId
            : (await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken))?.Id;
        var session = basketId.HasValue
            ? await checkoutSessionService.GetSessionAsync(basketId.Value, cancellationToken)
            : null;
        if (session is not { AppliedGiftCards.Count: > 0 })
        {
            return null;
        }

        var authenticatedCustomerId = await CheckoutGiftCardHelper.ResolveAuthenticatedCustomerIdAsync(
            memberManager,
            customerService,
            cancellationToken);
        var outcome = await CheckoutGiftCardHelper.RedeemSessionGiftCardsForInvoiceAsync(
            giftCardService,
            paymentService,
            invoice,
            session,
            redeemed,
            authenticatedCustomerId,
            cancellationToken);
        if (!outcome.Success)
        {
            await CompensateReturnGiftCardsAsync(invoice.Id, redeemed);
        }

        return outcome;
    }

    private async Task CompensateReturnGiftCardsAsync(
        Guid invoiceId,
        List<CheckoutGiftCardHelper.RedeemedGiftCardEntry> redeemed)
    {
        if (giftCardService == null || redeemed.Count == 0)
        {
            return;
        }

        await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
            giftCardService,
            paymentService,
            logger,
            invoiceId,
            redeemed,
            CancellationToken.None);
        redeemed.Clear();
    }

    /// <summary>
    /// Settles the gift card share of a split-tender order whose bank or card share was already recorded by webhook.
    /// </summary>
    private async Task<bool> TryCoverRemainderWithSessionGiftCardsAsync(
        Invoice invoice,
        Payment recordedPayment,
        bool isInvoiceLocked,
        CancellationToken cancellationToken)
    {
        var invoiceLock = isInvoiceLocked ? null : GetReturnInvoiceLock(invoice.Id);
        if (invoiceLock != null)
        {
            await invoiceLock.WaitAsync(cancellationToken);
        }

        try
        {
            var payments = (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id, cancellationToken)).ToList();
            if (!HasGiftCardPayment(payments) && guardService.ValidateInvoicePayable(invoice) == null)
            {
                await RedeemReturnSessionGiftCardsAsync(invoice, [], cancellationToken);
            }

            return (await IsInvoiceCoveredAfterPaymentAsync(invoice, null, recordedPayment, cancellationToken)).IsCovered;
        }
        finally
        {
            invoiceLock?.Release();
        }
    }

    /// <summary>
    /// Exchanges the approved PayPal set-up for a token. It is saved in the account only when the account shows the order;
    /// otherwise only the subscription of this order gets it. PayPal refuses a set-up that was made for another owner.
    /// </summary>
    private async Task<(VaultConfirmResult? Method, Guid? SavedMethodId, string? Error)> ConfirmPayPalSetupAsync(
        Invoice invoice,
        string setupTokenId,
        CancellationToken cancellationToken)
    {
        const string providerAlias = Core.Constants.PaymentProviders.Aliases.PayPal;
        var isForOrder = string.Equals(CurrentHttpContext.Request.Query["keptFor"].FirstOrDefault(), "order", StringComparison.OrdinalIgnoreCase);
        if (!isForOrder && (orderVisibilityService == null || !await orderVisibilityService.IsHiddenAsync(invoice, cancellationToken)))
        {
            var saved = await savedPaymentMethodService.ConfirmSetupAsync(
                new ConfirmVaultSetupParameters
                {
                    CustomerId = invoice.CustomerId,
                    ProviderAlias = providerAlias,
                    SetupSessionId = setupTokenId,
                    SetAsDefault = true,
                    IpAddress = CurrentHttpContext.Connection.RemoteIpAddress?.ToString()
                },
                cancellationToken);
            return saved is { Success: true, ResultObject: { } method }
                ? (new VaultConfirmResult
                {
                    Success = true,
                    ProviderMethodId = method.ProviderMethodId,
                    ProviderCustomerId = method.ProviderCustomerId,
                    MethodType = method.MethodType,
                    DisplayLabel = method.DisplayLabel
                }, method.Id, null)
                : (null, null, saved.Messages.FirstOrDefault()?.Message);
        }

        var provider = await providerManager.GetProviderAsync(providerAlias, requireEnabled: true, cancellationToken);
        if (provider is not { Metadata.SupportsVaultedPayments: true, Setting.IsVaultingEnabled: true })
        {
            return (null, null, null);
        }

        var confirmed = await provider.Provider.ConfirmVaultSetupAsync(
            new VaultConfirmRequest
            {
                CustomerId = isForOrder ? invoice.Id : invoice.CustomerId,
                SetupSessionId = setupTokenId
            },
            cancellationToken);
        return confirmed is { Success: true } && !string.IsNullOrWhiteSpace(confirmed.ProviderMethodId)
            ? (new VaultConfirmResult
            {
                Success = true,
                ProviderMethodId = confirmed.ProviderMethodId,
                ProviderCustomerId = confirmed.ProviderCustomerId,
                MethodType = confirmed.MethodType,
                DisplayLabel = confirmed.DisplayLabel,
                IsForOrderOnly = true
            }, null, null)
            : (null, null, confirmed?.ErrorMessage);
    }

    private async Task<Guid?> SaveReturnedStripeMethodAsync(
        Invoice invoice,
        VaultConfirmResult? vaultedMethod,
        CancellationToken cancellationToken)
    {
        if (vaultedMethod is not { Success: true, IsForOrderOnly: false } || string.IsNullOrWhiteSpace(vaultedMethod.ProviderMethodId))
        {
            return null;
        }

        // Never put a card in an account that only matches the order by an unconfirmed address.
        if (orderVisibilityService != null && await orderVisibilityService.IsHiddenAsync(invoice, cancellationToken))
        {
            return null;
        }

        var saveResult = await savedPaymentMethodService.SaveFromCheckoutAsync(
            new SavePaymentMethodFromCheckoutParameters
            {
                CustomerId = invoice.CustomerId,
                ProviderAlias = Core.Constants.PaymentProviders.Aliases.Stripe,
                ProviderMethodId = vaultedMethod.ProviderMethodId,
                ProviderCustomerId = vaultedMethod.ProviderCustomerId,
                MethodType = vaultedMethod.MethodType,
                CardBrand = vaultedMethod.CardBrand,
                Last4 = vaultedMethod.Last4,
                ExpiryMonth = vaultedMethod.ExpiryMonth,
                ExpiryYear = vaultedMethod.ExpiryYear,
                BillingName = invoice.BillingAddress?.Name,
                BillingEmail = invoice.BillingAddress?.Email,
                SetAsDefault = true,
                IpAddress = CurrentHttpContext.Connection.RemoteIpAddress?.ToString(),
                ExtendedData = vaultedMethod.ExtendedData
            },
            cancellationToken);
        if (!saveResult.Success || saveResult.ResultObject is not { } savedMethod)
        {
            return null;
        }

        if (subscriptionService != null)
        {
            await subscriptionService.LinkSavedPaymentMethodForInvoiceAsync(
                invoice.Id,
                savedMethod.Id,
                vaultedMethod.ProviderCustomerId,
                cancellationToken);
        }

        return savedMethod.Id;
    }

    private async Task<string> ResolvePostPurchaseRedirectSafeAsync(
        Guid invoiceId,
        string providerAlias,
        Guid? savedPaymentMethodId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await guardService.ResolvePostPurchaseRedirectAsync(
                invoiceId,
                providerAlias,
                savedPaymentMethodId,
                cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to resolve post-purchase redirect for invoice {InvoiceId}. Falling back to confirmation page.",
                invoiceId);
            return StoreRoutingHelper.BuildCheckoutUrl(httpContextAccessor.HttpContext, $"confirmation/{invoiceId}");
        }
    }

}


