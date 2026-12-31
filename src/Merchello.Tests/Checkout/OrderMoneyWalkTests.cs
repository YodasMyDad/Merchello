using System.Text;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Reporting.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// Random journeys: a basket with discounts is bought, and then staff edit the order and record payments and refunds. After
/// every step the preview must match what was saved, the rows of the order page must add up to the total, and the tax
/// report must have the tax and the net sales of the invoice. A failure prints the whole journey with its seed.
/// </summary>
[Collection("Integration Tests")]
public class OrderMoneyWalkTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>, IDisposable
{
    private const int StepsPerJourney = 14;
    private const string ForeignCurrency = "EUR";
    private const string OtherCountry = "HU";
    private const decimal ExchangeRate = 0.8637m;

    private int _paymentNumber;

    public void Dispose() => fixture.GetService<IOptions<MerchelloSettings>>().Value.EnableCrossBorderDynamicVat = false;

    [Theory]
    [InlineData(1000)]
    [InlineData(2000)]
    [InlineData(3000)]
    public async Task EveryStep_LeavesAnOrderThatAddsUp(int firstSeed)
    {
        var problems = new List<string>();
        for (var i = 0; i < 16; i++)
        {
            problems.AddRange(await WalkAsync(firstSeed + i));
        }

        problems.ShouldBeEmpty();
    }

    /// <summary>A product that staff add costs what it costs in checkout, for every kind of buyer.</summary>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, false)]
    public async Task AddedProduct_CostsWhatCheckoutCharges(bool isExempt, bool isForeign, bool isAbroad)
    {
        var random = new Random(5);
        var problems = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            bool storeGross = isAbroad || random.Next(3) > 0, listGross = random.Next(2) == 0;
            using var store = await CreateStoreAsync(random, storeGross, listGross, isForeign, isAbroad);
            var (first, added) = (random.Next(1, 4), random.Next(1, 4));
            foreach (var isList in new[] { true, false })
            {
                var expected = await BuyAsync(store, isList, first + added);
                var bought = await BuyAsync(store, isList, first);
                var product = isList ? store.ListProduct : store.StoreProduct;
                (await EditAsync(bought.Id, new EditInvoiceDto { EditReason = "Add", ProductsToAdd = [CreateProductToAdd(store, product.Id, added)] })).ShouldBeNull();

                var after = await LoadAsync(bought.Id);

                // Two lines are rounded one by one, so they can cost a little more or less than one line
                if (Math.Abs(after.Total - expected.Total) > 0.03m || Math.Abs(after.Tax - expected.Tax) > 0.03m)
                {
                    problems.Add($"storeGross={storeGross} listGross={listGross} isList={isList} {first}+{added}: edited {after.Total}/{after.Tax}, checkout {expected.Total}/{expected.Tax}");
                }
            }
        }

        problems.ShouldBeEmpty();

        async Task<Invoice> BuyAsync(MixedTaxBasisStore store, bool isList, int quantity)
        {
            var basket = await store.FillBasketAsync(
                isExempt ? store.ExemptBuyer : store.Buyer, isList ? quantity : 1, isList ? 1 : quantity, currency: isForeign ? ForeignCurrency : null);
            if (isAbroad)
            {
                await CalculateAsync(basket, OtherCountry, delivery: 0m);
            }

            return await store.CheckOutAsync(basket);
        }
    }

    private async Task<List<string>> WalkAsync(int seed)
    {
        var random = new Random(seed);
        var problems = new List<string>();
        bool storeGross = random.Next(2) == 0, listGross = random.Next(2) == 0, isExempt = random.Next(4) == 0, isForeign = random.Next(3) == 0;
        var isAbroad = !isExempt && storeGross && random.Next(2) == 0;
        using var store = await CreateStoreAsync(random, storeGross, listGross, isForeign, isAbroad);
        var isDeliveryGross = random.Next(2) == 0;
        store.SetShippingPricesIncludeTax(isDeliveryGross);
        var journey = new StringBuilder($"[{seed} storeGross={storeGross} listGross={listGross} deliveryGross={isDeliveryGross} exempt={isExempt} foreign={isForeign} abroad={isAbroad}] ");

        var id = await BuyWithDiscountsAsync();
        if (random.Next(2) == 0)
        {
            await AddPaymentFeeAsync(id, random.Next(50, 600) / 100m, isTaxable: random.Next(2) == 0 && !isExempt);
            journey.Append("fee; ");
            (await EditAsync(id, new EditInvoiceDto { EditReason = "Fee" })).ShouldBeNull();
        }

        await CheckAsync();
        for (var step = 0; step < StepsPerJourney && problems.Count == 0; step++)
        {
            var before = await LoadAsync(id);
            if (random.Next(10) == 0)
            {
                await PayOrRefundAsync(before, random, journey);
                await CheckAsync();
                continue;
            }

            var request = CreateEdit(before, store, random, step, journey);
            var preview = await fixture.GetService<IInvoiceEditService>().PreviewInvoiceEditAsync(id, request);
            fixture.DbContext.ChangeTracker.Clear();
            if (await EditAsync(id, request) is { } refusal)
            {
                journey.Append($"(refused: {refusal}) ");
                continue;
            }

            var after = await LoadAsync(id);
            Expect("preview", (preview!.Total, preview.Tax, preview.DiscountTotal), (after.Total, after.Tax, after.Discount));
            await CheckAsync();
        }

        return problems;

        void Expect<T>(string what, T actual, T expected)
        {
            if (!EqualityComparer<T>.Default.Equals(actual, expected))
            {
                problems.Add($"{journey} {what}: {actual}, expected {expected}");
            }
        }

        void ExpectAbout(string what, decimal actual, decimal expected, decimal tolerance)
        {
            if (Math.Abs(actual - expected) > tolerance)
            {
                problems.Add($"{journey} {what}: {actual}, expected {expected}");
            }
        }

        async Task<Guid> BuyWithDiscountsAsync()
        {
            for (var n = random.Next(3); n > 0; n--)
            {
                var isForOrder = random.Next(2) == 0;
                (await fixture.GetService<IDiscountService>().CreateAsync(new CreateDiscountParameters
                {
                    Name = $"Promotion {n}",
                    Method = DiscountMethod.Automatic,
                    Category = isForOrder ? DiscountCategory.AmountOffOrder : DiscountCategory.AmountOffProducts,
                    ValueType = DiscountValueType.Percentage,
                    Value = random.Next(1, 30),
                    StartsAt = DateTime.UtcNow.AddMinutes(-5),
                    CanCombineWithOrderDiscounts = true,
                    CanCombineWithProductDiscounts = true,
                    CanCombineWithShippingDiscounts = true,
                    Priority = 100 * n
                })).Success.ShouldBeTrue();
                journey.Append($"promotion on {(isForOrder ? "order" : "products")}; ");
            }

            fixture.DbContext.ChangeTracker.Clear();
            var delivery = random.Next(2) == 0 ? 0m : random.Next(100, 1500) / 100m;
            var country = isAbroad ? OtherCountry : "GB";
            var discounts = fixture.GetService<ICheckoutDiscountService>();
            var basket = await store.FillBasketAsync(
                isExempt ? store.ExemptBuyer : store.Buyer, random.Next(1, 5), random.Next(1, 5), delivery: delivery, currency: isForeign ? ForeignCurrency : null);
            await CalculateAsync(basket, country, delivery);
            await fixture.GetService<ICheckoutService>().SaveBasketAsync(new SaveBasketParameters { Basket = basket });
            basket = await discounts.RefreshAutomaticDiscountsAsync(basket, country) ?? basket;
            if (random.Next(3) == 0)
            {
                var applied = await discounts.ApplyDiscountCodeAsync(basket, PickCode(random), country);
                basket = applied.ResultObject ?? basket;
                journey.Append($"code {applied.Success}; ");
            }

            await CalculateAsync(basket, country, delivery);
            var total = basket.Total;
            basket = await discounts.RefreshAutomaticDiscountsAsync(basket, country) ?? basket;
            Expect("basket after another refresh", basket.Total, total);
            await store.SaveAsync(basket);
            var invoice = await store.CheckOutAsync(basket);
            ExpectAbout("invoice of the basket", isForeign ? invoice.TotalInStoreCurrency ?? 0m : invoice.Total, basket.Total, isForeign ? 0.05m : 0m);
            return invoice.Id;
        }

        async Task CheckAsync()
        {
            var now = await LoadAsync(id);
            var page = await new OrdersDtoMapper(
                    fixture.GetService<IPaymentService>(),
                    fixture.GetService<ICurrencyService>(),
                    fixture.GetService<ILocalityCatalog>(),
                    fixture.GetService<IFulfilmentService>(),
                    fixture.GetService<IWarehouseService>())
                .MapToDetailAsync(now, [], []);
            Expect("rows", page.SubTotal - page.DiscountTotal + page.ShippingCost + (page.PaymentFee ?? 0m) + (now.PricesIncludeTax ? 0m : page.Tax) + page.AdjustmentsAfterTax, now.Total);
            Expect("lines", page.Orders.SelectMany(o => o.LineItems).Sum(l => l.CalculatedTotal + l.ChildLineItems.Sum(c => c.CalculatedTotal)), page.SubTotal);
            Expect("negative amount", now.Total < 0m || now.Tax < 0m, false);
            Expect("tax for an exempt buyer", isExempt && now.Tax != 0m, false);
            if (isForeign)
            {
                var totalInStoreCurrency = now.Total * now.PricingExchangeRate!.Value;
                ExpectAbout("store currency", now.TotalInStoreCurrency ?? 0m, totalInStoreCurrency, 0.03m);
            }

            var payments = now.Payments!.Where(p => p.PaymentSuccess).ToList();
            if (payments.Any(p => p.PaymentType != PaymentType.Payment))
            {
                return; // A refund lowers the figures of the report
            }

            var report = await fixture.GetService<IFinancialReportingService>().GetTaxLiabilityReportAsync(
                new TaxLiabilityReportParameters { StartDate = DateTime.UtcNow.AddDays(-1), EndDate = DateTime.UtcNow.AddDays(1) });
            var tax = now.TaxInStoreCurrency ?? now.Tax;
            ExpectAbout("tax report", report.TotalTaxCollected, tax, 0.02m);
            ExpectAbout("net sales in the tax report", report.TotalNetSales, (now.TotalInStoreCurrency ?? now.Total) - tax, 0.03m);
        }
    }

    private static EditInvoiceDto CreateEdit(Invoice invoice, MixedTaxBasisStore store, Random random, int step, StringBuilder journey)
    {
        // In a fixed order, because the database returns them by their random ids
        var lines = invoice.Orders!.SelectMany(o => o.LineItems!).OrderBy(l => l.Name).ThenBy(l => l.Quantity).ThenBy(l => l.Amount).ToList();
        var goods = lines.Where(l => l.LineItemType is LineItemType.Product or LineItemType.Custom).ToList();
        var line = goods[random.Next(goods.Count)];
        var discount = new LineItemDiscountDto { Type = (DiscountValueType)random.Next(2), Value = random.Next(100, 3000) / 100m, Reason = "Nice" };
        var request = new EditInvoiceDto { EditReason = "Edit" };
        switch (random.Next(10))
        {
            case 0 or 1:
                request.LineItems.Add(new EditLineItemDto { Id = line.Id, Quantity = random.Next(1, 7) });
                journey.Append($"{line.Name} {line.Quantity} to {request.LineItems[0].Quantity}; ");
                break;
            case 2:
                request.LineItems.Add(new EditLineItemDto { Id = line.Id, Discount = discount });
                journey.Append($"{line.Quantity} {line.Name} discount {discount.Type} {discount.Value}; ");
                break;
            case 3:
                request.LineItems.Add(new EditLineItemDto { Id = line.Id, ShouldRemoveDiscount = true, Quantity = line.Quantity + 1 });
                journey.Append($"{line.Quantity} {line.Name} one more without discount; ");
                break;
            case 4:
                request.OrderDiscounts.Add(discount);
                journey.Append($"order discount {discount.Type} {discount.Value}; ");
                break;
            case 5 when lines.FirstOrDefault(l => l.LineItemType == LineItemType.Discount && l.DependantLineItemSku == null) is { } given:
                request.RemovedOrderDiscounts.Add(given.Id);
                journey.Append($"remove {given.Name}; ");
                break;
            case 6:
                var custom = new AddCustomItemDto
                {
                    Name = $"Custom {step}",
                    Sku = $"C{step}",
                    Price = random.Next(100, 9000) / 100m,
                    Quantity = random.Next(1, 4),
                    TaxGroupId = random.Next(2) == 0 ? store.ListProduct.ProductRoot?.TaxGroupId : null,
                    IsPhysicalProduct = false
                };
                request.CustomItems.Add(custom);
                journey.Append($"add {custom.Quantity} {custom.Name} of {custom.Price} taxed={custom.TaxGroupId != null}; ");
                break;
            case 7:
                var product = random.Next(2) == 0 ? store.ListProduct : store.StoreProduct;
                request.ProductsToAdd.Add(CreateProductToAdd(store, product.Id, random.Next(1, 4)));
                journey.Append($"add {request.ProductsToAdd[0].Quantity} {product.Name}; ");
                break;
            case 8 when goods.Count > 1:
                request.RemovedLineItems.Add(new RemoveLineItemDto { Id = line.Id });
                journey.Append($"remove {line.Quantity} {line.Name}; ");
                break;
            case 9 when random.Next(2) == 0:
                request.OrderDiscountCodes.Add(PickCode(random));
                journey.Append($"code {request.OrderDiscountCodes[0]}; ");
                break;
            default:
                request.OrderShippingUpdates.Add(new OrderShippingUpdateDto { OrderId = invoice.Orders!.First().Id, ShippingCost = random.Next(0, 1500) / 100m });
                journey.Append($"delivery {request.OrderShippingUpdates[0].ShippingCost}; ");
                break;
        }

        return request;
    }

    private async Task PayOrRefundAsync(Invoice invoice, Random random, StringBuilder journey)
    {
        var payments = invoice.Payments!.Where(p => p.PaymentSuccess).ToList();
        var paid = payments.FirstOrDefault(p => p.PaymentType == PaymentType.Payment);
        if (paid == null)
        {
            var amount = random.Next(2) == 0 ? invoice.Total : Math.Min(invoice.Total, 5m);
            if (amount > 0m)
            {
                (await fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
                {
                    InvoiceId = invoice.Id,
                    ProviderAlias = "stripe",
                    CurrencyCode = invoice.CurrencyCode,
                    TransactionId = $"pi_{invoice.Id:N}_{_paymentNumber++}",
                    Amount = amount
                })).Success.ShouldBeTrue();
                journey.Append($"pay {amount}; ");
            }
        }
        else if (paid.Amount + payments.Where(p => p.PaymentType != PaymentType.Payment).Sum(p => -Math.Abs(p.Amount)) is var left and > 0m)
        {
            var amount = Math.Min(left, random.Next(100, 5000) / 100m);
            (await fixture.GetService<IPaymentService>().RecordManualRefundAsync(new RecordManualRefundParameters { PaymentId = paid.Id, Amount = amount, Reason = "Refund" }))
                .Success.ShouldBeTrue();
            journey.Append($"refund {amount}; ");
        }

        fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<MixedTaxBasisStore> CreateStoreAsync(Random random, bool storeGross, bool listGross, bool isForeign, bool isAbroad)
    {
        var store = await MixedTaxBasisStore.CreateAsync(
            fixture, "GBP", storeGross, listGross, random.Next(500, 20000) / 100m, random.Next(500, 20000) / 100m, listCurrency: isForeign ? ForeignCurrency : null);
        if (isForeign)
        {
            fixture.SetExchangeRate(ForeignCurrency, "GBP", ExchangeRate);
            fixture.SetExchangeRate("GBP", ForeignCurrency, 1m / ExchangeRate);
        }

        fixture.GetService<IOptions<MerchelloSettings>>().Value.EnableCrossBorderDynamicVat = isAbroad;
        if (isAbroad)
        {
            await using var db = fixture.CreateDbContext();
            foreach (var group in await db.TaxGroups.ToListAsync())
            {
                db.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = group.Id, CountryCode = OtherCountry, TaxPercentage = 27m });
            }

            var warehouse = await db.Warehouses.SingleAsync(w => w.Id == store.Warehouse.Id);
            warehouse.SetServiceRegions([.. warehouse.ServiceRegions, new WarehouseServiceRegion { CountryCode = OtherCountry }]);
            await db.SaveChangesAsync();
            fixture.TaxProviderManagerMock
                .Setup(x => x.GetShippingTaxConfigurationAsync(OtherCountry, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(ShippingTaxConfigurationResult.FixedRate(27m));
            fixture.DbContext.ChangeTracker.Clear();
        }

        return store;
    }

    private async Task CalculateAsync(Basket basket, string country, decimal delivery)
    {
        basket.BillingAddress.CountryCode = basket.ShippingAddress.CountryCode = country;
        await fixture.GetService<ICheckoutService>().CalculateBasketAsync(
            new CalculateBasketParameters { Basket = basket, CountryCode = country, ShippingAmountOverride = delivery });
    }

    private static string PickCode(Random random) => random.Next(2) == 0 ? MixedTaxBasisStore.PercentageCode : MixedTaxBasisStore.BuyXGetYCode;

    private static AddProductToOrderDto CreateProductToAdd(MixedTaxBasisStore store, Guid productId, int quantity) => new()
    {
        ProductId = productId,
        Quantity = quantity,
        WarehouseId = store.Warehouse.Id,
        ShippingOptionId = store.Delivery.Id
    };

    private async Task AddPaymentFeeAsync(Guid invoiceId, decimal amount, bool isTaxable)
    {
        await using var db = fixture.CreateDbContext();
        var invoice = await db.Invoices.Include(i => i.Orders).SingleAsync(i => i.Id == invoiceId);
        db.LineItems.Add(fixture.GetService<LineItemFactory>().CreatePaymentFee(
            invoice.Orders!.First().Id, "Card fee", "PAYFEE", amount, isTaxable, isTaxable ? 20m : 0m, null, "test", "card"));
        invoice.PaymentFee = amount;
        await db.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<string?> EditAsync(Guid invoiceId, EditInvoiceDto request)
    {
        var result = await fixture.GetService<IInvoiceEditService>().EditInvoiceAsync(
            new EditInvoiceParameters { InvoiceId = invoiceId, AuthorId = Guid.NewGuid(), AuthorName = "Staff", Request = request });
        fixture.DbContext.ChangeTracker.Clear();
        return result.Success ? null : result.ErrorMessage ?? "No reason";
    }

    private async Task<Invoice> LoadAsync(Guid invoiceId)
    {
        await using var db = fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking()
            .Include(i => i.Payments)
            .Include(i => i.Orders)!.ThenInclude(o => o.LineItems)
            .Include(i => i.Orders)!.ThenInclude(o => o.Shipments)
            .SingleAsync(i => i.Id == invoiceId);
    }
}
