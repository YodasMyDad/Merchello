using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Services;
using Merchello.Routing;
using Microsoft.Extensions.Logging;

namespace Merchello.Services;

/// <summary>
/// Stripe's wallets take the money in the browser. The order is made first, so that the webhook can record the payment when
/// the browser never comes back.
/// </summary>
public partial class CheckoutExpressPaymentService
{
    private delegate Task<CheckoutApiResult> PrepareBrowserPayment(
        Basket basket,
        CheckoutSession session,
        Invoice invoice,
        RegisteredPaymentProvider provider,
        PaymentMethodDefinition method);

    /// <summary>
    /// Makes the order from what the shopper entered in the wallet, and a payment for it that the browser may confirm.
    /// </summary>
    private async Task<CheckoutApiResult> CreateIntentForOrderAsync(
        ExpressPaymentIntentRequestDto request,
        ExpressCheckoutCustomerDataDto customer,
        Basket basket,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(customer.Email))
        {
            return RefuseIntent("Email address is required for checkout.");
        }

        var result = await ProcessExpressCheckoutLockedAsync(
            new ExpressCheckoutRequestDto
            {
                ProviderAlias = request.ProviderAlias,
                MethodAlias = request.MethodAlias,
                PaymentToken = string.Empty,
                CustomerData = customer,
                ProviderData = string.IsNullOrWhiteSpace(request.SelectedShippingKey)
                    ? null
                    : new Dictionary<string, string> { ["selectedShippingKey"] = request.SelectedShippingKey },
                AcceptedTerms = request.AcceptedTerms,
                AcceptedRecurringBilling = request.AcceptedRecurringBilling,
                AcceptsMarketing = request.AcceptsMarketing
            },
            basket,
            cancellationToken,
            (currentBasket, session, invoice, provider, method) => InvoicePaymentLocks.ExecuteLockedAsync(
                invoice.Id,
                () => PrepareIntentAsync(request, currentBasket, session, invoice.Id, provider, method, cancellationToken),
                cancellationToken));

        return result.Payload is ExpressCheckoutResponseDto refusal
            ? CheckoutApiResult.BadRequest(new ExpressPaymentIntentResponseDto
            {
                Success = false,
                InvoiceId = refusal.InvoiceId,
                ErrorMessage = refusal.Success ? "This order has already been completed." : refusal.ErrorMessage,
                ErrorMessageKey = refusal.ErrorMessageKey,
                FormattedTotal = refusal.FormattedTotal,
                Total = refusal.Total,
                Currency = refusal.Currency
            })
            : result;
    }

    private async Task<CheckoutApiResult> PrepareIntentAsync(
        ExpressPaymentIntentRequestDto request,
        Basket basket,
        CheckoutSession session,
        Guid invoiceId,
        RegisteredPaymentProvider provider,
        PaymentMethodDefinition method,
        CancellationToken cancellationToken)
    {
        var invoice = await invoiceService.GetInvoiceAsync(invoiceId, cancellationToken);
        if (invoice == null)
        {
            return RefuseIntent("Invoice not found.");
        }

        if (guardService.ValidateInvoicePayable(invoice) is { } payableError)
        {
            return RefuseIntent(payableError);
        }

        // The cards are redeemed when the payment is recorded, by the return page or by the webhook
        IReadOnlyList<CheckoutGiftCardHelper.GiftCardCoverage> coverage = [];
        if (giftCardService != null && session.AppliedGiftCards.Count > 0)
        {
            coverage = await CheckoutGiftCardHelper.EstimateVerifiedCoverageAsync(
                giftCardService,
                invoice,
                session,
                await CheckoutGiftCardHelper.ResolveAuthenticatedCustomerIdAsync(memberManager, customerService, cancellationToken),
                cancellationToken);
        }

        var due = invoice.Total - coverage.Sum(c => c.Amount);
        if (due <= 0m)
        {
            return RefuseIntent("Your order is fully covered by gift cards. Complete the order directly without a payment gateway.");
        }

        if (RefuseHigherTotal(request, due, invoice.CurrencyCode, invoice.CurrencySymbol) is { } higherTotal)
        {
            return higherTotal;
        }

        await CheckoutGiftCardHelper.SaveCoverageAsync(invoiceService, invoice, coverage, cancellationToken);
        var payment = await CreateIntentAsync(request, provider, method.Alias, basket.Id, invoice.Id, due, invoice.CurrencyCode, cancellationToken);
        if (!payment.Success || string.IsNullOrWhiteSpace(payment.SessionId))
        {
            return RefuseIntent(payment.ErrorMessage ?? "Failed to create payment session.");
        }

        guardService.RecordPaymentSessionReturnProof(invoice.Id, payment.SessionId, payment.ClientToken ?? payment.ClientSecret);
        if (invoiceService is ICheckoutInvoiceService checkoutInvoiceService)
        {
            await checkoutInvoiceService.StartPaymentSessionAsync(invoice.Id, provider.Metadata.Alias, payment.SessionId, null, cancellationToken);
        }

        if ((paymentService as PaymentService)?.Attempts is { } attempts &&
            await attempts.AllowInBrowserAsync(invoice.Id, provider.Metadata.Alias, payment.SessionId, cancellationToken) is { } refusal)
        {
            // The browser never got this payment, so it can stay open at the gateway
            return RefuseIntent(refusal.ErrorMessage ?? UnconfirmedPaymentResults.Message);
        }

        return CreateIntentResponse(payment, due, invoice.CurrencyCode, invoice.Id);
    }

    /// <summary>
    /// An order that was made before its payment is finished by the return page, however the payment ended.
    /// </summary>
    /// <returns>Where to send the shopper, or null for a payment without an order.</returns>
    private async Task<CheckoutApiResult?> FindBrowserPaymentAsync(
        ExpressCheckoutRequestDto request,
        Guid basketId,
        CancellationToken cancellationToken)
    {
        if (!IsPreConfirmedExpressToken(request.ProviderAlias, request.PaymentToken))
        {
            return null;
        }

        var token = request.PaymentToken.Trim();
        var invoiceId = Guid.TryParse(request.ProviderData?.GetValueOrDefault("invoiceId"), out var named)
            ? named
            : (await checkoutSessionService.GetSessionAsync(basketId, cancellationToken)).InvoiceId;
        if (invoiceId is not { } id ||
            await invoiceService.GetInvoiceAsync(id, cancellationToken) is not { } invoice ||
            invoice.BasketId != basketId ||
            PaymentAttemptLedger.FindInBrowser(invoice, request.ProviderAlias, token) == null)
        {
            return null;
        }

        return CheckoutApiResult.Ok(new ExpressCheckoutResponseDto
        {
            Success = true,
            InvoiceId = id,
            TransactionId = token,
            Status = "pending",
            RedirectUrl = StoreRoutingHelper.BuildCheckoutUrl(
                httpContextAccessor.HttpContext,
                $"return?invoiceId={id}&provider={Uri.EscapeDataString(request.ProviderAlias)}&payment_intent={Uri.EscapeDataString(token)}")
        });
    }

    /// <summary>
    /// Refuses a payment that would be higher than the wallet shows. PayPal's window shows the amount of the order that is
    /// made here, so there the total of the page does not matter.
    /// </summary>
    private CheckoutApiResult? RefuseHigherTotal(
        ExpressPaymentIntentRequestDto request,
        decimal due,
        string currencyCode,
        string? currencySymbol) =>
        !string.Equals(request.ProviderAlias, Core.Constants.PaymentProviders.Aliases.PayPal, StringComparison.OrdinalIgnoreCase) &&
        WalletTotalGuard.GetNewTotal(due, currencyCode, currencySymbol, request.Amount, request.Currency, currencyService) is { } newTotal
            ? CheckoutApiResult.BadRequest(new ExpressPaymentIntentResponseDto
            {
                Success = false,
                ErrorMessage = QuoteTotalGuard.CreateMessage(newTotal),
                ErrorMessageKey = QuoteTotalGuard.MessageKey,
                FormattedTotal = newTotal,
                Total = due,
                Currency = currencyCode
            })
            : null;

    private async Task<PaymentSessionResult> CreateIntentAsync(
        ExpressPaymentIntentRequestDto request,
        RegisteredPaymentProvider provider,
        string? methodAlias,
        Guid basketId,
        Guid invoiceId,
        decimal amount,
        string currencyCode,
        CancellationToken cancellationToken)
    {
        var metadata = new Dictionary<string, string>
        {
            ["expressCheckout"] = "true",
            ["basketId"] = basketId.ToString()
        };
        if (storeContext?.CurrentStoreId is Guid storeId && storeId != Guid.Empty)
        {
            metadata["storeId"] = storeId.ToString();
        }

        var baseUrl = $"{CurrentHttpContext.Request.Scheme}://{CurrentHttpContext.Request.Host}";
        var returnPath = StoreRoutingHelper.BuildCheckoutUrl(httpContextAccessor.HttpContext, "confirmation");
        var cancelPath = StoreRoutingHelper.BuildCheckoutUrl(httpContextAccessor.HttpContext, string.Empty);
        return await provider.Provider.CreatePaymentSessionAsync(
            new PaymentRequest
            {
                InvoiceId = invoiceId,
                Amount = amount,
                Currency = currencyCode,
                MethodAlias = methodAlias,
                ReturnUrl = await ResolveAbsoluteHttpUrlAsync(request.ReturnUrl, $"{baseUrl}{returnPath}", cancellationToken),
                CancelUrl = await ResolveAbsoluteHttpUrlAsync(request.CancelUrl, $"{baseUrl}{cancelPath}", cancellationToken),
                Metadata = metadata
            },
            cancellationToken);
    }

    private static CheckoutApiResult CreateIntentResponse(
        PaymentSessionResult payment,
        decimal amount,
        string currencyCode,
        Guid? invoiceId) =>
        CheckoutApiResult.Ok(new ExpressPaymentIntentResponseDto
        {
            Success = true,
            InvoiceId = invoiceId,
            Amount = amount,
            Currency = currencyCode.ToUpperInvariant(),
            ClientSecret = payment.ClientToken ?? payment.ClientSecret,
            PaymentIntentId = payment.SessionId,
            OrderId = payment.SessionId
        });

    private static CheckoutApiResult RefuseIntent(string message) =>
        CheckoutApiResult.BadRequest(new ExpressPaymentIntentResponseDto { Success = false, ErrorMessage = message });
}
