using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// The gateway charges an invoice in the currency of that invoice. The currency is never guessed.
/// </summary>
[Collection("Integration Tests")]
public class PaymentCurrencyTests : IClassFixture<ServiceTestFixture>
{
    private const string ProviderAlias = "gateway";

    private readonly ServiceTestFixture _fixture;
    private readonly IPaymentService _payments;
    private readonly List<ProcessPaymentRequest> _charges = [];

    public PaymentCurrencyTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _payments = fixture.GetService<IPaymentService>();

        var gateway = new Mock<IPaymentProvider>();
        gateway.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = ProviderAlias, DisplayName = "Gateway" });
        gateway.Setup(p => p.GetAvailablePaymentMethods()).Returns([]);
        gateway
            .Setup(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessPaymentRequest request, CancellationToken _) =>
            {
                _charges.Add(request);
                return PaymentResult.Completed($"tx-{_charges.Count}", request.Amount ?? 0m);
            });
        _fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync(ProviderAlias, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                gateway.Object,
                new PaymentProviderSetting { ProviderAlias = ProviderAlias, IsEnabled = true }));
    }

    [Theory]
    [InlineData(null)] // A caller from before the currency was required
    [InlineData("")]
    [InlineData("GBP")]
    [InlineData("gbp")]
    public async Task TheGatewayHearsTheCurrencyOfTheInvoice(string? currency)
    {
        var invoice = await CreateInvoiceAsync("GBP");

        var result = await PayAsync(invoice.Id, currency);

        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        var charge = _charges.ShouldHaveSingleItem();
        charge.CurrencyCode.ShouldBe("GBP");
        charge.Amount.ShouldBe(invoice.Total);
        charge.CustomerEmail.ShouldBe("jane@example.com");
    }

    [Fact]
    public async Task AnotherCurrencyThanTheInvoice_IsRefusedBeforeTheCharge()
    {
        var invoice = await CreateInvoiceAsync("GBP");

        var result = await PayAsync(invoice.Id, "USD");

        result.Success.ShouldBeFalse();
        result.ResultObject.ShouldBeNull("nothing was sent to the gateway, so this is no answer of the gateway");
        result.Messages.ShouldContain(m => m.Message!.Contains("USD") && m.Message.Contains("GBP"));
        _charges.ShouldBeEmpty();
        await ShouldStillBePayableAsync(invoice.Id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("USD")]
    public async Task InvoiceWithoutACurrency_IsRefusedBeforeTheCharge(string? currency)
    {
        var invoice = await CreateInvoiceAsync("");

        var result = await PayAsync(invoice.Id, currency);

        result.Success.ShouldBeFalse();
        _charges.ShouldBeEmpty();
    }

    [Fact]
    public async Task PaymentWithoutAnInvoice_NeedsACurrency()
    {
        (await PayAsync(Guid.Empty, null)).Success.ShouldBeFalse();
        _charges.ShouldBeEmpty();
    }

    /// <summary>After the customer came back from the gateway the money may have moved, so this is no decline.</summary>
    [Fact]
    public async Task ConfirmationInAnotherCurrency_IsUnclearAndNotADecline()
    {
        var invoice = await CreateInvoiceAsync("GBP");

        var result = await PayAsync(invoice.Id, "USD", isConfirmation: true);

        result.Success.ShouldBeFalse();
        result.ResultObject!.PaymentResult!.IsTransientFailure.ShouldBeTrue();
        _charges.ShouldBeEmpty();
    }

    private Task<CrudResult<Payment>> PayAsync(Guid invoiceId, string? currency, bool isConfirmation = false) =>
        _payments.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = ProviderAlias,
            Amount = 100m,
            CurrencyCode = currency,
            CustomerEmail = "jane@example.com",
            IdempotencyKey = Guid.NewGuid().ToString("N"),
            IsConfirmation = isConfirmation
        });

    private async Task<Invoice> CreateInvoiceAsync(string currency)
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: 100m);
        invoice.CurrencyCode = currency;
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return invoice;
    }

    private async Task ShouldStillBePayableAsync(Guid invoiceId)
    {
        await using var db = _fixture.CreateDbContext();
        (await db.Payments.AnyAsync(p => p.InvoiceId == invoiceId)).ShouldBeFalse();
        (await PayAsync(invoiceId, "GBP")).Success.ShouldBeTrue("the refused payment must not block the next one");
    }
}
