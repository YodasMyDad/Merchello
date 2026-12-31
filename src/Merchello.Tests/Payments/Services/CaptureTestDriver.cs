using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Moq;
using Shouldly;

namespace Merchello.Tests.Payments.Services;

/// <summary>An invoice with an authorised payment at a provider of the test.</summary>
internal static class CaptureTestDriver
{
    internal static void Use(ServiceTestFixture fixture, PaymentProviderBase provider) =>
        fixture.PaymentProviderManagerMock.Setup(m => m.GetProviderAsync("slow", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(provider, new PaymentProviderSetting { ProviderAlias = "slow", IsEnabled = true }));

    internal static async Task<(Invoice, Payment)> AuthorizeAsync(ServiceTestFixture fixture, decimal amount)
    {
        var data = fixture.CreateDataBuilder();
        var invoice = data.CreateInvoice("capture@example.com", total: amount);
        await data.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        var result = await fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id, ProviderAlias = "slow", TransactionId = "auth_1", Amount = amount, CurrencyCode = invoice.CurrencyCode, CaptureStatus = PaymentCaptureStatus.Authorized
        });
        result.Success.ShouldBeTrue(Text(result));
        return (invoice, result.ResultObject!);
    }

    internal static string Text<T>(CrudResult<T> result) => string.Join(" ", result.Messages.Select(m => m.Message));
}
