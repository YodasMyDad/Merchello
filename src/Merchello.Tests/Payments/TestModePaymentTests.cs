using Merchello.Core.Accounting.Models;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// A payment with a test card looks like any other payment. Staff see on the order that no real money may have come in.
/// </summary>
[Collection("Integration Tests")]
public class TestModePaymentTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData("klarna", true, null, true)]
    [InlineData("klarna", false, null, false)]
    [InlineData("stripe", true, """{"secretKey":"sk_test_1"}""", true)]
    [InlineData("stripe", true, """{"secretKey":"sk_live_1"}""", false)] // Stripe goes by the key. Older versions saved this.
    [InlineData("stripe", false, """{"secretKey":"sk_test_1"}""", true)]
    public async Task PaymentTakenInTestMode_IsMarkedOnTheOrder(string providerAlias, bool isTestMode, string? configuration, bool isMarked)
    {
        var invoice = await CreateInvoiceAsync();
        UseGateway(providerAlias, isTestMode, configuration);

        await RecordAsync(invoice, providerAlias, "payment-1");
        UseGateway(providerAlias, !isTestMode, null);
        await RecordAsync(invoice, providerAlias, "payment-1"); // Sent again after the merchant went live

        (await ReferencesAsync(invoice)).ShouldBe(isMarked ? ["payment-1"] : []);
    }

    [Fact]
    public async Task OnlyTheTestPaymentIsMarked()
    {
        var invoice = await CreateInvoiceAsync();
        UseGateway("klarna", isTestMode: true, null);
        await RecordAsync(invoice, "klarna", "payment-1", 40m);
        UseGateway("klarna", isTestMode: false, null);
        await RecordAsync(invoice, "klarna", "payment-2", 60m);

        (await ReferencesAsync(invoice)).ShouldBe(["payment-1"]);
    }

    [Theory]
    [InlineData("manual")]
    [InlineData("cash-on-delivery")]
    public async Task ProviderWithoutAnAccount_HasNoTestMode(string providerAlias)
    {
        var invoice = await CreateInvoiceAsync();
        UseGateway(providerAlias, isTestMode: true, null, hasAccount: false); // The default of every provider

        await RecordAsync(invoice, providerAlias, "payment-1");

        (await ReferencesAsync(invoice)).ShouldBeEmpty();
    }

    [Fact]
    public async Task PaymentThatWasVoided_NeedsNoWarning()
    {
        var invoice = await CreateInvoiceAsync();
        UseGateway("klarna", isTestMode: true, null);
        await RecordAsync(invoice, "klarna", "payment-1");
        await using (var db = fixture.CreateDbContext())
        {
            await db.Payments.Where(p => p.InvoiceId == invoice.Id).ExecuteUpdateAsync(s => s.SetProperty(p => p.PaymentSuccess, false));
        }

        (await ReferencesAsync(invoice)).ShouldBeEmpty();
    }

    [Fact]
    public async Task SettingsThatCannotBeRead_NeverStopThePayment()
    {
        var invoice = await CreateInvoiceAsync();
        fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync("klarna", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("settings"));

        await RecordAsync(invoice, "klarna", "payment-1");

        (await ReferencesAsync(invoice)).ShouldBeEmpty();
    }

    private void UseGateway(string alias, bool isTestMode, string? configuration, bool hasAccount = true)
    {
        var gateway = new Mock<IPaymentProvider>();
        gateway.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = alias, DisplayName = alias });
        gateway.Setup(p => p.GetAvailablePaymentMethods()).Returns([]);
        gateway
            .Setup(p => p.GetConfigurationFieldsAsync(It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
                hasAccount ? [new ProviderConfigurationField { Key = "secretKey", Label = "Key", FieldType = ConfigurationFieldType.Password }] : []));
        fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync(alias, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(gateway.Object, new PaymentProviderSetting
            {
                ProviderAlias = alias,
                IsEnabled = true,
                IsTestMode = isTestMode,
                Configuration = configuration
            }));
    }

    private async Task<Invoice> CreateInvoiceAsync()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var builder = fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: 100m);
        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        return invoice;
    }

    private async Task RecordAsync(Invoice invoice, string providerAlias, string transactionId, decimal amount = 100m)
    {
        var result = await fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = providerAlias,
            TransactionId = transactionId,
            Amount = amount,
            CurrencyCode = invoice.CurrencyCode
        });
        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<List<string>> ReferencesAsync(Invoice invoice)
    {
        await using var db = fixture.CreateDbContext();
        var stored = await db.Invoices.AsNoTracking().Include(i => i.Payments).Include(i => i.Orders).SingleAsync(i => i.Id == invoice.Id);
        var mapper = new OrdersDtoMapper(
            fixture.GetService<IPaymentService>(),
            fixture.GetService<ICurrencyService>(),
            fixture.GetService<ILocalityCatalog>(),
            fixture.GetService<IFulfilmentService>(),
            fixture.GetService<IWarehouseService>());
        return (await mapper.MapToDetailAsync(stored, [], [])).TestModePaymentReferences;
    }
}
