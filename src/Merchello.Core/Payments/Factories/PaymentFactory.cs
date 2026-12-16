using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;

namespace Merchello.Core.Payments.Factories;

/// <summary>
/// Factory for creating Payment instances.
/// </summary>
public class PaymentFactory(ICurrencyService currencyService)
{
    /// <summary>
    /// Creates a payment record from a successful payment transaction.
    /// </summary>
    public Payment CreatePayment(
        Guid invoiceId,
        decimal amount,
        string currencyCode,
        string storeCurrencyCode,
        decimal? pricingExchangeRate,
        string providerAlias,
        string transactionId,
        string? description = null,
        string? fraudResponse = null,
        string? settlementCurrencyCode = null,
        decimal? settlementExchangeRate = null,
        decimal? settlementAmount = null,
        string? settlementExchangeRateSource = null,
        decimal? riskScore = null,
        string? riskScoreSource = null,
        string? methodDisplayName = null,
        PaymentCaptureStatus captureStatus = PaymentCaptureStatus.Captured)
    {
        var roundedAmount = currencyService.Round(amount, currencyCode);
        var amountInStoreCurrency = CalculateAmountInStoreCurrency(
            roundedAmount, currencyCode, storeCurrencyCode, pricingExchangeRate);
        var normalizedSettlementCurrency = string.IsNullOrWhiteSpace(settlementCurrencyCode)
            ? null
            : settlementCurrencyCode.Trim().ToUpperInvariant();
        var hasSettlementData = !string.IsNullOrWhiteSpace(normalizedSettlementCurrency) ||
                                settlementExchangeRate.HasValue ||
                                settlementAmount.HasValue;
        var nowUtc = DateTime.UtcNow;

        return new Payment
        {
            Id = GuidExtensions.NewSequentialGuid,
            InvoiceId = invoiceId,
            Amount = roundedAmount,
            CurrencyCode = currencyCode,
            AmountInStoreCurrency = amountInStoreCurrency,
            SettlementCurrencyCode = normalizedSettlementCurrency,
            SettlementExchangeRate = settlementExchangeRate,
            SettlementAmount = settlementAmount,
            SettlementExchangeRateSource = hasSettlementData ? (settlementExchangeRateSource ?? providerAlias) : null,
            PaymentProviderAlias = providerAlias,
            PaymentMethod = methodDisplayName,
            PaymentType = PaymentType.Payment,
            TransactionId = transactionId,
            Description = description,
            FraudResponse = fraudResponse,
            RiskScore = riskScore,
            RiskScoreSource = riskScoreSource,
            PaymentSuccess = captureStatus != PaymentCaptureStatus.Voided,
            CaptureStatus = captureStatus,
            AuthorizedAmount = captureStatus == PaymentCaptureStatus.Authorized ? roundedAmount : null,
            DateCapturedUtc = captureStatus == PaymentCaptureStatus.Captured ? nowUtc : null,
            DateCreated = nowUtc
        };
    }

    /// <summary>
    /// Creates a manual payment record.
    /// </summary>
    public Payment CreateManualPayment(
        Guid invoiceId,
        decimal amount,
        string currencyCode,
        string storeCurrencyCode,
        decimal? pricingExchangeRate,
        string paymentMethod,
        string? description = null)
    {
        var roundedAmount = currencyService.Round(amount, currencyCode);
        var amountInStoreCurrency = CalculateAmountInStoreCurrency(
            roundedAmount, currencyCode, storeCurrencyCode, pricingExchangeRate);

        var normalizedMethod = NormalizeManualPaymentMethod(paymentMethod);
        return new Payment
        {
            Id = GuidExtensions.NewSequentialGuid,
            InvoiceId = invoiceId,
            Amount = roundedAmount,
            CurrencyCode = currencyCode,
            AmountInStoreCurrency = amountInStoreCurrency,
            PaymentMethod = normalizedMethod,
            PaymentProviderAlias = "manual",
            PaymentType = PaymentType.Payment,
            TransactionId = $"MANUAL-{Guid.NewGuid():N}".ToUpperInvariant(),
            Description = description ?? $"Manual payment: {normalizedMethod}",
            PaymentSuccess = true,
            CaptureStatus = PaymentCaptureStatus.Captured,
            DateCapturedUtc = DateTime.UtcNow,
            DateCreated = DateTime.UtcNow
        };
    }

    /// <summary>
    /// Normalizes manual payment method slugs (e.g., "bank_transfer") to human-readable display names.
    /// </summary>
    public static string NormalizeManualPaymentMethod(string paymentMethod)
    {
        if (string.IsNullOrWhiteSpace(paymentMethod))
        {
            return "Manual Payment";
        }

        return paymentMethod.Trim().ToLowerInvariant() switch
        {
            "cash" => "Cash",
            "check" or "cheque" => "Check",
            "bank_transfer" or "bank transfer" => "Bank Transfer",
            "credit_card_manual" => "Credit Card (Manual)",
            "paypal_manual" => "PayPal (Manual)",
            "other" => "Other",
            _ => paymentMethod.Trim()
        };
    }

    /// <summary>
    /// Creates a refund payment record.
    /// </summary>
    public Payment CreateRefund(
        Payment originalPayment,
        decimal refundAmount,
        string reason,
        string transactionId,
        string currencyCode,
        string storeCurrencyCode,
        decimal? pricingExchangeRate,
        bool isPartialRefund)
    {
        var roundedRefund = currencyService.Round(refundAmount, currencyCode);
        var refundAmountInStoreCurrency = CalculateAmountInStoreCurrency(
            roundedRefund, currencyCode, storeCurrencyCode, pricingExchangeRate);

        return new Payment
        {
            Id = GuidExtensions.NewSequentialGuid,
            InvoiceId = originalPayment.InvoiceId,
            Amount = -roundedRefund, // Negative for refund
            CurrencyCode = currencyCode,
            AmountInStoreCurrency = refundAmountInStoreCurrency.HasValue ? -refundAmountInStoreCurrency : null,
            PaymentMethod = originalPayment.PaymentMethod,
            PaymentProviderAlias = originalPayment.PaymentProviderAlias,
            PaymentType = isPartialRefund ? PaymentType.PartialRefund : PaymentType.Refund,
            TransactionId = transactionId,
            RefundReason = reason,
            ParentPaymentId = originalPayment.Id,
            PaymentSuccess = true,
            Description = $"Refund for payment {originalPayment.TransactionId}",
            DateCreated = DateTime.UtcNow
        };
    }

    /// <summary>
    /// Creates a manual refund payment record.
    /// </summary>
    public Payment CreateManualRefund(
        Payment originalPayment,
        decimal refundAmount,
        string reason,
        string currencyCode,
        string storeCurrencyCode,
        decimal? pricingExchangeRate,
        bool isPartialRefund)
    {
        var roundedRefund = currencyService.Round(refundAmount, currencyCode);
        var refundAmountInStoreCurrency = CalculateAmountInStoreCurrency(
            roundedRefund, currencyCode, storeCurrencyCode, pricingExchangeRate);

        return new Payment
        {
            Id = GuidExtensions.NewSequentialGuid,
            InvoiceId = originalPayment.InvoiceId,
            Amount = -roundedRefund, // Negative for refund
            CurrencyCode = currencyCode,
            AmountInStoreCurrency = refundAmountInStoreCurrency.HasValue ? -refundAmountInStoreCurrency : null,
            PaymentMethod = originalPayment.PaymentMethod,
            PaymentProviderAlias = originalPayment.PaymentProviderAlias,
            PaymentType = isPartialRefund ? PaymentType.PartialRefund : PaymentType.Refund,
            TransactionId = $"REFUND-{Guid.NewGuid():N}".ToUpperInvariant(),
            RefundReason = reason,
            ParentPaymentId = originalPayment.Id,
            PaymentSuccess = true,
            Description = $"Manual refund for payment {originalPayment.TransactionId}",
            DateCreated = DateTime.UtcNow
        };
    }

    /// <summary>
    /// Creates a chargeback debit payment record when a payment dispute is resolved as lost.
    /// </summary>
    public Payment CreateChargeback(
        Payment originalPayment,
        decimal chargebackAmount,
        string? reason,
        string transactionId,
        string currencyCode,
        string storeCurrencyCode,
        decimal? pricingExchangeRate,
        string? disputeId = null,
        string? webhookEventId = null,
        string? idempotencyKey = null)
    {
        var roundedChargeback = currencyService.Round(chargebackAmount, currencyCode);
        var chargebackAmountInStoreCurrency = CalculateAmountInStoreCurrency(
            roundedChargeback, currencyCode, storeCurrencyCode, pricingExchangeRate);

        if (!chargebackAmountInStoreCurrency.HasValue &&
            originalPayment.AmountInStoreCurrency.HasValue &&
            originalPayment.Amount > 0m)
        {
            chargebackAmountInStoreCurrency = currencyService.Round(
                originalPayment.AmountInStoreCurrency.Value * (roundedChargeback / originalPayment.Amount),
                storeCurrencyCode);
        }

        var normalizedReason = string.IsNullOrWhiteSpace(reason)
            ? "Chargeback lost"
            : reason.Trim();
        var description = string.IsNullOrWhiteSpace(disputeId)
            ? $"Lost chargeback for payment {originalPayment.TransactionId}"
            : $"Lost chargeback ({disputeId.Trim()}) for payment {originalPayment.TransactionId}";
        if (description.Length > 1000)
        {
            description = description[..1000];
        }

        return new Payment
        {
            Id = GuidExtensions.NewSequentialGuid,
            InvoiceId = originalPayment.InvoiceId,
            Amount = -roundedChargeback, // Negative ledger debit
            CurrencyCode = currencyCode,
            AmountInStoreCurrency = chargebackAmountInStoreCurrency.HasValue ? -chargebackAmountInStoreCurrency.Value : null,
            PaymentMethod = originalPayment.PaymentMethod,
            PaymentProviderAlias = originalPayment.PaymentProviderAlias,
            PaymentType = PaymentType.Chargeback,
            TransactionId = transactionId.Length > 350 ? transactionId[..350] : transactionId,
            RefundReason = normalizedReason.Length > 1000 ? normalizedReason[..1000] : normalizedReason,
            ParentPaymentId = originalPayment.Id,
            PaymentSuccess = true,
            CaptureStatus = PaymentCaptureStatus.Captured,
            WebhookEventId = string.IsNullOrWhiteSpace(webhookEventId)
                ? null
                : (webhookEventId.Trim().Length > 255 ? webhookEventId.Trim()[..255] : webhookEventId.Trim()),
            IdempotencyKey = string.IsNullOrWhiteSpace(idempotencyKey)
                ? null
                : (idempotencyKey.Trim().Length > 256 ? idempotencyKey.Trim()[..256] : idempotencyKey.Trim()),
            Description = description,
            DateCreated = DateTime.UtcNow
        };
    }

    /// <summary>
    /// Creates an unpersisted Payment carrier holding a provider PaymentResult for RequiresAction / Pending states.
    /// Never saved to the database (PaymentSuccess = false).
    /// </summary>
    public Payment CreateNonPersistedResultCarrier(
        Guid invoiceId,
        string providerAlias,
        PaymentResult paymentResult) =>
        new()
        {
            InvoiceId = invoiceId,
            PaymentProviderAlias = providerAlias,
            TransactionId = paymentResult.TransactionId,
            PaymentSuccess = false,
            PaymentResult = paymentResult
        };

    public decimal? CalculateAmountInStoreCurrency(
        decimal amount,
        string currencyCode,
        string storeCurrencyCode,
        decimal? pricingExchangeRate)
    {
        if (string.Equals(currencyCode, storeCurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            return amount;
        }

        if (pricingExchangeRate.HasValue && pricingExchangeRate.Value > 0)
        {
            return currencyService.Round(amount * pricingExchangeRate.Value, storeCurrencyCode);
        }

        return null;
    }
}
