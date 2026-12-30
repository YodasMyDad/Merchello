using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Reporting.Services.Parameters;
using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// Follows generated baskets with both kinds of price from checkout to the reports. The expected amounts come from
/// <see cref="ExpectedMixedBasket"/>, so every step is compared with the right answer and not only with the step before.
/// </summary>
[Collection("Integration Tests")]
public class GeneratedMixedBasketTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private const int BasketsPerSeed = 12;

    [Theory]
    [InlineData("GBP", 11)]
    [InlineData("GBP", 12)]
    [InlineData("GBP", 13)]
    [InlineData("JPY", 21)]
    [InlineData("JPY", 22)]
    [InlineData("JPY", 23)]
    [InlineData("KWD", 31)]
    [InlineData("KWD", 32)]
    [InlineData("KWD", 33)]
    public async Task EveryStep_AgreesWithTheExpectedAmounts(string currency, int seed)
    {
        var random = new Random(seed);
        var currencyService = fixture.GetService<ICurrencyService>();
        var decimals = currencyService.GetDecimalPlaces(currency);
        var unit = currencyService.FromMinorUnits(1, currency);
        for (var i = 0; i < BasketsPerSeed; i++)
        {
            var isStoreGross = random.Next(2) == 0;
            var (listPrice, storePrice) = (random.Next(100, 20000) * unit, random.Next(100, 20000) * unit);
            var (listQuantity, storeQuantity) = (random.Next(1, 8), random.Next(1, 8));
            var fixedDiscount = random.Next(1, 90) * unit;
            var delivery = random.Next(2) == 0 ? 0m : random.Next(100, 900) * unit;
            var isShippingGross = random.Next(2) == 0;
            var isExempt = random.Next(4) == 0;
            var code = random.Next(3) switch { 0 => null, 1 => MixedTaxBasisStore.PercentageCode, _ => MixedTaxBasisStore.FixedCode };
            var name = $"{currency} basket {i}: store {storeQuantity}x{storePrice} gross={isStoreGross}, list {listQuantity}x{listPrice}, {code} {fixedDiscount}, delivery {delivery} gross={isShippingGross}, exempt={isExempt}";
            using var store = await MixedTaxBasisStore.CreateAsync(fixture, currency, isStoreGross, !isStoreGross, listPrice, storePrice, fixedDiscount, delivery);
            store.SetShippingPricesIncludeTax(isShippingGross);

            var goods = new ExpectedMixedBasket(decimals)
                .Add(store.ListProduct.Id, listPrice, listQuantity, !isStoreGross, 20m)
                .Add(store.StoreProduct.Id, storePrice, storeQuantity, isStoreGross, 5m)
                .Calculate(
                    orderPercentage: code == MixedTaxBasisStore.PercentageCode ? 10m : 0m,
                    orderAmount: code == MixedTaxBasisStore.FixedCode ? fixedDiscount : 0m);
            var deliveryTax = isShippingGross ? delivery - Round(delivery / 1.2m) : Round(delivery * 0.2m);
            var deliveryWithTax = isShippingGross ? delivery : delivery + deliveryTax;

            // Basket.
            var basket = await store.FillBasketAsync(isExempt ? store.ExemptBuyer : store.Buyer, listQuantity, storeQuantity, code, delivery);
            await store.SaveAsync(basket);
            basket.SubTotal.ShouldBe(goods.SubTotal, name);
            basket.Discount.ShouldBe(goods.SubTotal - goods.Total, name);
            if (isExempt)
            {
                basket.Tax.ShouldBe(0m, name);
                basket.Total.ShouldBe(goods.Total - goods.Tax + deliveryWithTax - deliveryTax, goods.TaxTolerance, name);
            }
            else
            {
                basket.Total.ShouldBe(goods.Total + deliveryWithTax, name);
                basket.Tax.ShouldBe(goods.Tax + deliveryTax, goods.TaxTolerance, name);
            }

            // Invoice, which the unchanged basket finds again and may pay.
            var invoice = await store.CheckOutAsync(basket);
            var charged = Amounts(invoice);
            charged.ShouldBe((basket.Total, basket.Tax, basket.SubTotal, basket.Discount, basket.AdjustedSubTotal), name);
            (await fixture.GetService<IInvoiceService>().GetUnpaidInvoiceForBasketAsync(basket.Id)).ShouldNotBeNull().Id.ShouldBe(invoice.Id, name);
            basket.DateUpdated = invoice.DateCreated.AddMinutes(1);
            CheckoutInvoicePricingParityHelper.ValidateBasketInvoiceJurisdictionAndTotalsParity(invoice, basket).ShouldBeNull(name);

            // An edit that changes no price, then a product with the other kind of price added and removed again.
            await EditAsync(invoice.Id, new EditInvoiceDto { EditReason = "Note" }, name);
            Amounts(await LoadAsync(invoice.Id)).ShouldBe(charged, name);
            var product = random.Next(2) == 0 ? store.ListProduct : store.StoreProduct;
            await EditAsync(invoice.Id, new EditInvoiceDto
            {
                EditReason = "Add",
                ProductsToAdd = [new AddProductToOrderDto { ProductId = product.Id, Quantity = random.Next(1, 4), WarehouseId = store.Warehouse.Id, ShippingOptionId = store.Delivery.Id }]
            }, name);
            var added = (await LoadAsync(invoice.Id)).Orders!.SelectMany(o => o.LineItems!)
                .Single(l => l.LineItemType == LineItemType.Product && invoice.Orders!.SelectMany(o => o.LineItems!).All(known => known.Id != l.Id));
            await EditAsync(invoice.Id, new EditInvoiceDto { EditReason = "Remove", RemovedLineItems = [new RemoveLineItemDto { Id = added.Id }] }, name);
            var restored = await LoadAsync(invoice.Id);
            Amounts(restored).ShouldBe(charged, name);

            // Payment gateway and tax provider.
            // (A gateway gets the amount without lines when the lines do not add up. That happens with every kind of
            // price, for exempt buyers and when tax is added to delivery in a currency without decimals.)
            var gatewayLines = await SendToGatewayAsync(invoice.Id);
            if (!isExempt && (delivery == 0m || isShippingGross))
            {
                gatewayLines.ShouldNotBeNull(name);
                gatewayLines.Sum(l => l.TaxAmount).ShouldBe(charged.Tax, goods.TaxTolerance, name);
            }

            (gatewayLines?.Sum(l => l.TotalAmount) ?? charged.Total).ShouldBe(charged.Total, name);
            var taxLines = LineItemTaxCalculationExtensions.BuildDiscountedTaxableLineItems(
                restored.Orders!.SelectMany(o => o.LineItems!), currencyService, currency, restored.PricesIncludeTax);
            var goodsFromTaxLines = taxLines.Sum(l =>
            {
                var amount = Round(l.Amount * l.Quantity);
                return l.PricesIncludeTax == true ? amount : amount + Round(amount * (l.Sku == store.ListProduct.Sku ? 0.2m : 0.05m));
            });
            goodsFromTaxLines.ShouldBe(goods.Total, name);

            // Refund of everything, and the reports.
            await PayAndCompleteAsync(invoice);
            var returns = await fixture.GetService<IReturnService>().GetReturnEligibilityAsync(invoice.Id);
            returns.LineItems.Sum(l => l.NetLineTotal).ShouldBe(charged.AdjustedSubTotal, name);
            var reports = fixture.GetService<IFinancialReportingService>();
            var (start, end) = (DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1));
            var tax = await reports.GetTaxLiabilityReportAsync(new TaxLiabilityReportParameters { StartDate = start, EndDate = end });
            tax.TotalTaxCollected.ShouldBe(charged.Tax, name);
            var products = await reports.GetProductPerformanceReportAsync(new ProductPerformanceReportParameters { StartDate = start, EndDate = end });
            products.TotalNetRevenue.ShouldBe(goods.Total - goods.Tax, goods.TaxTolerance, name);
        }

        decimal Round(decimal amount) => Math.Round(amount, decimals, MidpointRounding.AwayFromZero);
    }

    private static (decimal Total, decimal Tax, decimal SubTotal, decimal Discount, decimal AdjustedSubTotal) Amounts(Invoice invoice) =>
        (invoice.Total, invoice.Tax, invoice.SubTotal, invoice.Discount, invoice.AdjustedSubTotal);

    /// <summary>Saves an edit and checks that staff were shown the amounts that are saved.</summary>
    private async Task EditAsync(Guid invoiceId, EditInvoiceDto request, string name)
    {
        var edits = fixture.GetService<IInvoiceEditService>();
        var preview = await edits.PreviewInvoiceEditAsync(invoiceId, request);
        var result = await edits.EditInvoiceAsync(new EditInvoiceParameters { InvoiceId = invoiceId, AuthorId = Guid.NewGuid(), AuthorName = "Staff", Request = request });
        result.Success.ShouldBeTrue(result.ErrorMessage);
        fixture.DbContext.ChangeTracker.Clear();
        var saved = await LoadAsync(invoiceId);
        (preview!.Total, preview.Tax, preview.SubTotal, preview.AdjustedSubTotal)
            .ShouldBe((saved.Total, saved.Tax, saved.SubTotal, saved.AdjustedSubTotal), $"{request.EditReason}: {name}");
    }

    private async Task<Invoice> LoadAsync(Guid invoiceId)
    {
        await using var db = fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().Include(i => i.Orders)!.ThenInclude(o => o.LineItems).SingleAsync(i => i.Id == invoiceId);
    }

    private async Task<IReadOnlyList<PaymentRequestLineItem>?> SendToGatewayAsync(Guid invoiceId)
    {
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
            InvoiceId = invoiceId,
            ProviderAlias = "gateway",
            MethodAlias = "cards",
            ReturnUrl = "https://example.com/return",
            CancelUrl = "https://example.com/cancel"
        });
        session.Success.ShouldBeTrue(session.ErrorMessage);
        return sent!.OrderLines;
    }

    private async Task PayAndCompleteAsync(Invoice invoice)
    {
        var paid = await fixture.GetService<IPaymentService>().RecordManualPaymentAsync(
            new RecordManualPaymentParameters { InvoiceId = invoice.Id, Amount = invoice.Total, PaymentMethod = "Bank transfer" });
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
