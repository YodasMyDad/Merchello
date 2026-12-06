using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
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
    ILogger<CheckoutSavedPaymentService> logger) : ICheckoutSavedPaymentService
{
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

        var invoice = await invoiceService.GetInvoiceAsync(request.InvoiceId, cancellationToken);
        if (invoice == null)
        {
            return CheckoutApiResult.NotFound(new ProcessPaymentResultDto
            {
                Success = false,
                ErrorMessage = "Invoice not found."
            });
        }

        var savedPayableError = guardService.ValidateInvoicePayable(invoice);
        if (savedPayableError != null)
        {
            logger.LogWarning("ProcessSavedPayment blocked for invoice {InvoiceId}: {Reason}", request.InvoiceId, savedPayableError);
            return CheckoutApiResult.BadRequest(new ProcessPaymentResultDto
            {
                Success = false,
                InvoiceId = request.InvoiceId,
                ErrorMessage = savedPayableError
            });
        }

        var currentBasket = await checkoutService.GetBasket(
            new GetBasketParameters(),
            cancellationToken);
        var ownership = await guardService.ValidateInvoiceCheckoutOwnershipAsync(
            invoice,
            request.InvoiceId,
            "ProcessSavedPayment",
            currentBasket,
            session: null,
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

        var chargeResult = await savedPaymentMethodService.ChargeAsync(
            new ChargeSavedMethodParameters
            {
                SavedPaymentMethodId = request.SavedPaymentMethodId,
                InvoiceId = request.InvoiceId,
                Amount = invoice.Total,
                Description = $"Payment for Invoice #{invoice.InvoiceNumber}",
                IdempotencyKey = request.IdempotencyKey
            },
            cancellationToken);

        if (!chargeResult.Success ||
            chargeResult.ResultObject == null ||
            !chargeResult.ResultObject.Success ||
            chargeResult.ResultObject.Status != PaymentResultStatus.Completed)
        {
            var errorMessage = chargeResult.ResultObject?.ErrorMessage
                ?? chargeResult.Messages
                    .Where(m => m.ResultMessageType == Core.Shared.Models.Enums.ResultMessageType.Error)
                    .Select(m => m.Message)
                    .FirstOrDefault()
                ?? "Payment processing failed.";

            logger.LogWarning(
                "Saved payment method charge failed for invoice {InvoiceId} with method {MethodId}: {Error} (Status={Status})",
                request.InvoiceId,
                request.SavedPaymentMethodId,
                errorMessage,
                chargeResult.ResultObject?.Status);

            return CheckoutApiResult.Ok(new ProcessPaymentResultDto
            {
                Success = false,
                InvoiceId = request.InvoiceId,
                ErrorMessage = errorMessage
            });
        }

        var paymentResult = chargeResult.ResultObject;
        var transactionId = paymentResult.TransactionId;
        if (string.IsNullOrWhiteSpace(transactionId))
        {
            var idempotencyKey = request.InvoiceId + ":" + request.SavedPaymentMethodId + ":" +
                (request.IdempotencyKey ?? string.Empty);
            var hashBytes = System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(idempotencyKey));
            transactionId = "saved_" + Convert.ToHexString(hashBytes)[..16].ToLowerInvariant();
        }

        var recordedAmount = paymentResult.Amount.HasValue && paymentResult.Amount.Value > 0m
            ? paymentResult.Amount.Value
            : invoice.Total;
        var hasSettlementData = !string.IsNullOrWhiteSpace(paymentResult.SettlementCurrency) ||
                                paymentResult.SettlementExchangeRate.HasValue ||
                                paymentResult.SettlementAmount.HasValue;

        var recordResult = await paymentService.RecordPaymentAsync(
            new RecordPaymentParameters
            {
                InvoiceId = request.InvoiceId,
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

        if (!recordResult.Success || recordResult.ResultObject == null)
        {
            logger.LogError(
                "Saved payment succeeded but failed to record for invoice {InvoiceId}: {Error}",
                request.InvoiceId,
                recordResult.Messages.FirstOrDefault()?.Message ?? "Unknown error");

            return CheckoutApiResult.Ok(new ProcessPaymentResultDto
            {
                Success = false,
                InvoiceId = request.InvoiceId,
                ErrorMessage = "Payment was processed but failed to record. Please contact support."
            });
        }

        logger.LogInformation(
            "Payment processed successfully using saved method {MethodId} for invoice {InvoiceId}, TransactionId: {TransactionId}",
            request.SavedPaymentMethodId,
            request.InvoiceId,
            transactionId);

        await invoiceService.PublishDeferredInvoiceNotificationsAsync(request.InvoiceId, cancellationToken);
        guardService.SetConfirmationToken(request.InvoiceId);
        guardService.ClearBasketCookieAndSession();

        var redirectUrl = await guardService.ResolvePostPurchaseRedirectAsync(
            request.InvoiceId,
            savedMethod.ProviderAlias,
            request.SavedPaymentMethodId,
            cancellationToken);

        return CheckoutApiResult.Ok(new ProcessPaymentResultDto
        {
            Success = true,
            InvoiceId = request.InvoiceId,
            TransactionId = transactionId,
            RedirectUrl = redirectUrl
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
