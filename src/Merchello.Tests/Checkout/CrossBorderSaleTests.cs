using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.UCP;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Webhooks.Handlers;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// Sales with cross-border VAT on: what the page shows, the cart charges and later documents report is one price. The
/// basket has two products at 180.00 (first tax group) and one at 105.00 (second), and the prices include tax.
/// </summary>
[Collection("Integration Tests")]
public class CrossBorderSaleTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    /// <summary>A shopper in the home country pays the shop price, also when the tax there is set per province.</summary>
    [Theory]
    [InlineData(0)] // no tax for the country as a whole
    [InlineData(5)] // federal tax
    public async Task HomeCountryShopper_WithRegionalRates_PaysTheShopPrice(int countryRate)
    {
        using var store = await CreateAsync(s => s.HomeTaxCountryCode = s.DefaultShippingCountry = "CA");
        await SetRatesAsync(store, countryRate, ("CA", "ON", 13m, 13m));

        var basket = await FillAsync(store, "CA", "ON");

        basket.LineItems.Where(li => li.LineItemType == LineItemType.Product).ShouldAllBe(li => li.TaxRate == 13m);
        basket.Total.ShouldBe(465m);
        await ShouldKeepItsTotalAsync(store, basket);
    }

    /// <summary>With the tax of the warehouse's address, prices are not converted anywhere.</summary>
    [Theory]
    [InlineData(20)]
    [InlineData(0)]
    public async Task TaxOfTheOrigin_PageAndCartHaveTheSamePrice(int homeRate)
    {
        using var store = await CreateAsync(s => s.TaxCalculationSource = TaxCalculationSource.Origin);
        await SetRatesAsync(store, 0m, ("GB", null, homeRate, homeRate), ("DE", null, 19m, 19m), ("FR", null, 10m, 10m));
        await using (var db = fixture.CreateDbContext())
        {
            var warehouse = await db.Warehouses.SingleAsync(w => w.Id == store.Warehouse.Id);
            var address = System.Text.Json.JsonSerializer.Deserialize<Address>(System.Text.Json.JsonSerializer.Serialize(warehouse.Address))!;
            address.CountryCode = "DE";
            warehouse.Address = address;
            await db.SaveChangesAsync();
        }

        fixture.DbContext.ChangeTracker.Clear();
        var settings = fixture.GetService<IOptions<MerchelloSettings>>().Value;
        var context = new StorefrontDisplayContext("GBP", "£", 2, 1m, "GBP", true, "FR", null, true, 20m, ShippingTaxMode.FixedRate, true)
        {
            CrossBorderHomeTaxCountryCode = settings.GetCrossBorderHomeTaxCountryCode()
        };
        await using var read = fixture.CreateDbContext();
        var product = await read.Products.Include(p => p.ProductRoot).SingleAsync(p => p.Id == store.StoreProduct.Id);
        var shown = (await product.GetDisplayPriceAsync(context, fixture.GetService<ITaxService>(), fixture.GetService<ICurrencyService>())).Amount;
        shown.ShouldBe(105m);

        var basket = await FillAsync(store, "FR", null);

        basket.LineItems.Where(li => li.LineItemType == LineItemType.Product).ShouldAllBe(li => li.TaxRate == 19m);
        basket.Total.ShouldBe(465m);
        await ShouldKeepItsTotalAsync(store, basket);
    }

    /// <summary>The lines shown on an invoice (staff page, account, export, PDF, e-mail) add up to what was charged.</summary>
    [Theory]
    [InlineData(20, 5, 27, 0, null)]
    [InlineData(20, 5, 27, 0, MixedTaxBasisStore.PercentageCode)]
    [InlineData(0, 0, 27, 27, null)]
    [InlineData(0, 0, 27, 27, MixedTaxBasisStore.PercentageCode)]
    [InlineData(0, 5, 27, 18, null)]
    public async Task ShownLines_AddUpToTheInvoice(int home1, int home2, int destination1, int destination2, string? code)
    {
        using var store = await CreateAsync(_ => { });
        await SetRatesAsync(store, 0m, ("GB", null, home1, home2), ("HU", null, destination1, destination2));
        var basket = await FillAsync(store, "HU", null, code);
        var invoice = await store.CheckOutAsync(basket);
        invoice.Total.ShouldBe(basket.Total);
        await using var db = fixture.CreateDbContext();
        var saved = await db.Invoices.Include(i => i.Orders!).ThenInclude(o => o.LineItems).SingleAsync(i => i.Id == invoice.Id);

        var prices = Merchello.Core.Accounting.Helpers.ShownLinePrices.For(saved, fixture.GetService<ICurrencyService>());

        var lines = saved.Orders!.SelectMany(o => o.LineItems!).Where(li => li.LineItemType == LineItemType.Product).ToList();
        lines.Sum(prices.LineTotal).ShouldBe(prices.SubTotal);
        (prices.SubTotal - prices.Discount).ShouldBe(saved.Total);
        prices.UnitPrice(lines.Single(li => li.Sku == store.ListProduct.Sku)).ShouldBe(180m * (100 + destination1) / (100 + home1));
    }

    [Fact]
    public async Task UcpCheckoutSession_LinesAddUpToTheTotal()
    {
        using var store = await CreateAsync(_ => { });
        await SetRatesAsync(store, 0m, ("GB", null, 20m, 5m), ("HU", null, 27m, 0m));
        var basket = await FillAsync(store, "HU", null);
        basket.Total.ShouldBe(481m);
        await store.SaveAsync(basket);

        var state = await fixture.GetService<ICheckoutProtocolStateService>().GetSessionStateAsync(new GetSessionStateParameters { BasketId = basket.Id });

        state.ShouldNotBeNull();
        state.Totals.Total.ShouldBe(48100);
        state.LineItems.Single(li => li.Sku == store.ListProduct.Sku).UnitPrice.ShouldBe(19050);
        state.LineItems.Sum(li => li.FinalTotal).ShouldBe(48100);

        // The same session after the buyer paid on the checkout page
        var invoice = await store.CheckOutAsync(basket);
        var completed = UcpCompletedCheckout.MapState(new ProtocolSession { Id = basket.Id }, invoice, "GBP", fixture.GetService<ICurrencyService>());
        completed.Totals.Total.ShouldBe(48100);
        completed.LineItems.Single(li => li.Sku == store.ListProduct.Sku).UnitPrice.ShouldBe(19050);
        completed.LineItems.Sum(li => li.FinalTotal).ShouldBe(48100);
    }

    /// <summary>The stored price holds the home tax, so receivers also get the price that adds up to the total.</summary>
    [Fact]
    public async Task WebhooksAndShoppingAgents_GetThePricesShown()
    {
        using var store = await CreateAsync(_ => { });
        await SetRatesAsync(store, 0m, ("GB", null, 20m, 5m), ("HU", null, 27m, 0m));
        var invoice = await store.CheckOutAsync(await FillAsync(store, "HU", null));
        var sent = new List<JsonNode>();
        var webhooks = new Mock<IWebhookService>();
        webhooks
            .Setup(w => w.QueueDeliveryAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback((string _, object payload, Guid? _, string? _, CancellationToken _) => sent.Add(JsonSerializer.SerializeToNode(payload, JsonSerializerOptions.Web)!))
            .ReturnsAsync(Guid.NewGuid());

        await new WebhookNotificationHandler(webhooks.Object, Options.Create(new WebhookSettings()), NullLogger<WebhookNotificationHandler>.Instance)
            .HandleAsync(new InvoiceSavedNotification(invoice), CancellationToken.None);
        var ucp = fixture.GetService<IUcpOrderMapper>().MapInvoiceToUcpOrder(invoice, "2026-01-11", "https://shop.example.com");

        var lines = sent.Single()["orders"]!.AsArray().SelectMany(o => o!["lineItems"]!.AsArray()).ToList();
        var line = lines.Single(li => (string?)li!["sku"] == store.ListProduct.Sku)!;
        line["amount"]!.GetValue<decimal>().ShouldBe(180m);
        line["displayAmount"]!.GetValue<decimal>().ShouldBe(190.50m);
        lines.Sum(li => li!["displayLineTotal"]!.GetValue<decimal>()).ShouldBe(481m);
        var ucpLines = ucp["line_items"]!.AsArray();
        ucpLines.Single(li => (string?)li!["item"]!["id"] == store.ListProduct.Id.ToString())!["item"]!["display_price"]!.GetValue<long>().ShouldBe(19050);
        ucpLines.Sum(li => li!["display_subtotal"]!.GetValue<long>()).ShouldBe(48100);
    }

    [Fact]
    public async Task Return_OffersWhatWasPaidForEachLine()
    {
        using var store = await CreateAsync(_ => { });
        await SetRatesAsync(store, 0m, ("GB", null, 20m, 5m), ("HU", null, 27m, 0m));
        var basket = await FillAsync(store, "HU", null);
        var invoice = await store.CheckOutAsync(basket);
        var builder = fixture.CreateDataBuilder();
        builder.CreatePayment(await fixture.DbContext.Invoices.SingleAsync(i => i.Id == invoice.Id), 481m, "GBP");
        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();

        var eligibility = await fixture.GetService<IReturnService>().GetReturnEligibilityAsync(invoice.Id);

        eligibility.IneligibleReason.ShouldBeNull();
        var amounts = string.Join("; ", eligibility.LineItems.OrderBy(li => li.Sku).Select(li => FormattableString.Invariant($"{li.Sku} {li.EffectiveRefundableUnitAmount:0.00}")));
        amounts.ShouldBe("LIST-PRODUCT 190.50; STORE-PRODUCT 100.00");
    }

    /// <summary>The invoice, and staff opening it for an edit without a change, follow the same rule as the cart.</summary>
    private async Task ShouldKeepItsTotalAsync(StoreScope store, Basket basket)
    {
        var invoice = await store.CheckOutAsync(basket);
        fixture.DbContext.ChangeTracker.Clear();

        var preview = await fixture.GetService<IInvoiceEditService>().PreviewInvoiceEditAsync(invoice.Id, new EditInvoiceDto());

        invoice.Total.ShouldBe(basket.Total);
        invoice.Tax.ShouldBe(basket.Tax);
        preview.ShouldNotBeNull();
        preview.Total.ShouldBe(basket.Total);
        preview.Tax.ShouldBe(basket.Tax);
    }

    private async Task<StoreScope> CreateAsync(Action<MerchelloSettings> configure)
    {
        var store = await MixedTaxBasisStore.CreateAsync(fixture, "GBP", true, null, listPrice: 120m, storePrice: 105m);
        var settings = fixture.GetService<IOptions<MerchelloSettings>>().Value;
        settings.EnableCrossBorderDynamicVat = true;
        configure(settings);
        return new StoreScope(store, settings);
    }

    private async Task SetRatesAsync(StoreScope store, decimal fallback, params (string Country, string? Region, decimal First, decimal Second)[] rates)
    {
        await using var db = fixture.CreateDbContext();
        foreach (var (productId, isFirst) in new[] { (store.ListProduct.Id, true), (store.StoreProduct.Id, false) })
        {
            var groupId = await db.Products.Where(p => p.Id == productId).Select(p => p.ProductRoot.TaxGroupId).SingleAsync();
            (await db.TaxGroups.SingleAsync(g => g.Id == groupId)).TaxPercentage = fallback;
            foreach (var rate in rates)
            {
                db.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = groupId, CountryCode = rate.Country, RegionCode = rate.Region, TaxPercentage = isFirst ? rate.First : rate.Second });
            }
        }

        var warehouse = await db.Warehouses.SingleAsync(w => w.Id == store.Warehouse.Id);
        warehouse.SetServiceRegions([.. warehouse.ServiceRegions, .. rates.Select(r => new WarehouseServiceRegion { CountryCode = r.Country })]);
        await db.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<Basket> FillAsync(StoreScope store, string country, string? region, string? code = null)
    {
        var builder = fixture.CreateDataBuilder();
        var visitor = builder.CreateCustomer("visitor@example.com");
        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        var basket = await store.Inner.FillBasketAsync(visitor, 2, 1, code);
        var address = MixedTaxBasisStore.CreateAddress("visitor@example.com");
        address.CountryCode = country;
        address.CountyState = new CountyState { RegionCode = region };
        basket.ShippingAddress = address;
        await fixture.GetService<ICheckoutService>().CalculateBasketAsync(
            new CalculateBasketParameters { Basket = basket, CountryCode = country, RegionCode = region, ShippingAmountOverride = 0m });
        return basket;
    }

    private sealed class StoreScope(MixedTaxBasisStore inner, MerchelloSettings settings) : IDisposable
    {
        public MixedTaxBasisStore Inner => inner;
        public Merchello.Core.Products.Models.Product ListProduct => inner.ListProduct;
        public Merchello.Core.Products.Models.Product StoreProduct => inner.StoreProduct;
        public Warehouse Warehouse => inner.Warehouse;
        public Task<Invoice> CheckOutAsync(Basket basket) => inner.CheckOutAsync(basket);
        public Task SaveAsync(Basket basket) => inner.SaveAsync(basket);

        public void Dispose()
        {
            settings.EnableCrossBorderDynamicVat = false;
            settings.TaxCalculationSource = TaxCalculationSource.Destination;
            inner.Dispose();
        }
    }
}
