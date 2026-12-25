using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Reporting.Services.Parameters;
using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Tests.Checkout;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting;

/// <summary>
/// What happens after checkout to an invoice that holds prices with and without tax: the payment provider's lines,
/// refunds of returned items and the reports all follow what was charged.
/// Two list products cost 240 with 20% VAT and one store product costs 105 with 5% VAT.
/// </summary>
[Collection("Integration Tests")]
public class MixedTaxBasisInvoiceTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData(true, false, null)]
    [InlineData(false, true, null)]
    [InlineData(true, false, MixedTaxBasisStore.PercentageCode)]
    [InlineData(false, true, MixedTaxBasisStore.PercentageCode)]
    [InlineData(true, false, MixedTaxBasisStore.BuyXGetYCode)]
    [InlineData(false, true, MixedTaxBasisStore.BuyXGetYCode)]
    public async Task PaymentProviderLines_AddUpToTheInvoice(bool storePricesIncludeTax, bool listPricesIncludeTax, string? code)
    {
        using var store = await CreateStoreAsync(storePricesIncludeTax, listPricesIncludeTax, delivery: 12m);
        var invoice = await store.CheckOutAsync(await store.FillBasketAsync(store.Buyer, 2, 1, code, delivery: 12m));
        PaymentRequest? sent = null;
        var gateway = new Mock<IPaymentProvider>();
        gateway.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = "gateway", DisplayName = "Gateway" });
        gateway.Setup(p => p.GetAvailablePaymentMethods()).Returns([new PaymentMethodDefinition { Alias = "cards", DisplayName = "Card", IntegrationType = PaymentIntegrationType.Redirect }]);
        gateway.Setup(p => p.CreatePaymentSessionAsync(It.IsAny<PaymentRequest>(), It.IsAny<CancellationToken>()))
            .Callback((PaymentRequest request, CancellationToken _) => sent = request)
            .ReturnsAsync(PaymentSessionResult.Redirect("https://example.com/pay", "session"));
        fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync("gateway", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(gateway.Object, new PaymentProviderSetting { ProviderAlias = "gateway", DisplayName = "Gateway", IsEnabled = true }));

        var session = await fixture.GetService<IPaymentService>().CreatePaymentSessionAsync(new CreatePaymentSessionParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "gateway",
            MethodAlias = "cards",
            ReturnUrl = "https://example.com/return",
            CancelUrl = "https://example.com/cancel"
        });

        session.Success.ShouldBeTrue(session.ErrorMessage);
        sent!.OrderLines.ShouldNotBeNull();
        sent.OrderLines.Sum(l => l.TotalAmount).ShouldBe(invoice.Total);
        sent.OrderLines.Sum(l => l.TaxAmount).ShouldBe(invoice.Tax);
        var listLine = sent.OrderLines.Single(l => l.Sku == store.ListProduct.Sku);
        (listLine.TotalAmount, listLine.TaxAmount).ShouldBe((240m, 40m));
        var storeLine = sent.OrderLines.Single(l => l.Sku == store.StoreProduct.Sku);
        (storeLine.TotalAmount, storeLine.TaxAmount).ShouldBe((105m, 5m));
    }

    [Theory]
    [InlineData(true, false, false, null, 120, 105)]
    [InlineData(false, true, false, null, 120, 105)]
    [InlineData(true, false, true, null, 100, 100)]
    [InlineData(false, true, true, null, 100, 100)]
    [InlineData(true, false, false, MixedTaxBasisStore.PercentageCode, 108, 94.5)]
    [InlineData(false, true, false, MixedTaxBasisStore.PercentageCode, 108, 94.5)]
    public async Task ReturnedItems_AreRefundedWhatWasPaid(
        bool storePricesIncludeTax,
        bool listPricesIncludeTax,
        bool isExempt,
        string? code,
        decimal expectedListRefund,
        decimal expectedStoreRefund)
    {
        using var store = await CreateStoreAsync(storePricesIncludeTax, listPricesIncludeTax);
        var invoice = await store.CheckOutAsync(await store.FillBasketAsync(isExempt ? store.ExemptBuyer : store.Buyer, 2, 1, code));
        await PayAndCompleteAsync(invoice);

        var eligibility = await fixture.GetService<IReturnService>().GetReturnEligibilityAsync(invoice.Id);

        eligibility.IsEligible.ShouldBeTrue(eligibility.IneligibleReason);
        var listLine = eligibility.LineItems.Single(li => li.ProductId == store.ListProduct.Id);
        var storeLine = eligibility.LineItems.Single(li => li.ProductId == store.StoreProduct.Id);
        listLine.EffectiveRefundableUnitAmount.ShouldBe(expectedListRefund);
        storeLine.EffectiveRefundableUnitAmount.ShouldBe(expectedStoreRefund);
        ((listLine.EffectiveRefundableUnitAmount * 2) + storeLine.EffectiveRefundableUnitAmount).ShouldBe(invoice.Total);
    }

    /// <summary>
    /// The buy-X-get-Y cases are controls: the store product is free, so only one kind of price is left to report.
    /// </summary>
    [Theory]
    [InlineData(true, false, null, 200, 100)]
    [InlineData(false, true, null, 200, 100)]
    [InlineData(true, false, MixedTaxBasisStore.PercentageCode, 180, 90)]
    [InlineData(false, true, MixedTaxBasisStore.PercentageCode, 180, 90)]
    [InlineData(true, false, MixedTaxBasisStore.BuyXGetYCode, 200, 0)]
    [InlineData(false, true, MixedTaxBasisStore.BuyXGetYCode, 200, 0)]
    public async Task Reports_ShowNetSalesPerRateAndProduct(bool storePricesIncludeTax, bool listPricesIncludeTax, string? code, decimal expectedListNet, decimal expectedStoreNet)
    {
        using var store = await CreateStoreAsync(storePricesIncludeTax, listPricesIncludeTax);
        var invoice = await store.CheckOutAsync(await store.FillBasketAsync(store.Buyer, 2, 1, code));
        await PayAndCompleteAsync(invoice);
        var reports = fixture.GetService<IFinancialReportingService>();
        var (start, end) = (DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1));

        var tax = await reports.GetTaxLiabilityReportAsync(new TaxLiabilityReportParameters { StartDate = start, EndDate = end });
        tax.TotalTaxCollected.ShouldBe(invoice.Tax);
        tax.TotalNetSales.ShouldBe(expectedListNet + expectedStoreNet);
        var standardRate = tax.Items.Single(r => r.TaxRate == 20m);
        (standardRate.NetSales, standardRate.TaxCollected).ShouldBe((expectedListNet, expectedListNet * 0.2m));

        var products = await reports.GetProductPerformanceReportAsync(new ProductPerformanceReportParameters { StartDate = start, EndDate = end });
        products.Items.Single(r => r.ProductId == store.ListProduct.Id).NetRevenue.ShouldBe(expectedListNet);
        products.Items.Single(r => r.ProductId == store.StoreProduct.Id).NetRevenue.ShouldBe(expectedStoreNet);
        products.TotalNetRevenue.ShouldBe(expectedListNet + expectedStoreNet);

        invoice.Tax.ShouldBe((expectedListNet * 0.2m) + (expectedStoreNet * 0.05m));
        tax.Items.Where(r => r.TaxRate == 5m).Sum(r => r.NetSales).ShouldBe(expectedStoreNet);
    }

    private Task<MixedTaxBasisStore> CreateStoreAsync(bool storePricesIncludeTax, bool listPricesIncludeTax, decimal delivery = 0m) =>
        MixedTaxBasisStore.CreateAsync(
            fixture,
            "GBP",
            storePricesIncludeTax,
            listPricesIncludeTax,
            listPrice: listPricesIncludeTax ? 120m : 100m,
            storePrice: storePricesIncludeTax ? 105m : 100m,
            delivery: delivery);

    private async Task PayAndCompleteAsync(Invoice invoice)
    {
        var paid = await fixture.GetService<IPaymentService>().RecordManualPaymentAsync(new RecordManualPaymentParameters
        {
            InvoiceId = invoice.Id,
            Amount = invoice.Total,
            PaymentMethod = "Bank transfer"
        });
        paid.Success.ShouldBeTrue(string.Join("; ", paid.Messages.Select(m => m.Message)));
        await using var db = fixture.CreateDbContext();
        foreach (var order in await db.Orders.Where(o => o.InvoiceId == invoice.Id).ToListAsync())
        {
            order.Status = OrderStatus.Completed;
            order.CompletedDate = DateTime.UtcNow;
        }

        await db.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
    }
}
