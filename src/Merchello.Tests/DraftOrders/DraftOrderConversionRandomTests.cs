using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Reporting.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DraftOrders;

/// <summary>
/// Random draft orders. The order staff make and the order the buyer makes from the same quote have the same amounts, also
/// when the shop changed its tax in between.
/// </summary>
[Collection("Integration Tests")]
public class DraftOrderConversionRandomTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private readonly ServiceTestFixture _fixture;
    private readonly QuoteStore _store;

    public DraftOrderConversionRandomTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _store = new QuoteStore(fixture);
        _fixture.SetExchangeRate("JPY", "GBP", 0.0051m);
        _fixture.SetExchangeRate("KWD", "GBP", 2.4137m);
        _fixture.SetExchangeRate("USD", "GBP", 0.7812m);
    }

    public void Dispose() => _store.Dispose();

    public static TheoryData<int> Seeds() => [.. Enumerable.Range(1, 80)];

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task EveryWayToMakeTheOrder_GivesTheQuotedAmounts(int seed)
    {
        var random = new Random(seed * 7919);
        var currency = new[] { "GBP", "EUR", "JPY", "KWD", "USD" }[random.Next(5)];
        var (pricesIncludeTax, shippingIncludesTax) = (random.Next(2) == 0, random.Next(2) == 0);
        var tax = new[] { "shop rate", "typed rate", "exempt" }[random.Next(3)];
        var delivery = random.Next(3) switch { 0 => QuoteStore.Address("DE"), 1 => QuoteStore.Address("GB", "NIR"), _ => QuoteStore.Address("GB") };
        var hasProvider = random.Next(2) == 0;
        if (hasProvider)
        {
            await ActivateProviderAsync(random);
        }

        var otherWarehouseId = await CreateOtherWarehouseAsync();
        var draft = await _store.CreateQuoteAsync(
            pricesIncludeTax, shippingIncludesTax, currency, tax, delivery, change: dto => Randomize(dto, random, otherWarehouseId));
        var again = await _store.CreateQuoteAsync(
            pricesIncludeTax, shippingIncludesTax, currency, tax, delivery, change: dto => Repeat(dto, draft));
        var what = $"seed {seed}: {currency}, {tax}, prices {(pricesIncludeTax ? "with" : "without")} tax, " +
                   $"delivery {(shippingIncludesTax ? "with" : "without")} tax, provider {hasProvider}, to {delivery.CountryCode} {delivery.RegionCode}";
        (again.SubTotal, again.Tax, again.Total).ShouldBe((draft.SubTotal, draft.Tax, draft.Total), what);
        if (random.Next(2) == 0)
        {
            _store.Settings.ShippingPricesIncludeTax = random.Next(2) == 0;
            await _store.ChangeShopTaxAsync(random.Next(0, 30), ShippingTaxConfigurationResult.FixedRate(random.Next(0, 30)));
        }

        var byBuyer = await _store.PlaceOrderAsync(await _store.OpenLinkAsync(again));
        await using (var db = _fixture.CreateDbContext())
        {
            await db.Invoices.ExecuteUpdateAsync(x => x.SetProperty(i => i.IsCancelled, true));
        }

        _fixture.DbContext.ChangeTracker.Clear();
        var made = await _fixture.GetService<IDraftOrderService>().ConvertToInvoiceAsync(new ConvertDraftOrderParameters { DraftOrderId = draft.Id });
        made.Success.ShouldBeTrue(what + ": " + string.Join("; ", made.Messages.Select(x => x.Message)));
        var byStaff = made.ResultObject!;

        (byStaff.SubTotal, byStaff.Discount, byStaff.Tax, byStaff.Total).ShouldBe((draft.SubTotal, draft.DiscountAmount, draft.Tax, draft.Total), what);
        Amounts(byStaff).ShouldBe(Amounts(byBuyer), what);
        Lines(byStaff).ShouldBe(Lines(byBuyer), what);
        Costs(byStaff).Zip(Costs(byBuyer)).ShouldAllBe(x => Math.Abs(x.First - x.Second) <= 0.01m, what);
        var currencies = _fixture.GetService<ICurrencyService>();
        foreach (var line in byStaff.Orders!.SelectMany(x => x.LineItems!).Where(x => x.LineItemType != LineItemType.Discount))
        {
            line.AmountInStoreCurrency.ShouldBe(currencies.Round(ToStoreCurrency(line.Amount, byStaff.PricingExchangeRate ?? 1m), "GBP"), what);
            line.CostInStoreCurrency!.Value.ShouldBe(ToStoreCurrency(line.Cost, byStaff.PricingExchangeRate ?? 1m), 0.01m, what);
        }

        foreach (var order in byStaff.Orders!)
        {
            foreach (var line in order.LineItems!.Where(x => x.LineItemType != LineItemType.Discount))
            {
                order.WarehouseId.ShouldBe(draft.LineItems.Single(x => x.Sku == line.Sku).WarehouseId ?? order.WarehouseId, what);
                if (line.LineItemType == LineItemType.Addon)
                {
                    order.LineItems!.ShouldContain(x => line.IsAddonLinkedToParent(x), what);
                }
            }
        }

        var report = await _fixture.GetService<IFinancialReportingService>().GetTaxLiabilityReportAsync(new TaxLiabilityReportParameters
        {
            StartDate = DateTime.UtcNow.AddDays(-1), EndDate = DateTime.UtcNow.AddDays(1)
        });
        report.TotalTaxCollected.ShouldBe(byStaff.TaxInStoreCurrency ?? byStaff.Tax, what);
        report.Items.Sum(x => x.TaxCollected).ShouldBe(byStaff.TaxInStoreCurrency ?? byStaff.Tax, what);

        static object Amounts(Invoice x) => (
            x.SubTotal, x.Discount, x.AdjustedSubTotal, x.Orders!.Sum(o => o.ShippingCost), x.Tax, x.Total, x.PricesIncludeTax,
            x.PricingExchangeRate, x.TotalInStoreCurrency ?? x.Total, x.TaxInStoreCurrency ?? x.Tax,
            x.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.EffectiveShippingTaxRate, out var rate)
                ? Math.Round(Convert.ToDecimal(rate.UnwrapJsonElement()), 4)
                : (decimal?)null);

        static List<decimal> Costs(Invoice x) => x.Orders!.SelectMany(o => o.LineItems!)
            .Where(l => l.LineItemType != LineItemType.Discount)
            .OrderBy(l => l.Sku)
            .Select(l => l.CostInStoreCurrency ?? l.Cost)
            .ToList();

        static List<(string?, decimal, int, decimal, bool, LineItemType, string?)> Lines(Invoice x) => x.Orders!.SelectMany(o => o.LineItems!)
            .Where(l => l.LineItemType != LineItemType.Discount)
            .Select(l => (l.Sku, l.Amount, l.Quantity, l.TaxRate, l.IsTaxable, l.LineItemType, l.DependantLineItemSku))
            .OrderBy(l => l.Sku)
            .ToList();
    }

    private static decimal ToStoreCurrency(decimal quoteAmount, decimal pricingRate) => quoteAmount * pricingRate;

    private async Task ActivateProviderAsync(Random random)
    {
        var provider = new RecordingTaxProvider();
        await provider.SetAsync(random.Next(0, 200) / 10m, random.Next(0, 200) / 10m);
        _fixture.TaxProviderManagerMock
            .Setup(x => x.GetActiveProviderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredTaxProvider(provider, new TaxProviderSetting { ProviderKey = provider.Metadata.Alias, IsEnabled = true }, configuration: null));
    }

    private async Task<Guid> CreateOtherWarehouseAsync()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Other", "GB");
        data.CreateShippingOption("Van", warehouse, fixedCost: 7m);
        await data.SaveChangesAsync();
        return warehouse.Id;
    }

    /// <summary>The same quote in the shop of the second call, which has its own product and warehouse.</summary>
    private void Repeat(CreateDraftOrderDto dto, DraftOrder draft)
    {
        dto.ShippingAmount = draft.ShippingAmount;
        dto.DiscountAmount = draft.DiscountAmount;
        var isTyped = dto.LineItems[0].IsManualTaxRateOverride;
        dto.LineItems = draft.LineItems.OrderBy(x => x.SortOrder).Select(x => new CreateDraftOrderLineItemDto
        {
            ProductId = x.ProductId == null ? null : _store.ProductId, WarehouseId = _store.WarehouseId, Sku = x.Sku, Name = x.Name,
            Quantity = x.Quantity, UnitPrice = x.UnitPrice, Cost = x.Cost, IsTaxable = x.IsTaxable, LineItemType = x.LineItemType,
            TaxGroupId = x.TaxGroupId == null ? null : _store.TaxGroupId,
            TaxRate = isTyped ? x.TaxRate : null, IsManualTaxRateOverride = isTyped
        }).ToList();
    }

    private void Randomize(CreateDraftOrderDto dto, Random random, Guid otherWarehouseId)
    {
        var decimals = dto.CurrencyCode switch { "JPY" => 0, "KWD" => 3, _ => 2 };
        dto.ShippingAmount = random.Next(4) == 0 ? 0m : Price(30m);
        dto.DiscountAmount = random.Next(3) == 0 ? 0m : Price(20m);
        var machine = dto.LineItems[0];
        var isTyped = machine.IsManualTaxRateOverride;
        machine.Quantity = random.Next(1, 9);
        machine.UnitPrice = Price(400m) + 20m;
        machine.Cost = Price(100m);
        machine.TaxRate = isTyped ? RandomRate() : null;
        dto.LineItems = [machine];
        for (var i = 0; i < random.Next(0, 4); i++)
        {
            var warehouseId = random.Next(3) == 0 ? otherWarehouseId : _store.WarehouseId;
            var (quantity, isTaxable, rate) = (random.Next(1, 9), random.Next(5) != 0, isTyped ? RandomRate() : null);
            dto.LineItems.Add(Line($"STAND-{i}", Price(60m) + 5m, LineItemType.Custom));
            if (random.Next(2) == 0)
            {
                var addon = Line($"STAND-{i}-OAK", Price(9m), LineItemType.Addon);
                addon.WarehouseId = random.Next(3) == 0 ? null : warehouseId;
                addon.Quantity = random.Next(4) == 0 ? quantity + 1 : quantity;
                dto.LineItems.Add(addon);
            }

            CreateDraftOrderLineItemDto Line(string sku, decimal price, LineItemType type) => new()
            {
                WarehouseId = warehouseId, Sku = sku, Name = sku, Quantity = quantity, UnitPrice = price, Cost = Price(3m), IsTaxable = isTaxable,
                TaxGroupId = _store.TaxGroupId, TaxRate = rate, IsManualTaxRateOverride = isTyped, LineItemType = type
            };
        }

        decimal Price(decimal max) => Math.Round((decimal)random.NextDouble() * max, decimals) * (decimals == 0 ? 100 : 1);

        decimal? RandomRate() => random.Next(0, 300) / 10m;
    }
}
