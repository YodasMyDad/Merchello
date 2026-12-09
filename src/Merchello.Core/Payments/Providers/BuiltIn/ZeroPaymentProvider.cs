using Merchello.Core.Payments.Models;
using Merchello.Core.Shared.Providers;

namespace Merchello.Core.Payments.Providers.BuiltIn;

/// <summary>
/// Internal built-in payment provider for zero-value ($0.00) orders
/// (e.g., 100%-discounted orders, free digital products, or gift-card-covered orders).
/// Never displayed in checkout when basket total is greater than zero.
/// </summary>
public class ZeroPaymentProvider : PaymentProviderBase
{
    public override PaymentProviderMetadata Metadata => new()
    {
        Alias = Constants.PaymentProviders.Aliases.Zero,
        DisplayName = "No Payment Required",
        Icon = Constants.PaymentProviders.Icons.Wallet,
        Description = "Internal provider used automatically when the checkout order total is zero.",
        SupportsRefunds = false,
        SupportsPartialRefunds = false,
        SupportsAuthAndCapture = false,
        RequiresWebhook = false,
        SupportsPaymentLinks = false,
        SupportsVaultedPayments = false
    };

    public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() =>
    [
        new PaymentMethodDefinition
        {
            Alias = Constants.PaymentProviders.Aliases.Zero,
            DisplayName = "No Payment Required",
            Icon = Constants.PaymentProviders.Icons.Wallet,
            Description = "Automatic zero-value order completion (no payment gateway charge).",
            IntegrationType = PaymentIntegrationType.DirectForm,
            IsExpressCheckout = false,
            DefaultSortOrder = 200,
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

        if (request.Amount != 0m)
        {
            return Task.FromResult(PaymentSessionResult.Failed(
                "Zero-value payment provider can only be used for orders with a zero total."));
        }

        return Task.FromResult(new PaymentSessionResult
        {
            Success = true,
            SessionId = $"zero-{request.InvoiceId:N}",
            IntegrationType = PaymentIntegrationType.DirectForm,
            FormFields = [],
            ProviderAlias = Metadata.Alias,
            MethodAlias = Constants.PaymentProviders.Aliases.Zero
        });
    }

    public override Task<PaymentResult> ProcessPaymentAsync(
        ProcessPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.InvoiceId == Guid.Empty)
        {
            return Task.FromResult(PaymentResult.Failed("Invoice ID is required."));
        }

        if (!request.Amount.HasValue || request.Amount.Value != 0m)
        {
            return Task.FromResult(PaymentResult.Failed(
                "Zero-value payment provider can only process orders with a total of 0."));
        }

        return Task.FromResult(PaymentResult.Completed(
            transactionId: $"zero-{request.InvoiceId:N}",
            amount: 0m));
    }
}
