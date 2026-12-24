using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Subscriptions.Extensions;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;
using Merchello.Routing;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Media;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;

namespace Merchello.Services;

/// <summary>
/// Shared security, ownership, storefront method authorization, and post-payment helpers
/// for checkout payment orchestration services.
/// </summary>
public class CheckoutPaymentGuardService(
    IPaymentService paymentService,
    ICheckoutService checkoutService,
    ICheckoutSessionService checkoutSessionService,
    ICustomerService customerService,
    IPostPurchaseUpsellService postPurchaseUpsellService,
    IMediaService mediaService,
    MediaUrlGeneratorCollection mediaUrlGenerators,
    IMemberManager memberManager,
    IHttpContextAccessor httpContextAccessor,
    ILogger<CheckoutPaymentGuardService> logger,
    IDataProtectionProvider? dataProtectionProvider = null,
    ICurrencyService? currencyService = null,
    IOptions<MerchelloSettings>? merchelloSettings = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IStoreContext? storeContext = null,
    IMediaUrlResolver? mediaUrlResolver = null,
    IProductService? productService = null) : ICheckoutPaymentGuardService
{
    private static readonly TimeSpan ReturnProofLifetime = TimeSpan.FromHours(2);
    private const int MaxReturnProofEntries = 4096;
    private static readonly ConcurrentDictionary<string, ReturnProofEntry> ReturnProofHashes = new(StringComparer.Ordinal);

    private HttpContext CurrentHttpContext =>
        httpContextAccessor.HttpContext ?? throw new InvalidOperationException("No active HTTP context.");

    private readonly record struct ReturnProofEntry(byte[] ClientSecretHash, DateTimeOffset ExpiresAtUtc);

    /// <inheritdoc />
    public (PaymentMethodDefinition? Method, string? ErrorMessage) ResolveAuthorizedStorefrontMethod(
        RegisteredPaymentProvider provider,
        string? requestedMethodAlias,
        bool requireExpress = false,
        bool requireDirectForm = false)
    {
        var availableMethods = provider.Provider.GetAvailablePaymentMethods();
        if (availableMethods == null || availableMethods.Count == 0)
        {
            return (null, $"Payment provider '{provider.Metadata.Alias}' has no available payment methods.");
        }

        PaymentMethodDefinition? methodDef;

        if (!string.IsNullOrWhiteSpace(requestedMethodAlias))
        {
            methodDef = availableMethods.FirstOrDefault(m =>
                string.Equals(m.Alias, requestedMethodAlias, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            // When methodAlias is omitted, only resolve an enabled storefront method (never a hidden/backoffice method)
            var enabledCheckoutMethods = availableMethods
                .Where(m => IsMethodEnabledForStorefront(provider, m, requireExpress, requireDirectForm))
                .ToList();

            methodDef = enabledCheckoutMethods.FirstOrDefault(m =>
                    string.Equals(m.Alias, provider.Metadata.Alias, StringComparison.OrdinalIgnoreCase))
                ?? (enabledCheckoutMethods.Count == 1 ? enabledCheckoutMethods[0] : null);
        }

        if (methodDef == null)
        {
            return (null, $"Payment method '{requestedMethodAlias ?? provider.Metadata.Alias}' is not available for provider '{provider.Metadata.Alias}'.");
        }

        // Defense in depth: internal-only providers ("manual", "zero", "giftcard") cannot be submitted directly
        // via raw storefront payment endpoints even if a setting flag is manually flipped.
        if (string.Equals(provider.Metadata.Alias, Constants.PaymentProviders.Aliases.Manual, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(methodDef.Alias, Constants.PaymentProviders.Aliases.Manual, StringComparison.OrdinalIgnoreCase) &&
            methodDef.IntegrationType == PaymentIntegrationType.DirectForm)
        {
            return (null, "Manual offline payments cannot be submitted from storefront checkout.");
        }

        if (string.Equals(provider.Metadata.Alias, Constants.PaymentProviders.Aliases.Zero, StringComparison.OrdinalIgnoreCase))
        {
            return (null, "Zero-value orders must be completed via the zero-total checkout flow.");
        }

        if (string.Equals(provider.Metadata.Alias, Constants.PaymentProviders.Aliases.GiftCard, StringComparison.OrdinalIgnoreCase))
        {
            return (null, "Gift cards must be applied via the gift card checkout endpoint.");
        }

        if (!IsMethodEnabledForStorefront(provider, methodDef, requireExpress, requireDirectForm))
        {
            return (null, $"Payment method '{methodDef.DisplayName}' is not enabled for checkout.");
        }

        return (methodDef, null);
    }

    private static bool IsMethodEnabledForStorefront(
        RegisteredPaymentProvider provider,
        PaymentMethodDefinition methodDef,
        bool requireExpress,
        bool requireDirectForm)
    {
        var methodSetting = provider.Setting?.MethodSettings?.FirstOrDefault(ms =>
            string.Equals(ms.MethodAlias, methodDef.Alias, StringComparison.OrdinalIgnoreCase));

        if (methodSetting != null && !methodSetting.IsEnabled)
        {
            return false;
        }

        var showInCheckout = methodSetting?.ShowInCheckout ?? methodDef.ShowInCheckoutByDefault;
        if (!showInCheckout)
        {
            return false;
        }

        if (requireExpress && !methodDef.IsExpressCheckout)
        {
            return false;
        }

        if (requireDirectForm && methodDef.IntegrationType != PaymentIntegrationType.DirectForm)
        {
            return false;
        }

        return true;
    }

    /// <inheritdoc />
    public async Task<string?> ValidateSubscriptionProviderForProductsAsync(
        RegisteredPaymentProvider provider,
        Basket? basket,
        Invoice? invoice,
        CancellationToken cancellationToken = default)
    {
        if (!((ICheckoutPaymentGuardService)this).ProviderSupportsSubscriptions(provider))
        {
            return "The selected payment method does not support recurring subscriptions. Please choose a supported payment method.";
        }

        // Braintree cannot dynamically create billing plans via API; every subscription product must have Braintree:PlanId configured
        if (!string.Equals(provider.Metadata.Alias, Constants.PaymentProviders.Aliases.Braintree, StringComparison.OrdinalIgnoreCase) ||
            productService == null)
        {
            return null;
        }

        var productIds = new HashSet<Guid>();
        if (basket?.LineItems != null)
        {
            foreach (var li in basket.LineItems)
            {
                if (li.ProductId.HasValue && IsSubscriptionLineItem(li) && !HasLineLevelBraintreePlanId(li))
                {
                    productIds.Add(li.ProductId.Value);
                }
            }
        }

        if (invoice?.Orders != null)
        {
            foreach (var li in invoice.Orders.SelectMany(o => o.LineItems ?? []))
            {
                if (li.ProductId.HasValue && IsSubscriptionLineItem(li) && !HasLineLevelBraintreePlanId(li))
                {
                    productIds.Add(li.ProductId.Value);
                }
            }
        }

        foreach (var productId in productIds)
        {
            var product = await productService.GetProduct(
                new GetProductParameters { ProductId = productId, IncludeProductRoot = true },
                cancellationToken);
            var ext = product?.ProductRoot?.ExtendedData;
            var hasPlanId = ext != null &&
                ext.TryGetValue(Constants.ExtendedDataKeys.BraintreePlanId, out var rawPlanId) &&
                !string.IsNullOrWhiteSpace(rawPlanId.UnwrapJsonElement()?.ToString());
            if (!hasPlanId)
            {
                return "One or more subscription products are not configured for Braintree recurring billing. Please choose another payment method.";
            }
        }

        return null;
    }

    private static bool HasLineLevelBraintreePlanId(LineItem lineItem) =>
        lineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.SubscriptionBraintreePlanId, out var rawPlanId) &&
        !string.IsNullOrWhiteSpace(rawPlanId.UnwrapJsonElement()?.ToString());

    /// <inheritdoc />
    public bool IsZeroUpfrontTrialLineItem(LineItem lineItem) =>
        lineItem.IsZeroUpfrontTrialLine();

    /// <inheritdoc />
    public string? ValidateInvoicePayable(Invoice invoice)
    {
        if (invoice.IsCancelled)
        {
            return "This invoice has been cancelled and cannot be paid.";
        }

        var statusDetails = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = invoice.Payments ?? [],
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode
        });

        if (statusDetails.Status == InvoicePaymentStatus.Refunded)
        {
            return "This invoice has been refunded and cannot accept new payments.";
        }

        if (statusDetails.Status == InvoicePaymentStatus.ChargedBack)
        {
            return "This invoice has been charged back and cannot accept new payments.";
        }

        if (PaymentService.WasPaidInFull(statusDetails, invoice.Total) ||
            statusDetails.Status == InvoicePaymentStatus.Paid &&
            (invoice.Total > 0m || (invoice.Payments?.Any(p => p.PaymentSuccess) == true)))
        {
            return "This invoice has already been paid.";
        }

        if (statusDetails.TotalAuthorized > 0m &&
            invoice.Total > 0m &&
            statusDetails.TotalAuthorized >= statusDetails.BalanceDue)
        {
            return "This invoice already has an authorized payment awaiting capture.";
        }

        return null;
    }

    /// <inheritdoc />
    public string? ValidateInvoicePaymentMethodParity(
        Invoice invoice,
        string providerAlias,
        string? methodAlias)
    {
        if (invoice.ExtendedData == null || invoice.ExtendedData.Count == 0)
        {
            return null;
        }

        var recordedProvider = invoice.ExtendedData.TryGetValue(
            Core.Constants.ExtendedDataKeys.CheckoutPaymentProviderAlias, out var rawProvider)
            ? rawProvider.UnwrapJsonElement()?.ToString()?.Trim()
            : null;

        var recordedMethod = invoice.ExtendedData.TryGetValue(
            Core.Constants.ExtendedDataKeys.CheckoutPaymentMethodAlias, out var rawMethod)
            ? rawMethod.UnwrapJsonElement()?.ToString()?.Trim()
            : null;

        var submittedProvider = providerAlias?.Trim();
        var submittedMethod = methodAlias?.Trim();

        if (!string.IsNullOrWhiteSpace(recordedProvider) &&
            !string.Equals(recordedProvider, submittedProvider, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning(
                "Payment method swap blocked on invoice {InvoiceId}: invoice was priced for provider '{RecordedProvider}' (method '{RecordedMethod}') but payment was submitted for provider '{SubmittedProvider}' (method '{SubmittedMethod}').",
                invoice.Id,
                recordedProvider,
                recordedMethod ?? "(none)",
                submittedProvider ?? "(none)",
                submittedMethod ?? "(none)");
            return "This invoice was priced for a different payment method. Please re-submit your payment selection.";
        }

        if (!string.IsNullOrWhiteSpace(recordedMethod) &&
            !string.IsNullOrWhiteSpace(submittedMethod) &&
            !string.Equals(recordedMethod, submittedMethod, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning(
                "Payment method swap blocked on invoice {InvoiceId}: invoice was priced for method '{RecordedMethod}' (provider '{RecordedProvider}') but payment was submitted for method '{SubmittedMethod}' (provider '{SubmittedProvider}').",
                invoice.Id,
                recordedMethod,
                recordedProvider ?? "(none)",
                submittedMethod,
                submittedProvider ?? "(none)");
            return "This invoice was priced for a different payment method. Please re-submit your payment selection.";
        }

        return null;
    }

    /// <inheritdoc />
    public bool IsInvoiceInActiveStore(Invoice invoice)
    {
        if (storeContext == null || storeContext.IsAllStoresScope)
        {
            return true;
        }

        var activeStoreId = storeContext.GetStampStoreId();
        return activeStoreId == null
            ? !invoice.StoreId.HasValue
            : invoice.StoreId == activeStoreId;
    }

    /// <inheritdoc />
    public async Task<(bool IsAuthorized, string ErrorMessage)> ValidateInvoiceCheckoutOwnershipAsync(
        Invoice invoice,
        Guid invoiceId,
        string operationName,
        Basket? currentBasket,
        CheckoutSession? session,
        CancellationToken cancellationToken = default,
        Guid? requiredCustomerId = null)
    {
        if (!IsInvoiceInActiveStore(invoice))
        {
            logger.LogWarning(
                "{Operation}: cross-store invoice access blocked for invoice {InvoiceId} (InvoiceStoreId={InvoiceStoreId}, ActiveStoreId={ActiveStoreId}).",
                operationName,
                invoiceId,
                invoice.StoreId,
                storeContext?.CurrentStoreId);
            return (false, "You do not have permission to pay this invoice.");
        }

        if (currentBasket == null)
        {
            logger.LogWarning(
                "{Operation}: invoice access denied for invoice {InvoiceId} because there is no active checkout basket.",
                operationName,
                invoiceId);
            return (false, "No active checkout session.");
        }

        session ??= await checkoutSessionService.GetSessionAsync(currentBasket.Id, cancellationToken);

        var hasSessionInvoiceMatch = session.InvoiceId.HasValue && session.InvoiceId.Value == invoiceId;
        var hasBasketInvoiceMatch = invoice.BasketId.HasValue && invoice.BasketId.Value == currentBasket.Id;

        Guid? resolvedCustomerId = requiredCustomerId;
        if (!resolvedCustomerId.HasValue)
        {
            var member = await memberManager.GetCurrentMemberAsync();
            if (member != null)
            {
                var customer = await customerService.GetByMemberKeyAsync(member.Key, cancellationToken);
                resolvedCustomerId = customer?.Id;
            }
        }

        var hasCustomerOwnership = resolvedCustomerId.HasValue && invoice.CustomerId == resolvedCustomerId.Value;
        if (hasSessionInvoiceMatch || hasBasketInvoiceMatch || hasCustomerOwnership)
        {
            return (true, string.Empty);
        }

        logger.LogWarning(
            "{Operation}: invoice ownership validation failed. Invoice {InvoiceId}, InvoiceBasketId {InvoiceBasketId}, SessionInvoiceId {SessionInvoiceId}, CurrentBasketId {CurrentBasketId}, InvoiceCustomerId {InvoiceCustomerId}, RequestCustomerId {RequestCustomerId}",
            operationName,
            invoiceId,
            invoice.BasketId,
            session.InvoiceId,
            currentBasket.Id,
            invoice.CustomerId,
            resolvedCustomerId);

        return (false, "You do not have permission to pay this invoice.");
    }

    /// <inheritdoc />
    public void RecordPaymentSessionReturnProof(
        Guid invoiceId,
        string? transactionOrSessionId,
        string? clientSecret)
    {
        if (invoiceId == Guid.Empty ||
            string.IsNullOrWhiteSpace(transactionOrSessionId) ||
            string.IsNullOrWhiteSpace(clientSecret))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (ReturnProofHashes.Count >= MaxReturnProofEntries)
        {
            SweepExpiredReturnProofs(now);
        }

        var key = BuildReturnProofKey(invoiceId, transactionOrSessionId.Trim());
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(clientSecret.Trim()));
        ReturnProofHashes[key] = new ReturnProofEntry(hash, now.Add(ReturnProofLifetime));
    }

    /// <inheritdoc />
    public async Task<bool> ValidateReturnOwnershipAsync(
        Invoice invoice,
        CancellationToken cancellationToken = default)
    {
        if (!IsInvoiceInActiveStore(invoice))
        {
            logger.LogWarning(
                "HandleReturn: cross-store invoice access blocked for invoice {InvoiceId} (InvoiceStoreId={InvoiceStoreId}, ActiveStoreId={ActiveStoreId}).",
                invoice.Id,
                invoice.StoreId,
                storeContext?.CurrentStoreId);
            return false;
        }

        var currentBasket = await checkoutService.GetBasket(
            new GetBasketParameters(), cancellationToken);

        if (currentBasket != null)
        {
            if (invoice.BasketId.HasValue && invoice.BasketId.Value == currentBasket.Id)
            {
                return true;
            }

            var session = await checkoutSessionService.GetSessionAsync(
                currentBasket.Id, cancellationToken);
            if (session?.InvoiceId == invoice.Id)
            {
                return true;
            }
        }

        var httpContext = httpContextAccessor.HttpContext;
        var basketCookiePresent = false;

        if (httpContext != null)
        {
            // 1. Existing Data-Protection-signed ConfirmationToken cookie (e.g. return page reload/retry)
            if (dataProtectionProvider != null)
            {
                var confirmationCookieName = StorefrontCookieHelper.ResolveCookieName(Constants.Cookies.ConfirmationToken, storeContext);
                var existingToken = httpContext.Request.Cookies[confirmationCookieName];
                if (ConfirmationTokenHelper.TryValidateToken(dataProtectionProvider, existingToken, invoice.Id))
                {
                    return true;
                }
            }

            // 2. Settled-basket cookie + CheckoutSession fallback:
            //    When a webhook settles payment and deletes the Basket row before /checkout/return arrives,
            //    GetBasket() returns null even though the buyer's browser still holds MerchBasketId and/or HttpContext.Session.
            var hasHttpSession = httpContext.Features.Get<ISessionFeature>()?.Session != null;
            var basketCookieName = StorefrontCookieHelper.ResolveCookieName(Constants.Cookies.BasketId, storeContext);
            var cookieBasketRaw = httpContext.Request.Cookies[basketCookieName];
            Guid? parsedCookieBasketId = Guid.TryParse(cookieBasketRaw, out var parsedId) && parsedId != Guid.Empty
                ? parsedId
                : null;
            basketCookiePresent = parsedCookieBasketId.HasValue;

            if (parsedCookieBasketId.HasValue)
            {
                var cookieSession = await checkoutSessionService.GetSessionAsync(
                    parsedCookieBasketId.Value, cancellationToken);
                if (cookieSession?.InvoiceId == invoice.Id)
                {
                    return true;
                }

                // Match the settled basket cookie to invoice.BasketId unless the checkout session explicitly belongs to a different invoice
                if (invoice.BasketId.HasValue &&
                    invoice.BasketId.Value == parsedCookieBasketId.Value &&
                    (cookieSession?.InvoiceId is null || cookieSession.InvoiceId == invoice.Id))
                {
                    return true;
                }
            }

            // 3. Server-side HttpContext.Session keyed by invoice.BasketId (ONLY when real HTTP Session middleware is active,
            //    never via stateless IProtocolSessionStore which is not bound to a browser session cookie).
            if (hasHttpSession &&
                invoice.BasketId.HasValue &&
                invoice.BasketId.Value != Guid.Empty &&
                invoice.BasketId != parsedCookieBasketId)
            {
                var invoiceBasketSession = await checkoutSessionService.GetSessionAsync(
                    invoice.BasketId.Value, cancellationToken);
                if (invoiceBasketSession?.InvoiceId == invoice.Id)
                {
                    return true;
                }
            }
        }

        var member = await memberManager.GetCurrentMemberAsync();
        if (member != null)
        {
            var customer = await customerService.GetByMemberKeyAsync(
                member.Key, cancellationToken);
            if (customer != null && invoice.CustomerId == customer.Id)
            {
                return true;
            }
        }

        // 4. Cryptographic Stripe redirect return proof fallback (payment_intent + payment_intent_client_secret)
        //    when cookies/session are absent after a cross-site redirect AND the invoice has a recorded matching Payment.TransactionId.
        if (httpContext != null && await TryValidateStripeReturnProofAsync(httpContext, invoice, cancellationToken))
        {
            return true;
        }

        logger.LogWarning(
            "HandleReturn: ownership validation failed for invoice {InvoiceId}. "
            + "BasketAvailable={BasketAvailable}, BasketCookiePresent={BasketCookiePresent}, Authenticated={Authenticated}",
            invoice.Id,
            currentBasket != null,
            basketCookiePresent,
            member != null);

        return false;
    }

    private async Task<bool> TryValidateStripeReturnProofAsync(
        HttpContext httpContext,
        Invoice invoice,
        CancellationToken cancellationToken)
    {
        var paymentIntentId = httpContext.Request.Query["payment_intent"].FirstOrDefault()?.Trim();
        var clientSecret = httpContext.Request.Query["payment_intent_client_secret"].FirstOrDefault()?.Trim();

        if (string.IsNullOrWhiteSpace(paymentIntentId) || string.IsNullOrWhiteSpace(clientSecret))
        {
            paymentIntentId = httpContext.Request.Query["setup_intent"].FirstOrDefault()?.Trim();
            clientSecret = httpContext.Request.Query["setup_intent_client_secret"].FirstOrDefault()?.Trim();
        }

        if (string.IsNullOrWhiteSpace(paymentIntentId) ||
            string.IsNullOrWhiteSpace(clientSecret) ||
            !clientSecret.StartsWith($"{paymentIntentId}_secret_", StringComparison.Ordinal))
        {
            return false;
        }

        var key = BuildReturnProofKey(invoice.Id, paymentIntentId);
        if (!ReturnProofHashes.TryGetValue(key, out var entry))
        {
            return false;
        }

        if (entry.ExpiresAtUtc < DateTimeOffset.UtcNow)
        {
            ReturnProofHashes.TryRemove(key, out _);
            return false;
        }

        var candidateHash = SHA256.HashData(Encoding.UTF8.GetBytes(clientSecret));
        if (!CryptographicOperations.FixedTimeEquals(candidateHash, entry.ClientSecretHash))
        {
            return false;
        }

        var payments = await paymentService.GetPaymentsForInvoiceAsync(invoice.Id, cancellationToken);
        return payments.Any(p =>
            string.Equals(p.TransactionId, paymentIntentId, StringComparison.Ordinal));
    }

    private static string BuildReturnProofKey(Guid invoiceId, string transactionOrSessionId)
        => $"{invoiceId:N}:{transactionOrSessionId}";

    private static void SweepExpiredReturnProofs(DateTimeOffset now)
    {
        foreach (var kvp in ReturnProofHashes)
        {
            if (kvp.Value.ExpiresAtUtc < now)
            {
                ReturnProofHashes.TryRemove(kvp.Key, out _);
            }
        }

        if (ReturnProofHashes.Count >= MaxReturnProofEntries)
        {
            foreach (var key in ReturnProofHashes
                         .OrderBy(kvp => kvp.Value.ExpiresAtUtc)
                         .Take(MaxReturnProofEntries / 4)
                         .Select(kvp => kvp.Key)
                         .ToList())
            {
                ReturnProofHashes.TryRemove(key, out _);
            }
        }
    }

    /// <inheritdoc />
    public async Task<bool> IsAuthenticatedCustomerAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return memberManager.IsLoggedIn() || await memberManager.GetCurrentMemberAsync() != null;
    }

    /// <inheritdoc />
    public (bool IsValid, string? ErrorMessage) ValidateCheckoutSession(CheckoutSession session)
    {
        var cachedCheckout = storeSettingsService?.GetCachedOrReadRuntimeSettings().Checkout;
        return ValidateCheckoutSessionCore(
            session,
            cachedCheckout?.BillingPhoneRequired ?? false,
            cachedCheckout?.CompanyFieldMode ?? CheckoutFieldRequirement.Optional);
    }

    /// <inheritdoc />
    public async Task<(bool IsValid, string? ErrorMessage)> ValidateCheckoutSessionAsync(
        CheckoutSession session,
        CancellationToken cancellationToken = default)
    {
        var runtimeCheckout = storeSettingsService != null
            ? (await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)).Checkout
            : null;
        return ValidateCheckoutSessionCore(
            session,
            runtimeCheckout?.BillingPhoneRequired ?? false,
            runtimeCheckout?.CompanyFieldMode ?? CheckoutFieldRequirement.Optional);
    }

    private static (bool IsValid, string? ErrorMessage) ValidateCheckoutSessionCore(
        CheckoutSession session,
        bool billingPhoneRequired,
        CheckoutFieldRequirement companyFieldMode)
    {
        if (string.IsNullOrWhiteSpace(session.BillingAddress.Email))
            return (false, "Email is required. Please complete the checkout information step first.");

        if (string.IsNullOrWhiteSpace(session.BillingAddress.Name))
            return (false, "Billing name is required. Please complete the checkout information step first.");

        if (companyFieldMode == CheckoutFieldRequirement.Required &&
            string.IsNullOrWhiteSpace(session.BillingAddress.Company))
            return (false, "Company name is required. Please complete the checkout information step first.");

        if (billingPhoneRequired && string.IsNullOrWhiteSpace(session.BillingAddress.Phone))
            return (false, "Phone number is required. Please complete the checkout information step first.");

        if (string.IsNullOrWhiteSpace(session.BillingAddress.AddressOne))
            return (false, "Billing address is required. Please complete the checkout information step first.");

        if (string.IsNullOrWhiteSpace(session.BillingAddress.TownCity))
            return (false, "Billing city is required. Please complete the checkout information step first.");

        if (string.IsNullOrWhiteSpace(session.BillingAddress.CountryCode))
            return (false, "Billing country is required. Please complete the checkout information step first.");

        if (!Core.Checkout.Services.CheckoutValidator.PostalCodeOptionalCountries.Contains(session.BillingAddress.CountryCode) &&
            string.IsNullOrWhiteSpace(session.BillingAddress.PostalCode))
            return (false, "Billing postal code is required. Please complete the checkout information step first.");

        var isLocalPickup = string.Equals(session.FulfillmentMode, "pickup", StringComparison.OrdinalIgnoreCase);
        if (!session.ShippingSameAsBilling && !isLocalPickup)
        {
            if (string.IsNullOrWhiteSpace(session.ShippingAddress.Name))
                return (false, "Shipping name is required. Please complete the checkout information step first.");

            if (companyFieldMode == CheckoutFieldRequirement.Required &&
                string.IsNullOrWhiteSpace(session.ShippingAddress.Company))
                return (false, "Shipping company name is required. Please complete the checkout information step first.");

            if (string.IsNullOrWhiteSpace(session.ShippingAddress.AddressOne))
                return (false, "Shipping address is required. Please complete the checkout information step first.");

            if (string.IsNullOrWhiteSpace(session.ShippingAddress.TownCity))
                return (false, "Shipping city is required. Please complete the checkout information step first.");

            if (string.IsNullOrWhiteSpace(session.ShippingAddress.CountryCode))
                return (false, "Shipping country is required. Please complete the checkout information step first.");

            if (!Core.Checkout.Services.CheckoutValidator.PostalCodeOptionalCountries.Contains(session.ShippingAddress.CountryCode) &&
                string.IsNullOrWhiteSpace(session.ShippingAddress.PostalCode))
                return (false, "Shipping postal code is required. Please complete the checkout information step first.");
        }

        return (true, null);
    }

    /// <inheritdoc />
    public bool BasketRequiresShipping(Basket basket) =>
        basket.LineItems.Any(li => li.LineItemType == LineItemType.Product && !IsDigitalLineItem(li));

    /// <inheritdoc />
    public bool IsDigitalLineItem(LineItem lineItem)
    {
        if (!lineItem.ExtendedData.TryGetValue("IsDigital", out var value))
        {
            return false;
        }

        var unwrapped = value.UnwrapJsonElement();
        return unwrapped is true ||
               (unwrapped is string s && bool.TryParse(s, out var parsed) && parsed);
    }

    /// <inheritdoc />
    public bool IsSubscriptionLineItem(LineItem lineItem)
    {
        if (!lineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsSubscription, out var value))
        {
            return false;
        }

        var unwrapped = value.UnwrapJsonElement();
        return unwrapped is true ||
               (unwrapped is string s && bool.TryParse(s, out var parsed) && parsed);
    }

    /// <inheritdoc />
    public bool BasketHasSubscriptionProducts(Basket? basket) =>
        basket?.LineItems.Any(IsSubscriptionLineItem) == true;

    /// <inheritdoc />
    public bool InvoiceHasSubscriptionProducts(Invoice? invoice) =>
        invoice?.Orders?.SelectMany(o => o.LineItems ?? []).Any(IsSubscriptionLineItem) == true;

    /// <inheritdoc />
    public async Task<string?> ValidateSubscriptionAndConsentRequirementsAsync(
        Basket? basket,
        Invoice? invoice,
        bool? acceptedTerms,
        bool? acceptedRecurringBilling,
        bool requireConsent = true,
        CancellationToken cancellationToken = default)
    {
        var hasSubscriptions = BasketHasSubscriptionProducts(basket) || InvoiceHasSubscriptionProducts(invoice);
        if (hasSubscriptions)
        {
            if (!await IsAuthenticatedCustomerAsync(cancellationToken))
            {
                return "An account is required to purchase subscription products. Please sign in or create an account.";
            }

            if (requireConsent && acceptedRecurringBilling != true)
            {
                return "You must authorize recurring subscription billing to place this order.";
            }
        }

        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
            if (runtime.Checkout.GuestCheckoutPolicy == GuestCheckoutPolicy.RequireAccount &&
                !await IsAuthenticatedCustomerAsync(cancellationToken))
            {
                return "An account is required to place an order. Please sign in or create an account.";
            }

            if (requireConsent)
            {
                var orderTerms = runtime.Checkout.OrderTerms;
                if (orderTerms is { ShowCheckbox: true, CheckboxRequired: true } && acceptedTerms != true)
                {
                    return "You must agree to the terms and conditions to place your order.";
                }
            }
        }

        return null;
    }

    /// <inheritdoc />
    public async Task<bool> IsGuestOnlyCheckoutAsync(
        Basket? basket = null,
        Invoice? invoice = null,
        bool? precomputedHasDigitalProducts = null,
        CancellationToken cancellationToken = default)
    {
        if (storeSettingsService == null)
        {
            return false;
        }

        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
        if (runtime.Checkout.GuestCheckoutPolicy != GuestCheckoutPolicy.GuestOnly)
        {
            return false;
        }

        if (BasketHasSubscriptionProducts(basket) || InvoiceHasSubscriptionProducts(invoice))
        {
            return false;
        }

        if (precomputedHasDigitalProducts.HasValue)
        {
            return !precomputedHasDigitalProducts.Value;
        }

        if (invoice?.Orders?.SelectMany(o => o.LineItems ?? []).Any(IsDigitalLineItem) == true)
        {
            return false;
        }

        if (basket is { LineItems.Count: > 0 } &&
            await checkoutService.BasketHasDigitalProductsAsync(
                new BasketHasDigitalProductsParameters { Basket = basket },
                cancellationToken))
        {
            return false;
        }

        return true;
    }

    /// <inheritdoc />
    public bool ExpressInvoiceMatchesSession(
        Invoice invoice,
        CheckoutSession session,
        decimal expectedShippingTotal,
        string? expectedCurrencyCode = null)
    {
        if (!string.IsNullOrWhiteSpace(expectedCurrencyCode) &&
            !string.IsNullOrWhiteSpace(invoice.CurrencyCode) &&
            !string.Equals(invoice.CurrencyCode, expectedCurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!AddressesMatch(invoice.BillingAddress, session.BillingAddress) ||
            !AddressesMatch(invoice.ShippingAddress, session.ShippingAddress))
        {
            return false;
        }

        var storeCurrency = invoice.StoreCurrencyCode;
        var isMultiCurrency = !string.IsNullOrWhiteSpace(invoice.CurrencyCode) &&
                              !string.IsNullOrWhiteSpace(storeCurrency) &&
                              !string.Equals(invoice.CurrencyCode, storeCurrency, StringComparison.OrdinalIgnoreCase);

        decimal invoiceShippingStore = 0m;
        foreach (var order in invoice.Orders ?? [])
        {
            if (order.ShippingCostInStoreCurrency.HasValue)
            {
                invoiceShippingStore += order.ShippingCostInStoreCurrency.Value;
            }
            else if (!isMultiCurrency)
            {
                invoiceShippingStore += order.ShippingCost;
            }
            else if (invoice.PricingExchangeRate is > 0m)
            {
                var converted = order.ShippingCost * invoice.PricingExchangeRate.Value;
                invoiceShippingStore += currencyService != null
                    ? currencyService.Round(converted, storeCurrency!)
                    : Math.Round(converted, 2, MidpointRounding.AwayFromZero);
            }
            else
            {
                return false;
            }
        }

        var decimals = currencyService != null && !string.IsNullOrWhiteSpace(storeCurrency)
            ? currencyService.GetDecimalPlaces(storeCurrency)
            : 2;
        var tolerance = 1m / (decimal)Math.Pow(10, decimals);
        if (Math.Abs(invoiceShippingStore - expectedShippingTotal) > tolerance)
        {
            return false;
        }

        return true;
    }

    /// <inheritdoc />
    public bool AddressesMatch(Address? a, Address? b)
    {
        if (a == null && b == null) return true;
        if (a == null || b == null) return false;

        return string.Equals(a.Name?.Trim(), b.Name?.Trim(), StringComparison.OrdinalIgnoreCase) &&
               string.Equals(a.AddressOne?.Trim(), b.AddressOne?.Trim(), StringComparison.OrdinalIgnoreCase) &&
               string.Equals(a.AddressTwo?.Trim(), b.AddressTwo?.Trim(), StringComparison.OrdinalIgnoreCase) &&
               string.Equals(a.TownCity?.Trim(), b.TownCity?.Trim(), StringComparison.OrdinalIgnoreCase) &&
               string.Equals(a.PostalCode?.Trim(), b.PostalCode?.Trim(), StringComparison.OrdinalIgnoreCase) &&
               string.Equals(a.CountryCode?.Trim(), b.CountryCode?.Trim(), StringComparison.OrdinalIgnoreCase) &&
               string.Equals(a.CountyState?.RegionCode?.Trim(), b.CountyState?.RegionCode?.Trim(), StringComparison.OrdinalIgnoreCase) &&
               string.Equals(a.Email?.Trim(), b.Email?.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public Dictionary<string, string> MergeInvoiceIdIntoProviderData(
        Dictionary<string, string>? providerData,
        Guid invoiceId)
    {
        var merged = providerData != null
            ? new Dictionary<string, string>(providerData, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        merged["invoiceId"] = invoiceId.ToString();
        return merged;
    }

    /// <inheritdoc />
    public string? ResolveMediaUrl(Guid mediaKey)
    {
        if (mediaUrlResolver != null)
        {
            var resolved = mediaUrlResolver.ResolveMediaUrl(mediaKey);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                return resolved;
            }
        }

        var media = mediaService.GetById(mediaKey);
        if (media == null)
        {
            return null;
        }

        var umbracoFile = media.GetValue<string>("umbracoFile");
        if (string.IsNullOrEmpty(umbracoFile))
        {
            return null;
        }

        return mediaUrlGenerators.TryGetMediaPath(media.ContentType.Alias, umbracoFile, out var mediaPath)
            ? mediaPath
            : null;
    }

    /// <inheritdoc />
    public async Task PreparePendingVaultForPostPurchaseAsync(
        Guid invoiceId,
        string providerAlias,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(providerAlias))
        {
            return;
        }

        try
        {
            await postPurchaseUpsellService.PreparePendingVaultAsync(invoiceId, providerAlias, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Failed to mark pending vault for post-purchase on invoice {InvoiceId}.",
                invoiceId);
        }
    }

    /// <inheritdoc />
    public async Task ClearPendingVaultForPostPurchaseAsync(
        Guid invoiceId,
        bool releaseProvisionalHold = true,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await postPurchaseUpsellService.ClearPendingVaultAsync(invoiceId, releaseProvisionalHold, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Failed to clear pending vault marker for post-purchase on invoice {InvoiceId}.",
                invoiceId);
        }
    }

    /// <inheritdoc />
    public async Task<string> ResolvePostPurchaseRedirectAsync(
        Guid invoiceId,
        string providerAlias,
        Guid? savedPaymentMethodId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(providerAlias))
        {
            return StoreRoutingHelper.BuildCheckoutUrl(httpContextAccessor.HttpContext, $"confirmation/{invoiceId}");
        }

        try
        {
            var initResult = await postPurchaseUpsellService.InitializePostPurchaseAsync(
                new InitializePostPurchaseParameters
                {
                    InvoiceId = invoiceId,
                    ProviderAlias = providerAlias,
                    SavedPaymentMethodId = savedPaymentMethodId
                },
                cancellationToken);

            if (initResult.Success && initResult.Data)
            {
                return StoreRoutingHelper.BuildCheckoutUrl(httpContextAccessor.HttpContext, $"post-purchase/{invoiceId}");
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Post-purchase initialization failed for invoice {InvoiceId}. Proceeding to confirmation.",
                invoiceId);
        }

        return StoreRoutingHelper.BuildCheckoutUrl(httpContextAccessor.HttpContext, $"confirmation/{invoiceId}");
    }

    /// <inheritdoc />
    public void SetConfirmationToken(Guid invoiceId)
    {
        if (dataProtectionProvider == null)
        {
            logger.LogWarning(
                "IDataProtectionProvider is unavailable; skipping confirmation token cookie for invoice {InvoiceId}.",
                invoiceId);
            return;
        }

        var token = ConfirmationTokenHelper.CreateToken(dataProtectionProvider, invoiceId);
        CurrentHttpContext.Response.Cookies.Append(
            StorefrontCookieHelper.ResolveCookieName(Constants.Cookies.ConfirmationToken, storeContext),
            token,
            StorefrontCookieHelper.BuildAppendOptions(
                merchelloSettings?.Value.Cookies,
                CurrentHttpContext,
                expires: DateTimeOffset.UtcNow.AddHours(24),
                httpOnly: true,
                defaultSameSite: SameSiteMode.Strict));
    }

    /// <inheritdoc />
    public void ClearBasketCookieAndSession()
    {
        CurrentHttpContext.Response.Cookies.Delete(
            StorefrontCookieHelper.ResolveCookieName(Constants.Cookies.BasketId, storeContext),
            StorefrontCookieHelper.BuildDeleteOptions(
                merchelloSettings?.Value.Cookies,
                CurrentHttpContext,
                httpOnly: true));
        CurrentHttpContext.Items.Remove("merchello:Basket");
    }
}
