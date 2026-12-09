using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Shared.Providers;

namespace Merchello.Core.Payments.Providers.BuiltIn;

/// <summary>
/// Built-in payment provider for Gift Card / Store Credit redemptions and refunds.
/// Supports partial / split-tender payments alongside a primary payment provider.
/// </summary>
public class GiftCardPaymentProvider(IGiftCardService giftCardService) : PaymentProviderBase
{
    public override PaymentProviderMetadata Metadata => new()
    {
        Alias = Constants.PaymentProviders.Aliases.GiftCard,
        DisplayName = "Gift Card",
        Icon = Constants.PaymentProviders.Icons.Wallet,
        Description = "Built-in provider for gift card and store credit redemptions, split-tender payments, and refunds.",
        SupportsRefunds = true,
        SupportsPartialRefunds = true,
        SupportsPartialPayments = true,
        SupportsAuthAndCapture = false,
        RequiresWebhook = false,
        SupportsPaymentLinks = false,
        SupportsVaultedPayments = false
    };

    public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() =>
    [
        new PaymentMethodDefinition
        {
            Alias = Constants.PaymentProviders.Aliases.GiftCard,
            DisplayName = "Gift Card",
            Icon = Constants.PaymentProviders.Icons.Wallet,
            Description = "Apply a gift card balance toward your order.",
            IntegrationType = PaymentIntegrationType.DirectForm,
            IsExpressCheckout = false,
            DefaultSortOrder = 190,
            ShowInCheckoutByDefault = false
        }
    ];

    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>([]);

    public override Task<PaymentSessionResult> CreatePaymentSessionAsync(
        PaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.InvoiceId == Guid.Empty)
        {
            return Task.FromResult(PaymentSessionResult.Failed("Invoice ID is required."));
        }

        return Task.FromResult(new PaymentSessionResult
        {
            Success = true,
            SessionId = $"gc-{request.InvoiceId:N}",
            IntegrationType = PaymentIntegrationType.DirectForm,
            FormFields = [],
            ProviderAlias = Metadata.Alias,
            MethodAlias = Constants.PaymentProviders.Aliases.GiftCard
        });
    }

    public override async Task<PaymentResult> ProcessPaymentAsync(
        ProcessPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.InvoiceId == Guid.Empty)
        {
            return PaymentResult.Failed("Invoice ID is required.");
        }

        var formData = request.FormData ?? new Dictionary<string, string>();
        formData.TryGetValue("giftCardCode", out var code);
        formData.TryGetValue("giftCardPin", out var pin);

        if (string.IsNullOrWhiteSpace(code))
        {
            return PaymentResult.Failed("Gift card code is required.");
        }

        var amount = request.Amount ?? 0m;
        if (amount <= 0m)
        {
            return PaymentResult.Failed("Gift card redemption amount must be greater than zero.");
        }

        var transactionReference = !string.IsNullOrWhiteSpace(request.IdempotencyKey)
            ? $"gc-pay-{request.IdempotencyKey.Trim()}"
            : $"gc-pay-{request.InvoiceId:N}-{Guid.NewGuid():N}";

        var redemption = await giftCardService.RedeemAsync(new RedeemGiftCardParameters
        {
            Code = code,
            Pin = pin,
            Amount = amount,
            CurrencyCode = request.CurrencyCode,
            InvoiceId = request.InvoiceId,
            TransactionReference = transactionReference,
            Description = $"Checkout payment for invoice {request.InvoiceId}"
        }, cancellationToken);

        if (!redemption.Success || redemption.GiftCard == null || redemption.Transaction == null)
        {
            return PaymentResult.Failed(redemption.ErrorMessage ?? "Gift card redemption failed.");
        }

        return PaymentResult.Completed(
            transactionId: $"gc:{redemption.GiftCard.Id:N}:{redemption.Transaction.Id:N}",
            amount: redemption.AmountRedeemed);
    }

    public override async Task<RefundResult> RefundPaymentAsync(
        RefundRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.TransactionId))
        {
            return RefundResult.Failure("Gift card transaction ID is required for refund.");
        }

        // TransactionId format: gc:{giftCardId:N}:{txId:N}
        var parts = request.TransactionId.Split(':');
        if (parts.Length < 2 ||
            !string.Equals(parts[0], "gc", StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParse(parts[1], out var giftCardId) ||
            giftCardId == Guid.Empty)
        {
            return RefundResult.Failure("Unable to resolve gift card from transaction reference.");
        }

        var amount = request.Amount ?? request.OriginalAmount ?? 0m;
        if (amount <= 0m)
        {
            return RefundResult.Failure("Refund amount must be greater than zero.");
        }

        var refundReference = !string.IsNullOrWhiteSpace(request.IdempotencyKey)
            ? $"gc-ref-{request.IdempotencyKey.Trim()}"
            : null;

        var refundResult = await giftCardService.RefundToGiftCardAsync(new RefundToGiftCardParameters
        {
            GiftCardId = giftCardId,
            Amount = amount,
            PaymentId = request.PaymentId,
            TransactionReference = refundReference,
            Description = string.IsNullOrWhiteSpace(request.Reason) ? "Payment refunded to gift card" : request.Reason
        }, cancellationToken);

        if (!refundResult.Success)
        {
            return RefundResult.Failure(refundResult.Messages.FirstOrDefault()?.Message ?? "Gift card refund failed.");
        }

        return RefundResult.Successful(
            refundTransactionId: $"gc-ref:{giftCardId:N}:{Guid.NewGuid():N}",
            amount: amount);
    }
}
