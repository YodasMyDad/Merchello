using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// Tax rounded per line can differ from tax rounded once by the smallest unit of the currency. That is a rounding line,
/// also when that unit is one yen, and no reason to hide the basket from the gateway.
/// </summary>
[Collection("Integration Tests")]
public class OrderLineRoundingTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData("JPY", 105, 231, true)]       // Per line: 105 + 10.5 -> 116, twice 232
    [InlineData("JPY", 105, 229, false)]      // Three yen is no rounding
    [InlineData("USD", 10.05, 22.11, true)]   // Per line: 11.06, twice 22.12
    [InlineData("USD", 10.05, 22.00, false)]
    public async Task RoundingDifference_IsSentAsItsOwnLine(string currency, decimal price, decimal total, bool isSent)
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var builder = fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "JP");
        var invoice = builder.CreateInvoice(total: total);
        invoice.CurrencyCode = currency;
        invoice.StoreCurrencyCode = currency;
        invoice.SubTotal = price * 2;
        invoice.Tax = total - (price * 2);
        invoice.Total = total;
        var order = builder.CreateOrder(invoice, warehouse, builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m), OrderStatus.Pending);
        order.ShippingCost = 0m;
        builder.CreateLineItem(order, name: "Tea", quantity: 1, amount: price, isTaxable: true, taxRate: 10m);
        builder.CreateLineItem(order, name: "Cup", quantity: 1, amount: price, isTaxable: true, taxRate: 10m);
        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();

        PaymentRequest? sent = null;
        var gateway = new Mock<IPaymentProvider>();
        gateway.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = "klarna", DisplayName = "Klarna" });
        gateway.Setup(p => p.GetAvailablePaymentMethods()).Returns([]);
        gateway
            .Setup(p => p.CreatePaymentSessionAsync(It.IsAny<PaymentRequest>(), It.IsAny<CancellationToken>()))
            .Callback<PaymentRequest, CancellationToken>((request, _) => sent = request)
            .ReturnsAsync(PaymentSessionResult.Redirect("https://gateway.test/page", "session-1"));
        fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync("klarna", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                gateway.Object,
                new PaymentProviderSetting { ProviderAlias = "klarna", IsEnabled = true }));

        var session = await fixture.GetService<IPaymentService>().CreatePaymentSessionAsync(new CreatePaymentSessionParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "klarna",
            ReturnUrl = "https://shop.test/return",
            CancelUrl = "https://shop.test/cancel"
        });

        session.Success.ShouldBeTrue(session.ErrorMessage);
        var lines = sent.ShouldNotBeNull().OrderLines;
        (lines != null).ShouldBe(isSent);
        lines?.Sum(l => l.TotalAmount).ShouldBe(total);
    }
}
