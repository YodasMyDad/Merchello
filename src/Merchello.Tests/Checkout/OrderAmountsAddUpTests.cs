using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.AI.Security;
using Merchello.AI.Tools;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Authorization;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Email;
using Merchello.Core.Email.Attachments;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Tools.Read;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.AI.Core.Tools;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// Generated orders of every kind. On each page, document and export the lines must add up to the subtotal and the rows
/// (subtotal, discount, delivery, payment fee, tax when it is not in the prices, and adjustments after tax) to the total
/// that was charged.
/// </summary>
[Collection("Integration Tests")]
public class OrderAmountsAddUpTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private const int OrdersPerCase = 10;

    [Theory]
    [InlineData("GBP", "GBP", 1)]
    [InlineData("GBP", "GBP", 2)]
    [InlineData("JPY", "JPY", 3)]
    [InlineData("KWD", "KWD", 4)]
    [InlineData("GBP", "EUR", 5)]
    [InlineData("GBP", "JPY", 6)]
    public async Task EveryPageAndExport_AddsUpToWhatWasCharged(string storeCurrency, string currency, int seed)
    {
        var random = new Random(seed);
        var currencies = fixture.GetService<ICurrencyService>();
        var (listUnit, storeUnit) = (currencies.FromMinorUnits(1, currency), currencies.FromMinorUnits(1, storeCurrency));
        for (var i = 0; i < OrdersPerCase; i++)
        {
            var (isStoreGross, isListGross) = (random.Next(2) == 0, random.Next(2) == 0);
            var (listPrice, storePrice) = (random.Next(500, 20000) * listUnit, random.Next(500, 20000) * storeUnit);
            var fixedDiscount = random.Next(1, 90) * storeUnit;
            var delivery = random.Next(3) == 0 ? 0m : random.Next(100, 900) * storeUnit;
            var (isDeliveryGross, isExempt, hasGiftCard) = (random.Next(2) == 0, random.Next(3) == 0, random.Next(3) == 0);
            var code = random.Next(3) switch { 0 => null, 1 => MixedTaxBasisStore.PercentageCode, _ => MixedTaxBasisStore.FixedCode };
            var (listQuantity, storeQuantity) = (random.Next(1, 6), random.Next(1, 6));
            var name = $"#{i} {storeCurrency}/{currency}: store {storeQuantity}x{storePrice} gross={isStoreGross} giftcard={hasGiftCard}, list {listQuantity}x{listPrice} gross={isListGross}, {code} {fixedDiscount}, delivery {delivery} gross={isDeliveryGross}, exempt={isExempt}";
            using var store = await MixedTaxBasisStore.CreateAsync(fixture, storeCurrency, isStoreGross, isListGross, listPrice, storePrice, fixedDiscount, delivery, currency);
            if (currency != storeCurrency)
            {
                var rate = currency == "JPY" ? 187.5m : 1.17m;
                fixture.SetExchangeRate(storeCurrency, currency, rate);
                fixture.SetExchangeRate(currency, storeCurrency, 1m / rate);
            }

            store.SetShippingPricesIncludeTax(isDeliveryGross);
            var basket = await store.FillBasketAsync(isExempt ? store.ExemptBuyer : store.Buyer, listQuantity, storeQuantity, code, delivery, currency);
            if (hasGiftCard)
            {
                basket.LineItems.Single(l => l.ProductId == store.StoreProduct.Id).LineItemType = LineItemType.GiftCard;
                await store.CalculateAsync(basket, delivery);
            }

            await store.SaveAsync(basket);
            var invoice = await store.CheckOutAsync(basket);
            var adjustment = (i % 3) switch { 0 => 25, 1 => -15, _ => 0 } * listUnit;
            await AdjustAfterTaxAsync(invoice.Id, adjustment);
            name += $", after tax {adjustment}";

            await ShouldAddUpEverywhereAsync(invoice.Id, isDeliveryGross, name);

            var product = random.Next(2) == 0 ? store.ListProduct : store.StoreProduct;
            var edited = await fixture.GetService<IInvoiceEditService>().EditInvoiceAsync(new EditInvoiceParameters
            {
                InvoiceId = invoice.Id,
                AuthorId = Guid.NewGuid(),
                AuthorName = "Staff",
                Request = new EditInvoiceDto
                {
                    EditReason = "Add",
                    ProductsToAdd = [new AddProductToOrderDto { ProductId = product.Id, Quantity = random.Next(1, 4), WarehouseId = store.Warehouse.Id, ShippingOptionId = store.Delivery.Id }]
                }
            });
            edited.Success.ShouldBeTrue($"{edited.ErrorMessage} {name}");
            fixture.DbContext.ChangeTracker.Clear();

            await ShouldAddUpEverywhereAsync(invoice.Id, isDeliveryGross, $"edited {name}");
        }
    }

    /// <summary>
    /// Staff see in the preview what the order page says after saving, also for the discounts that were there already.
    /// </summary>
    [Theory]
    [InlineData("GBP", "GBP", 11)]
    [InlineData("JPY", "JPY", 12)]
    [InlineData("KWD", "KWD", 13)]
    [InlineData("GBP", "JPY", 14)]
    public async Task PreviewOfADiscountOnTheWholeOrder_ShowsWhatThePageShowsAfterSaving(string storeCurrency, string currency, int seed)
    {
        var random = new Random(seed);
        var currencies = fixture.GetService<ICurrencyService>();
        var (listUnit, storeUnit) = (currencies.FromMinorUnits(1, currency), currencies.FromMinorUnits(1, storeCurrency));
        for (var i = 0; i < OrdersPerCase; i++)
        {
            var isStoreGross = random.Next(2) == 0;
            var (listPrice, storePrice) = (random.Next(500, 20000) * listUnit, random.Next(500, 20000) * storeUnit);
            var fixedDiscount = random.Next(1, 90) * storeUnit;
            using var store = await MixedTaxBasisStore.CreateAsync(fixture, storeCurrency, isStoreGross, !isStoreGross, listPrice, storePrice, fixedDiscount, listCurrency: currency);
            if (currency != storeCurrency)
            {
                fixture.SetExchangeRate(storeCurrency, currency, 187.5m);
                fixture.SetExchangeRate(currency, storeCurrency, 1m / 187.5m);
            }

            var code = random.Next(2) == 0 ? MixedTaxBasisStore.PercentageCode : MixedTaxBasisStore.FixedCode;
            var (isExempt, hasGiftCard) = (random.Next(2) == 0, random.Next(3) == 0);
            var basket = await store.FillBasketAsync(isExempt ? store.ExemptBuyer : store.Buyer, random.Next(1, 6), random.Next(1, 6), code, currency: currency);
            if (hasGiftCard)
            {
                basket.LineItems.Single(l => l.ProductId == store.StoreProduct.Id).LineItemType = LineItemType.GiftCard;
                await store.CalculateAsync(basket);
            }

            await store.SaveAsync(basket);
            var invoiceId = (await store.CheckOutAsync(basket)).Id;
            var fee = random.Next(100, 400) * listUnit;
            await AddPaymentFeeAsync(invoiceId, fee, isTaxable: !isExempt && random.Next(2) == 0);
            foreach (var (type, value) in new[] { (DiscountValueType.Percentage, random.Next(1, 9)), (DiscountValueType.FixedAmount, random.Next(1, 9)), (DiscountValueType.Percentage, 95), (DiscountValueType.Free, 0) })
            {
                var name = $"#{i} {type} {value} {storeCurrency}/{currency} store {storePrice} gross={isStoreGross} giftcard={hasGiftCard}, list {listPrice}, {code} {fixedDiscount}, exempt={isExempt}, fee {fee}";
                var request = new EditInvoiceDto
                {
                    EditReason = "Sorry",
                    OrderDiscounts = [new LineItemDiscountDto { Type = type, Value = value, Reason = "Sorry" }]
                };
                var edits = fixture.GetService<IInvoiceEditService>();
                var preview = (await edits.PreviewInvoiceEditAsync(invoiceId, request))!;
                fixture.DbContext.ChangeTracker.Clear();
                var saved = await edits.EditInvoiceAsync(new EditInvoiceParameters { InvoiceId = invoiceId, AuthorId = Guid.NewGuid(), AuthorName = "Staff", Request = request });
                saved.Success.ShouldBeTrue($"{saved.ErrorMessage} {name}");
                fixture.DbContext.ChangeTracker.Clear();

                var page = await MapToOrderPageAsync(await LoadAsync(invoiceId));
                new[] { preview.ShownSubTotal, preview.ShownDiscountTotal, preview.Tax, preview.Total }
                    .ShouldBe([page.SubTotal, page.DiscountTotal, page.Tax, page.Total], name);
                page.Discounts.Sum(d => d.Amount).ShouldBe(page.DiscountTotal, name);
                preview.Discounts.ShouldNotBeEmpty(name);
                preview.Discounts.Select(d => d.ShownAmount).ShouldBe(preview.Discounts.Select(d => page.Discounts.Single(p => p.Id == d.Id).Amount), name);
            }
        }
    }

    /// <summary>
    /// Goods of 100.00 and a fee of 5.00 with 20% tax, delivery of 10.00 with a fixed 5%.
    /// </summary>
    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, 2)]
    [InlineData(true, 5)]
    [InlineData(false, 0)]
    [InlineData(false, 2)]
    [InlineData(false, 5)]
    public async Task PaymentFee_HasItsOwnTaxAndIsShownBeforeItsDiscount(bool pricesIncludeTax, int feeDiscount)
    {
        using var store = await MixedTaxBasisStore.CreateAsync(fixture, "GBP", pricesIncludeTax, pricesIncludeTax, pricesIncludeTax ? 120m : 100m, 100m, delivery: 10m);
        fixture.TaxProviderManagerMock
            .Setup(x => x.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.FixedRate(5m));
        var invoiceId = (await store.CheckOutAsync(await store.FillBasketAsync(store.Buyer, 1, 0, delivery: 10m))).Id;
        await AddPaymentFeeAsync(invoiceId, 5m, isTaxable: true, feeDiscount);
        await SaveWithoutChangesAsync(invoiceId);

        var feeTax = (5m - feeDiscount) * 0.2m;
        var page = await MapToOrderPageAsync(await LoadAsync(invoiceId));
        page.Total.ShouldBe(120m + 10.5m + 5m - feeDiscount + feeTax);
        page.DiscountTotal.ShouldBe(feeDiscount);
        page.ShippingCost.ShouldBe(pricesIncludeTax ? 10.5m : 10m);
        page.PaymentFee.ShouldBe(pricesIncludeTax ? 5m + feeTax : 5m);
        await ShouldAddUpEverywhereAsync(invoiceId, isDeliveryGross: false, $"gross={pricesIncludeTax}, off the fee {feeDiscount}", deliveryTaxRate: 5m);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PaymentFeeThatWasWaived_IsAlsoShownInTheStoreCurrency(bool pricesIncludeTax)
    {
        using var store = await CreateStoreWithFeeAsync(pricesIncludeTax, "EUR");
        var invoiceId = await CheckOutWithFeeAsync(store, isExempt: false, "EUR", code: null, fee: 5m, feeDiscount: 5m);

        var page = await MapToOrderPageAsync(await LoadAsync(invoiceId));
        page.PaymentFee.ShouldBe(5m);
        page.PaymentFeeInStoreCurrency.ShouldBe(4.27m); // 5.00 / 1.17
        await ShouldAddUpEverywhereAsync(invoiceId, isDeliveryGross: false, $"gross={pricesIncludeTax}");
    }

    /// <summary>
    /// Opening, previewing and saving an order take the discount on the payment fee off once.
    /// </summary>
    [Theory]
    [InlineData(true, false, "GBP", null)]
    [InlineData(false, false, "GBP", null)]
    [InlineData(true, true, "GBP", null)]
    [InlineData(false, true, "GBP", null)]
    [InlineData(true, false, "EUR", null)]
    [InlineData(false, true, "EUR", MixedTaxBasisStore.PercentageCode)]
    [InlineData(true, false, "GBP", MixedTaxBasisStore.PercentageCode)]
    [InlineData(false, false, "GBP", MixedTaxBasisStore.FixedCode)]
    public async Task DiscountOnThePaymentFee_IsTakenOffOnce(bool pricesIncludeTax, bool isExempt, string currency, string? code)
    {
        using var store = await CreateStoreWithFeeAsync(pricesIncludeTax, currency);
        var invoiceId = await CheckOutWithFeeAsync(store, isExempt, currency, code, fee: 5m, feeDiscount: 2m);
        var invoice = await LoadAsync(invoiceId);
        invoice.PaymentFee.ShouldBe(3m);
        if (pricesIncludeTax && !isExempt && code == null)
        {
            invoice.Total.ShouldBe(120m + (currency == "EUR" ? 14.04m : 12m) + 3.6m);
        }

        await ShouldAddUpEverywhereAsync(invoiceId, isDeliveryGross: false, "first");
        await SaveWithoutChangesAsync(invoiceId);
        await SaveWithoutChangesAsync(invoiceId);

        var saved = await LoadAsync(invoiceId);
        new[] { saved.SubTotal, saved.Discount, saved.AdjustedSubTotal, saved.PaymentFee ?? 0m, saved.Tax, saved.Total }
            .ShouldBe([invoice.SubTotal, invoice.Discount, invoice.AdjustedSubTotal, 3m, invoice.Tax, invoice.Total]);
    }

    /// <summary>
    /// Earlier versions took the discount on the fee off again with every edit. Such an order opens with the amounts it was
    /// saved with, the preview shows what saving will charge, and only saving puts it right.
    /// </summary>
    [Theory]
    [InlineData(true, false, "GBP", null, 5, 2)] // 5 - 2 - 2
    [InlineData(false, false, "GBP", null, 5, 2)]
    [InlineData(true, true, "GBP", null, 5, 2)]
    [InlineData(false, false, "EUR", MixedTaxBasisStore.PercentageCode, 5, 2)]
    [InlineData(true, false, "GBP", null, 3, 1)] // 3 - 2 - 1: only 1 was left to take off
    [InlineData(false, false, "GBP", null, 3, 1)]
    [InlineData(true, true, "GBP", null, 3, 1)]
    [InlineData(false, true, "GBP", MixedTaxBasisStore.PercentageCode, 3, 1)]
    public async Task OrderWhoseFeeDiscountWasTakenOffTwice_ChangesOnlyWhenStaffSaveIt(
        bool pricesIncludeTax, bool isExempt, string currency, string? code, int fee, int takenOffAgain)
    {
        using var store = await CreateStoreWithFeeAsync(pricesIncludeTax, currency);
        var invoiceId = await CheckOutWithFeeAsync(store, isExempt, currency, code, fee, feeDiscount: 2m);
        var right = await LoadAsync(invoiceId);
        await using (var db = fixture.CreateDbContext())
        {
            var stored = await db.Invoices.SingleAsync(i => i.Id == invoiceId);
            var tax = isExempt ? 0m : takenOffAgain * 0.2m;
            stored.PaymentFee = stored.PaymentFee > takenOffAgain ? stored.PaymentFee - takenOffAgain : null;
            stored.Discount -= 2 - takenOffAgain;
            stored.Tax -= tax;
            stored.Total -= takenOffAgain + tax;
            await db.SaveChangesAsync();
        }

        var wrong = await LoadAsync(invoiceId);
        var page = await MapToOrderPageAsync(wrong);
        (page.SubTotal - page.DiscountTotal + page.ShippingCost + (page.PaymentFee ?? 0m) + (pricesIncludeTax ? 0m : page.Tax)).ShouldBe(wrong.Total);
        var edits = fixture.GetService<IInvoiceEditService>();
        var opened = (await edits.GetInvoiceForEditAsync(invoiceId))!;
        new[] { opened.ShownSubTotal, opened.ShownDiscountTotal, opened.ShownShippingTotal, opened.ShownPaymentFee, opened.Tax, opened.Total }
            .ShouldBe([page.SubTotal, page.DiscountTotal, page.ShippingCost, page.PaymentFee ?? 0m, wrong.Tax, wrong.Total]);
        (await edits.PreviewInvoiceEditAsync(invoiceId, new EditInvoiceDto { EditReason = "Look" }))!.Total.ShouldBe(right.Total);
        fixture.DbContext.ChangeTracker.Clear();
        (await LoadAsync(invoiceId)).Total.ShouldBe(wrong.Total);

        await SaveWithoutChangesAsync(invoiceId);

        var saved = await LoadAsync(invoiceId);
        new[] { saved.Discount, saved.PaymentFee ?? 0m, saved.Tax, saved.Total }.ShouldBe([right.Discount, right.PaymentFee ?? 0m, right.Tax, right.Total]);
    }

    /// <summary>
    /// Prices and delivery (12.00) hold the home tax of 20%, and the buyer pays the tax of another country.
    /// </summary>
    [Theory]
    [InlineData(10, true, null)]
    [InlineData(10, false, null)]
    [InlineData(10, true, MixedTaxBasisStore.PercentageCode)]
    [InlineData(10, false, MixedTaxBasisStore.PercentageCode)]
    [InlineData(5, true, MixedTaxBasisStore.FixedCode)]
    [InlineData(0, true, null)]
    [InlineData(0, false, null)]
    [InlineData(27, true, null)]
    [InlineData(27, false, MixedTaxBasisStore.PercentageCode)]
    public async Task SaleToACountryWithAnotherTaxRate_AddsUpToWhatWasCharged(int destinationRate, bool hasFixedDeliveryRate, string? code)
    {
        var name = $"to {destinationRate}%, fixed delivery rate={hasFixedDeliveryRate}, {code}";
        var settings = fixture.GetService<IOptions<MerchelloSettings>>().Value;
        using var store = await MixedTaxBasisStore.CreateAsync(fixture, "GBP", true, null, 120m, 105m, fixedDiscount: 7m, delivery: 12m);
        store.SetShippingPricesIncludeTax(true);
        settings.EnableCrossBorderDynamicVat = true;
        try
        {
            if (hasFixedDeliveryRate)
            {
                SetDeliveryTax("HU", ShippingTaxConfigurationResult.FixedRate(destinationRate));
            }
            else
            {
                SetDeliveryTax("HU", ShippingTaxConfigurationResult.Proportional());
                SetDeliveryTax("GB", ShippingTaxConfigurationResult.Proportional());
            }

            await using (var db = fixture.CreateDbContext())
            {
                foreach (var group in await db.TaxGroups.ToListAsync())
                {
                    db.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = group.Id, CountryCode = "HU", TaxPercentage = destinationRate });
                }

                var warehouse = await db.Warehouses.SingleAsync(w => w.Id == store.Warehouse.Id);
                warehouse.SetServiceRegions([.. warehouse.ServiceRegions, new WarehouseServiceRegion { CountryCode = "HU" }]);
                await db.SaveChangesAsync();
            }

            fixture.DbContext.ChangeTracker.Clear();
            var basket = await store.FillBasketAsync(store.Buyer, 2, 1, code, delivery: 12m);
            basket.BillingAddress.CountryCode = basket.ShippingAddress.CountryCode = "HU";
            await fixture.GetService<ICheckoutService>().CalculateBasketAsync(
                new CalculateBasketParameters { Basket = basket, CountryCode = "HU", ShippingAmountOverride = 12m });
            var invoice = await store.CheckOutAsync(basket);
            invoice.Total.ShouldBe(basket.Total, name);
            var delivery = (await LoadAsync(invoice.Id)).Orders!.Sum(o => o.ShippingCost);
            if (hasFixedDeliveryRate)
            {
                delivery.ShouldBe(12m / 1.2m * (1m + (destinationRate / 100m)), name);
            }
            else
            {
                delivery.ShouldNotBe(12m, name);
            }

            await ShouldAddUpEverywhereAsync(invoice.Id, isDeliveryGross: true, name, destinationRate);
            await SaveWithoutChangesAsync(invoice.Id);
            await ShouldAddUpEverywhereAsync(invoice.Id, isDeliveryGross: true, $"edited, {name}", destinationRate);
        }
        finally
        {
            settings.EnableCrossBorderDynamicVat = false;
        }

        void SetDeliveryTax(string country, ShippingTaxConfigurationResult tax) => fixture.TaxProviderManagerMock
            .Setup(x => x.GetShippingTaxConfigurationAsync(country, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(tax);
    }

    /// <summary>The tax on a payment fee comes on top of it, also in a shop whose prices include tax.</summary>
    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    public async Task PaymentFee_TheGatewayGetsLinesThatAddUpToTheTotal(bool pricesIncludeTax, int feeDiscount)
    {
        using var store = await CreateStoreWithFeeAsync(pricesIncludeTax, "GBP");
        var invoiceId = await CheckOutWithFeeAsync(store, isExempt: false, "GBP", MixedTaxBasisStore.FixedCode, 2.50m, feeDiscount);
        var total = (await LoadAsync(invoiceId)).Total;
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
        sent!.OrderLines.ShouldNotBeNull().Sum(l => l.TotalAmount).ShouldBe(total);
    }

    private async Task<MixedTaxBasisStore> CreateStoreWithFeeAsync(bool pricesIncludeTax, string currency)
    {
        var store = await MixedTaxBasisStore.CreateAsync(
            fixture, "GBP", pricesIncludeTax, pricesIncludeTax, pricesIncludeTax ? 120m : 100m, 100m, fixedDiscount: 7m, delivery: 10m, listCurrency: currency);
        if (currency != "GBP")
        {
            fixture.SetExchangeRate("GBP", currency, 1.17m);
            fixture.SetExchangeRate(currency, "GBP", 1m / 1.17m);
        }

        return store;
    }

    private async Task<Guid> CheckOutWithFeeAsync(MixedTaxBasisStore store, bool isExempt, string currency, string? code, decimal fee, decimal feeDiscount)
    {
        var basket = await store.FillBasketAsync(isExempt ? store.ExemptBuyer : store.Buyer, 1, 0, code, delivery: 10m, currency: currency);
        await store.SaveAsync(basket);
        var invoiceId = (await store.CheckOutAsync(basket)).Id;
        await AddPaymentFeeAsync(invoiceId, fee, isTaxable: !isExempt, feeDiscount);
        await SaveWithoutChangesAsync(invoiceId);
        return invoiceId;
    }

    private async Task SaveWithoutChangesAsync(Guid invoiceId)
    {
        var saved = await fixture.GetService<IInvoiceEditService>().EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = invoiceId,
            AuthorId = Guid.NewGuid(),
            AuthorName = "Staff",
            Request = new EditInvoiceDto { EditReason = "Check" }
        });
        saved.Success.ShouldBeTrue(saved.ErrorMessage);
        fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task AdjustAfterTaxAsync(Guid invoiceId, decimal amount)
    {
        if (amount == 0m)
        {
            return;
        }

        await using var db = fixture.CreateDbContext();
        var invoice = await db.Invoices.SingleAsync(i => i.Id == invoiceId);
        invoice.Total += amount;
        invoice.ExtendedData = new Dictionary<string, object>(invoice.ExtendedData) { [Merchello.Core.Constants.ExtendedDataKeys.PostTaxAdjustmentsAmount] = amount };
        db.Entry(invoice).Property(i => i.ExtendedData).IsModified = true;
        await db.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task AddPaymentFeeAsync(Guid invoiceId, decimal amount, bool isTaxable, decimal discount = 0m)
    {
        await using var db = fixture.CreateDbContext();
        var invoice = await db.Invoices.Include(i => i.Orders).SingleAsync(i => i.Id == invoiceId);
        if (discount > 0m)
        {
            db.LineItems.Add(fixture.GetService<LineItemFactory>().CreateDiscountLineItem(
                "Less fee", "LESSFEE", -discount, orderId: invoice.Orders!.First().Id,
                extendedData: new Dictionary<string, object> { ["DiscountRewardType"] = nameof(DiscountRewardType.PaymentFee) }));
        }

        db.LineItems.Add(fixture.GetService<LineItemFactory>().CreatePaymentFee(
            invoice.Orders!.First().Id, "Card fee", "PAYFEE", amount, isTaxable, isTaxable ? 20m : 0m, null, "test", "card"));
        invoice.PaymentFee = discount > 0m ? null : amount;
        await db.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
    }

    [Theory]
    [InlineData(true, false, 6, 126)] // products with tax, delivery without: 5.00 + 20%
    [InlineData(false, true, 5, 126)] // the other way around: 6.00 with 20%
    public async Task InvoiceDocuments_ShowDeliveryOnTheBasisOfTheProducts(bool pricesIncludeTax, bool deliveryIncludesTax, int shownDelivery, int total)
    {
        var price = pricesIncludeTax ? 120m : 100m;
        var delivery = deliveryIncludesTax ? 6m : 5m;
        using var store = await MixedTaxBasisStore.CreateAsync(fixture, "GBP", pricesIncludeTax, pricesIncludeTax, price, 100m, delivery: delivery);
        store.SetShippingPricesIncludeTax(deliveryIncludesTax);
        var invoice = await LoadAsync((await store.CheckOutAsync(await store.FillBasketAsync(store.Buyer, 1, 0, delivery: delivery))).Id);
        var (pdfService, rows) = RecordingPdfService.Create(fixture.GetService<IPdfService>());

        (await ActivatorUtilities.CreateInstance<PdfOrderDocumentRenderer>(fixture.GetService<IServiceProvider>(), pdfService).RenderInvoicePdfAsync(invoice.Id)).ShouldNotBeNull();
        AssertRows();

        (await new InvoiceSavedPdfAttachment(pdfService, NullLogger<InvoiceSavedPdfAttachment>.Instance, fixture.GetService<ICurrencyService>())
            .GenerateAsync(CreateEmail(invoice))).ShouldNotBeNull();
        AssertRows();

        var email = fixture.GetService<ICustomEmailCopyRenderer>().Render(
            new EmailConfiguration { Name = "Own copy", Topic = Merchello.Core.Constants.EmailTopics.InvoiceCreated, UseCustomCopy = true, BodyContent = "<p>Hello</p>", IncludeOrderSummary = true },
            CreateEmail(invoice),
            typeof(InvoiceSavedNotification),
            new EmailStoreContext { Name = "Store", CurrencyCode = "GBP", CurrencySymbol = "£" },
            new EmailThemeSettings());
        System.Net.WebUtility.HtmlDecode(email.Html).ShouldContain($"£{shownDelivery}.00");

        void AssertRows()
        {
            rows[rows.IndexOf("Subtotal:") + 1].ShouldBe($"£{price:0.00}");
            rows[rows.IndexOf("Shipping:") + 1].ShouldBe($"£{shownDelivery}.00");
            rows[rows.IndexOf("Total:") + 1].ShouldStartWith($"£{total}.00");
            rows.Clear();
        }
    }

    private async Task ShouldAddUpEverywhereAsync(Guid invoiceId, bool isDeliveryGross, string name, decimal deliveryTaxRate = 20m)
    {
        var invoice = await LoadAsync(invoiceId);
        var isGross = invoice.PricesIncludeTax;

        var order = await MapToOrderPageAsync(invoice);
        var orderPage = new Shown(
            order.Orders.SelectMany(o => o.LineItems).Sum(l => l.CalculatedTotal + l.ChildLineItems.Sum(c => c.CalculatedTotal)),
            order.SubTotal, order.DiscountTotal, order.ShippingCost, order.PaymentFee ?? 0m, order.Tax, order.AdjustmentsAfterTax, order.Total);
        ShouldAddUp(orderPage, invoice, $"order page {name}");
        order.PricesIncludeTax.ShouldBe(isGross);
        order.Discounts.Sum(d => d.Amount).ShouldBe(order.DiscountTotal, name);

        var statusPages = fixture.GetService<IOrderStatusLookupService>();
        var status = (await statusPages.GetOrderStatusByTokenAsync(await statusPages.GenerateOrderStatusTokenAsync(invoice)))!;
        new Shown(status.LineItems.Sum(l => l.DisplayLineTotal), status.SubTotal, status.Discount, status.Shipping, status.PaymentFee, status.Tax, status.AdjustmentsAfterTax, status.Total)
            .ShouldBe(orderPage, $"status page {name}");

        var account = (await fixture.GetService<ICustomerAccountService>().GetOrderDetailAsync(invoice.CustomerId, invoiceId))!;
        new Shown(account.LineItems.Sum(l => l.Total), account.SubTotal, account.Discount, account.Shipping, account.PaymentFee, account.Tax, account.AdjustmentsAfterTax, account.Total)
            .ShouldBe(orderPage, $"account {name}");

        await ConfirmationShouldAddUpAsync(invoice, orderPage, isDeliveryGross, deliveryTaxRate, name);

        var json = await fixture.GetService<IOrderExportRenderer>().RenderExportAsync(new RenderOrderExportParameters { InvoiceIds = [invoiceId], FormatOverride = DocumentOutputFormat.Json });
        var exported = JsonNode.Parse(json!.Content)![0]!;
        new Shown(
                SumGoods(exported["lineItems"]!, "type"),
                Read(exported, "subTotal"), Read(exported, "discount"), Read(exported, "shipping"), Read(exported, "paymentFee"), Read(exported, "tax"), Read(exported, "adjustmentsAfterTax"), Read(exported, "total"))
            .ShouldBe(orderPage, $"export {name}");

        var reported = (await fixture.GetService<IReportingService>().GetOrdersForExportAsync(DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1)))
            .Single(o => o.InvoiceNumber == invoice.InvoiceNumber);
        new Shown(orderPage.Lines, reported.SubTotal, reported.Discount, reported.Shipping, reported.PaymentFee, reported.Tax, reported.AdjustmentsAfterTax, reported.Total)
            .ShouldBe(orderPage, $"report {name}");
        if (invoice.CurrencyCode != invoice.StoreCurrencyCode)
        {
            new[] { order.SubTotalInStoreCurrency, order.DiscountTotalInStoreCurrency, order.ShippingCostInStoreCurrency, order.PaymentFeeInStoreCurrency, order.AdjustmentsAfterTaxInStoreCurrency }
                .ShouldBe([reported.SubTotalInStoreCurrency, reported.DiscountInStoreCurrency, reported.ShippingInStoreCurrency, reported.PaymentFeeInStoreCurrency, reported.AdjustmentsAfterTaxInStoreCurrency], $"store currency {name}");
            (order.AdjustmentsAfterTaxInStoreCurrency is null or 0m).ShouldBe(order.AdjustmentsAfterTax == 0m, name);
        }

        var tool = await new GetOrderMcpTool(fixture.GetService<IInvoiceService>(), fixture.GetService<IPaymentService>())
            .ExecuteAsync(CreateToolContext(), JsonDocument.Parse(JsonSerializer.Serialize(new { invoiceId })).RootElement);
        var answer = JsonNode.Parse(JsonSerializer.Serialize(tool.Data))!;
        new Shown(
                answer["orders"]!.AsArray().Sum(o => SumGoods(o!["lineItems"]!, "lineItemType")),
                Read(answer, "subTotal"), Read(answer, "discount"), Read(answer, "shipping"), Read(answer, "paymentFee"), Read(answer, "tax"), Read(answer, "adjustmentsAfterTax"), Read(answer, "total"))
            .ShouldBe(orderPage, $"assistant {name}");

        var aiAnswer = await AskAiToolAsync(invoiceId);
        var totals = aiAnswer["totals"]!;
        new Shown(
                aiAnswer["orders"]!.AsArray().Sum(o => SumGoods(o!["lineItems"]!, "lineItemType")),
                Read(totals, "subTotal"), Read(totals, "discount"), Read(totals, "shipping"), Read(totals, "paymentFee"), Read(totals, "tax"), Read(totals, "adjustmentsAfterTax"), Read(totals, "total"))
            .ShouldBe(orderPage, $"Umbraco AI {name}");
        totals["pricesIncludeTax"]!.GetValue<bool>().ShouldBe(isGross, name);
        Read(totals, "adjustedSubTotal").ShouldBe(orderPage.SubTotal - orderPage.Discount, name);

        await EditScreenShouldAddUpAsync(invoice, orderPage, name);
    }

    private async Task EditScreenShouldAddUpAsync(Invoice invoice, Shown orderPage, string name)
    {
        var edits = fixture.GetService<IInvoiceEditService>();
        var edit = (await edits.GetInvoiceForEditAsync(invoice.Id))!;
        var preview = (await edits.PreviewInvoiceEditAsync(invoice.Id, new EditInvoiceDto { EditReason = "Look" }))!;

        // Amounts for the same order: the screen shows what the order page shows, before and after the preview.
        new[] { edit.ShownSubTotal, edit.ShownDiscountTotal, edit.ShownShippingTotal, edit.ShownPaymentFee, edit.Tax, edit.AdjustmentsAfterTax, edit.Total }
            .ShouldBe([orderPage.SubTotal, orderPage.Discount, orderPage.Shipping, orderPage.Fee, orderPage.Tax, orderPage.Adjustments, orderPage.Total], $"edit screen {name}");
        new[] { preview.ShownSubTotal, preview.ShownDiscountTotal, preview.ShownShippingTotal, preview.ShownPaymentFee, preview.Tax, preview.AdjustmentsAfterTax, preview.Total }
            .ShouldBe([orderPage.SubTotal, orderPage.Discount, orderPage.Shipping, orderPage.Fee, orderPage.Tax, orderPage.Adjustments, orderPage.Total], $"preview {name}");
        edit.ShownAdjustedSubTotal.ShouldBe(edit.ShownSubTotal - edit.ShownDiscountTotal, name);
        var lines = edit.Orders.SelectMany(o => o.LineItems).ToList();
        lines.Count.ShouldBe(invoice.Orders!.SelectMany(o => o.LineItems!).Count(l => l.LineItemType is not (LineItemType.Discount or LineItemType.PaymentFee)), name);
        var giftCards = lines.Where(l => l.LineItemType == nameof(LineItemType.GiftCard)).ToList();
        giftCards.ShouldAllBe(l => !l.CanEdit && !l.CanRemove, name);
        preview.LineItems.Where(l => lines.Any(line => line.Id == l.Id)).Sum(l => l.ShownTotal).ShouldBe(orderPage.SubTotal, $"preview lines {name}");
    }

    private async Task ConfirmationShouldAddUpAsync(Invoice invoice, Shown orderPage, bool isDeliveryGross, decimal deliveryTaxRate, string name)
    {
        var currencies = fixture.GetService<ICurrencyService>();
        var mapper = new CheckoutDtoMapper(Mock.Of<IStorefrontContextService>(), currencies, Options.Create(new MerchelloSettings { StoreCurrencyCode = invoice.StoreCurrencyCode }));

        // A shop can show net prices with tax. A shop whose prices include tax always does.
        // Not checked: a payment fee in a net shop that shows tax, where the page adds the tax to the fee itself.
        foreach (var showWithTax in invoice.PricesIncludeTax ? new[] { true } : orderPage.Fee > 0m ? [false] : [false, true])
        {
            var page = (await fixture.GetService<IOrderConfirmationService>().GetOrderConfirmationAsync(invoice.Id))!;
            new Shown(
                    page.LineItems.Where(l => l.LineItemType != LineItemType.Discount).Sum(l => l.LineTotal),
                    page.SubTotal, page.Discount, page.Shipping, page.PaymentFee, page.Tax, page.AdjustmentsAfterTax, page.Total)
                .ShouldBe(orderPage, $"confirmation {name}");

            mapper.EnrichOrderConfirmationDisplay(
                page,
                new StorefrontDisplayContext(
                    invoice.CurrencyCode, invoice.CurrencySymbol, currencies.GetDecimalPlaces(invoice.CurrencyCode), 1m, invoice.StoreCurrencyCode!,
                    showWithTax, "GB", null, true, deliveryTaxRate, ShippingTaxMode.FixedRate, invoice.PricesIncludeTax, isDeliveryGross),
                invoice.StoreCurrencyCode!);
            var rows = page.DisplayPricesIncTax
                ? page.TaxInclusiveDisplaySubTotal - page.TaxInclusiveDisplayDiscount + page.DisplayShipping + page.DisplayPaymentFee
                : page.DisplaySubTotal - page.DisplayDiscount + page.DisplayShipping + page.DisplayPaymentFee + page.DisplayTax;
            (rows + page.DisplayAdjustmentsAfterTax).ShouldBe(page.DisplayTotal, $"confirmation rows, with tax={showWithTax} {name}");
        }
    }

    private static void ShouldAddUp(Shown shown, Invoice invoice, string name)
    {
        shown.Total.ShouldBe(invoice.Total, name);
        shown.Tax.ShouldBe(invoice.Tax, name);
        shown.Lines.ShouldBe(shown.SubTotal, $"lines: {name}");
        (shown.SubTotal - shown.Discount + shown.Shipping + shown.Fee + (invoice.PricesIncludeTax ? 0m : shown.Tax) + shown.Adjustments).ShouldBe(shown.Total, $"rows: {name}");
    }

    private async Task<JsonNode> AskAiToolAsync(Guid invoiceId)
    {
        var authorizer = new Mock<IMerchelloAIToolAuthorizer>();
        authorizer.Setup(a => a.CanAccessMerchello()).Returns(true);
        authorizer.Setup(a => a.HasPermission(It.IsAny<string>())).Returns(true);
        authorizer.Setup(a => a.HasStoreAccessAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        await using var provider = new ServiceCollection()
            .AddScoped(_ => authorizer.Object)
            .AddScoped(_ => fixture.GetService<IInvoiceService>())
            .AddScoped(_ => fixture.GetService<IPaymentService>())
            .BuildServiceProvider();
        IAITool tool = new GetOrderTool(provider.GetRequiredService<IServiceScopeFactory>());
        return JsonNode.Parse(JsonSerializer.Serialize(await tool.ExecuteAsync(new GetOrderArgs(invoiceId), CancellationToken.None)))!;
    }

    private static decimal Read(JsonNode node, string property) => node[property]!.GetValue<decimal>();

    private static decimal SumGoods(JsonNode lines, string typeProperty) => lines.AsArray()
        .Where(l => l![typeProperty]!.GetValue<string>() is not ("Discount" or "PaymentFee"))
        .Sum(l => Read(l!, "lineTotal"));

    private Task<OrderDetailDto> MapToOrderPageAsync(Invoice invoice) =>
        new OrdersDtoMapper(
                fixture.GetService<IPaymentService>(),
                fixture.GetService<ICurrencyService>(),
                fixture.GetService<ILocalityCatalog>(),
                fixture.GetService<IFulfilmentService>(),
                fixture.GetService<IWarehouseService>())
            .MapToDetailAsync(invoice, [], []);

    private async Task<Invoice> LoadAsync(Guid invoiceId)
    {
        await using var db = fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking()
            .Include(i => i.Payments)
            .Include(i => i.Orders)!.ThenInclude(o => o.LineItems)
            .Include(i => i.Orders)!.ThenInclude(o => o.Shipments)
            .SingleAsync(i => i.Id == invoiceId);
    }

    private static EmailModel<InvoiceSavedNotification> CreateEmail(Invoice invoice) => new()
    {
        Notification = new InvoiceSavedNotification(invoice),
        Store = new EmailStoreContext { Name = "Store", CurrencyCode = "GBP", CurrencySymbol = "£" },
        Configuration = new EmailConfiguration { Name = "Test" }
    };

    private static McpToolExecutionContext CreateToolContext() => new()
    {
        Auth = new AuthenticatedMcpContext
        {
            CredentialKind = "api_key",
            CredentialId = "1",
            CredentialPrefix = "test",
            UserKey = Guid.NewGuid(),
            UserName = "tester",
            GrantedScopes = new HashSet<string> { McpScopes.OrdersRead },
            EffectiveScopes = new HashSet<string> { McpScopes.OrdersRead },
            EffectivePermissions = new HashSet<string> { MerchelloPermissions.Orders.Read },
            AllowWriteProposals = false
        },
        BaseUrl = "https://shop.example.com",
        RequestId = "amounts"
    };

    private sealed record Shown(decimal Lines, decimal SubTotal, decimal Discount, decimal Shipping, decimal Fee, decimal Tax, decimal Adjustments, decimal Total);
}
