using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Shared.Providers;

namespace Merchello.Tests.Payments.Providers;

/// <summary>
/// A provider that works without settings, but whose developer never said that its only field is optional.
/// </summary>
internal class OtherPackagePaymentProvider : PaymentProviderBase
{
    public const string Alias = "other-package-invoice";

    public override PaymentProviderMetadata Metadata => new() { Alias = Alias, DisplayName = "Other package invoice" };

    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
            [new() { Key = "note", Label = "Note on the invoice", FieldType = ConfigurationFieldType.Text }]);

    public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() =>
        [new() { Alias = "invoice", DisplayName = "Invoice", IntegrationType = PaymentIntegrationType.DirectForm }];

    public override Task<PaymentSessionResult> CreatePaymentSessionAsync(PaymentRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(PaymentSessionResult.DirectForm([], "session"));

    public override Task<PaymentResult> ProcessPaymentAsync(ProcessPaymentRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(PaymentResult.Completed("transaction", request.Amount ?? 0));
}
