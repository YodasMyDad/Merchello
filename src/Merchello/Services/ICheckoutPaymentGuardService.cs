using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;

namespace Merchello.Services;

/// <summary>
/// Shared security, ownership, storefront method authorization, and post-payment helpers
/// for standard, express, widget, and saved checkout payment flows.
/// </summary>
public interface ICheckoutPaymentGuardService
{
    /// <summary>
    /// Resolves and authorizes a storefront payment method against provider settings,
    /// blocking backoffice-only and disabled methods.
    /// </summary>
    (PaymentMethodDefinition? Method, string? ErrorMessage) ResolveAuthorizedStorefrontMethod(
        RegisteredPaymentProvider provider,
        string? requestedMethodAlias,
        bool requireExpress = false,
        bool requireDirectForm = false);

    /// <summary>
    /// Validates whether an invoice is eligible to accept payment (not cancelled, refunded, or already paid).
    /// </summary>
    string? ValidateInvoicePayable(Invoice invoice);

    /// <summary>
    /// Validates that an unpaid checkout invoice was priced for the submitted payment provider and method,
    /// preventing payment-method swaps that evade payment fees or steal payment-method-specific discounts.
    /// Returns an error message when mismatched, or null when valid.
    /// </summary>
    string? ValidateInvoicePaymentMethodParity(
        Invoice invoice,
        string providerAlias,
        string? methodAlias) => null;

    /// <summary>
    /// Validates whether an invoice belongs to the active storefront store context.
    /// </summary>
    bool IsInvoiceInActiveStore(Invoice invoice) => true;

    /// <summary>
    /// Returns true if the registered payment provider supports recurring subscriptions (implements
    /// <see cref="Merchello.Core.Subscriptions.Providers.Interfaces.ISubscriptionPaymentProvider"/>
    /// with vaulting supported and enabled).
    /// </summary>
    bool ProviderSupportsSubscriptions(RegisteredPaymentProvider provider) =>
        provider.Provider is Merchello.Core.Subscriptions.Providers.Interfaces.ISubscriptionPaymentProvider &&
        provider.Metadata.SupportsVaultedPayments &&
        provider.Setting?.IsVaultingEnabled == true;

    /// <summary>
    /// Validates provider-specific subscription prerequisites for subscription products in the basket or invoice
    /// (e.g. Braintree requires a pre-configured <c>Braintree:PlanId</c> on each subscription product).
    /// Returns a user-facing error message if invalid, or <see langword="null"/> when ready.
    /// </summary>
    Task<string?> ValidateSubscriptionProviderForProductsAsync(
        RegisteredPaymentProvider provider,
        Basket? basket,
        Invoice? invoice,
        CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

    /// <summary>
    /// Validates that the active checkout session, basket, or authenticated customer owns the invoice.
    /// </summary>
    Task<(bool IsAuthorized, string ErrorMessage)> ValidateInvoiceCheckoutOwnershipAsync(
        Invoice invoice,
        Guid invoiceId,
        string operationName,
        Basket? currentBasket,
        CheckoutSession? session,
        CancellationToken cancellationToken = default,
        Guid? requiredCustomerId = null);

    /// <summary>
    /// Validates invoice ownership in the gateway return context (where basket cookies may be absent).
    /// </summary>
    Task<bool> ValidateReturnOwnershipAsync(
        Invoice invoice,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks whether the current storefront caller is an authenticated Umbraco member.
    /// </summary>
    Task<bool> IsAuthenticatedCustomerAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates that a checkout session has all required billing and shipping address fields.
    /// </summary>
    (bool IsValid, string? ErrorMessage) ValidateCheckoutSession(CheckoutSession session);

    /// <summary>
    /// Validates a checkout session against runtime Store Settings (including CompanyFieldMode,
    /// BillingPhoneRequired, and required postal codes) to prevent bypass via partial capture endpoints.
    /// </summary>
    Task<(bool IsValid, string? ErrorMessage)> ValidateCheckoutSessionAsync(
        CheckoutSession session,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(ValidateCheckoutSession(session));

    /// <summary>
    /// Returns true if the basket contains any non-digital physical products requiring shipping.
    /// </summary>
    bool BasketRequiresShipping(Basket basket);

    /// <summary>
    /// Returns true if a line item represents a digital product.
    /// </summary>
    bool IsDigitalLineItem(LineItem lineItem);

    /// <summary>
    /// Returns true if a line item represents a recurring subscription product.
    /// </summary>
    bool IsSubscriptionLineItem(LineItem lineItem) => false;

    /// <summary>
    /// Returns true if the basket contains any recurring subscription line items.
    /// </summary>
    bool BasketHasSubscriptionProducts(Basket? basket) =>
        basket?.LineItems.Any(IsSubscriptionLineItem) == true;

    /// <summary>
    /// Returns true if the invoice contains any recurring subscription line items.
    /// </summary>
    bool InvoiceHasSubscriptionProducts(Invoice? invoice) =>
        invoice?.Orders?.SelectMany(o => o.LineItems ?? []).Any(IsSubscriptionLineItem) == true;

    /// <summary>
    /// Returns true if a line item represents a $0 upfront free-trial subscription (requires vaulted payment method).
    /// </summary>
    bool IsZeroUpfrontTrialLineItem(LineItem lineItem) => false;

    /// <summary>
    /// Returns true if the basket contains any $0 upfront free-trial subscription line items.
    /// </summary>
    bool BasketHasZeroUpfrontTrial(Basket? basket) =>
        basket?.LineItems.Any(IsZeroUpfrontTrialLineItem) == true;

    /// <summary>
    /// Returns true if the invoice contains any $0 upfront free-trial subscription line items.
    /// </summary>
    bool InvoiceHasZeroUpfrontTrial(Invoice? invoice) =>
        invoice?.Orders?.SelectMany(o => o.LineItems ?? []).Any(IsZeroUpfrontTrialLineItem) == true;

    /// <summary>
    /// Returns true ONLY when a $0 checkout is eligible for a vaulted free-trial setup flow:
    /// requires a vaulted payment method, at least one $0 upfront trial subscription line item,
    /// and an invoice/basket total &lt;= 0 (fails closed when both invoice and basket are null).
    /// </summary>
    bool IsEligibleForZeroTotalTrialCheckout(Basket? basket, Invoice? invoice, bool hasVaultedPaymentMethod) =>
        hasVaultedPaymentMethod &&
        (BasketHasZeroUpfrontTrial(basket) || InvoiceHasZeroUpfrontTrial(invoice)) &&
        (invoice?.Total ?? basket?.Total ?? decimal.MaxValue) <= 0m;

    /// <summary>
    /// Returns true when a subscription checkout has a $0 remaining balance due (free trial, 100%-off first-cycle promo,
    /// or gift card / store credit covering upfront charges) and a verified vaulted payment method is being saved or used
    /// for recurring billing (fails closed when balance, invoice, and basket are all unavailable).
    /// </summary>
    bool IsEligibleForZeroBalanceSubscriptionVaultCheckout(
        Basket? basket,
        Invoice? invoice,
        bool hasVaultedPaymentMethod,
        decimal? remainingBalanceDue = null) =>
        hasVaultedPaymentMethod &&
        (BasketHasSubscriptionProducts(basket) || InvoiceHasSubscriptionProducts(invoice)) &&
        (remainingBalanceDue ?? invoice?.Total ?? basket?.Total ?? decimal.MaxValue) <= 0m;

    /// <summary>
    /// Enforces authenticated member login for subscription products, recurring billing consent,
    /// and required store order terms consent. Returns an error message or null when valid.
    /// </summary>
    Task<string?> ValidateSubscriptionAndConsentRequirementsAsync(
        Basket? basket,
        Invoice? invoice,
        bool? acceptedTerms,
        bool? acceptedRecurringBilling,
        bool requireConsent = true,
        CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

    /// <summary>
    /// Returns true when the active store's <see cref="GuestCheckoutPolicy"/> is <see cref="GuestCheckoutPolicy.GuestOnly"/>
    /// and the basket/invoice does not contain digital or subscription products that require a customer account.
    /// When true, checkout decouples from Umbraco Member sessions, saved methods, and account auth flows.
    /// </summary>
    Task<bool> IsGuestOnlyCheckoutAsync(
        Basket? basket = null,
        Invoice? invoice = null,
        bool? precomputedHasDigitalProducts = null,
        CancellationToken cancellationToken = default) => Task.FromResult(false);

    /// <summary>
    /// Checks whether an existing unpaid invoice matches the express session's addresses, currency, and shipping cost.
    /// </summary>
    bool ExpressInvoiceMatchesSession(
        Invoice invoice,
        CheckoutSession session,
        decimal expectedShippingTotal,
        string? expectedCurrencyCode = null);

    /// <summary>
    /// Compares two addresses for value equality across checkout-relevant fields.
    /// </summary>
    bool AddressesMatch(Address? a, Address? b);

    /// <summary>
    /// Ensures provider data contains the authoritative invoiceId key.
    /// </summary>
    Dictionary<string, string> MergeInvoiceIdIntoProviderData(
        Dictionary<string, string>? providerData,
        Guid invoiceId);

    /// <summary>
    /// Resolves an Umbraco media key to a public media URL.
    /// </summary>
    string? ResolveMediaUrl(Guid mediaKey);

    /// <summary>
    /// Marks an invoice as expecting a newly vaulted payment method during payment processing
    /// so post-purchase fulfillment holds are placed before 3PL submission.
    /// </summary>
    Task PreparePendingVaultForPostPurchaseAsync(
        Guid invoiceId,
        string providerAlias,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Clears any pending-vault marker and releases any provisional hold if post-purchase was not finalized.
    /// </summary>
    Task ClearPendingVaultForPostPurchaseAsync(
        Guid invoiceId,
        bool releaseProvisionalHold = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Resolves the post-payment redirect URL (post-purchase upsell page when initialized, otherwise confirmation).
    /// </summary>
    Task<string> ResolvePostPurchaseRedirectAsync(
        Guid invoiceId,
        string providerAlias,
        Guid? savedPaymentMethodId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets the Data Protection-signed confirmation token cookie on the current HTTP response.
    /// </summary>
    void SetConfirmationToken(Guid invoiceId);

    /// <summary>
    /// Records a one-way cryptographic hash of a gateway client secret (such as a Stripe PaymentIntent client secret)
    /// bound to <paramref name="invoiceId"/> and <paramref name="transactionOrSessionId"/> so gateway redirects
    /// returning both parameters can safely verify ownership even if cookies/basket rows were cleared by an earlier webhook.
    /// </summary>
    void RecordPaymentSessionReturnProof(
        Guid invoiceId,
        string? transactionOrSessionId,
        string? clientSecret)
    {
    }

    /// <summary>
    /// Clears the basket cookie and per-request basket cache after successful payment.
    /// </summary>
    void ClearBasketCookieAndSession();

    /// <summary>
    /// Clears the basket cookie and per-request basket cache after an order was paid. The cookie stays when it names another
    /// basket than the order was made from, because the shopper can have filled that one while the payment was on its way.
    /// </summary>
    /// <param name="orderedBasketId">The basket of the order, or null when it is not known.</param>
    void ClearBasketCookieAndSession(Guid? orderedBasketId) => ClearBasketCookieAndSession();
}
