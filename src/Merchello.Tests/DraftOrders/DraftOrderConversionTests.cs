using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.DraftOrders;

/// <summary>
/// What staff get when they turn a draft order into an order themselves.
/// </summary>
[Collection("Integration Tests")]
public class DraftOrderConversionTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private readonly ServiceTestFixture _fixture;
    private readonly QuoteStore _store;

    public DraftOrderConversionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _store = new QuoteStore(fixture);
    }

    public void Dispose() => _store.Dispose();

    /// <summary>The buyer went to pay and stopped. Their unpaid order holds the stock that the new order needs.</summary>
    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 6)]
    [InlineData(false, 5000)]
    [InlineData(true, 5000)]
    public async Task UnpaidCheckoutOrder_IsCancelled_AndItsStockGoesToTheNewOrder(bool draftHoldsStock, int stock)
    {
        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "shop rate", change: dto => dto.ReserveInventory = draftHoldsStock);
        var unpaid = await _store.PlaceOrderAsync(await _store.OpenLinkAsync(draft));
        await SetStockAsync(stock);

        var invoice = await ConvertAsync(draft.Id);

        invoice.Id.ShouldNotBe(unpaid.Id);
        await using var db = _fixture.CreateDbContext();
        var cancelled = await db.Invoices.AsNoTracking().Include(x => x.Orders).SingleAsync(x => x.Id == unpaid.Id);
        cancelled.IsCancelled.ShouldBeTrue();
        cancelled.CancellationReason.ShouldNotBeNullOrWhiteSpace();
        cancelled.Orders!.ShouldAllBe(x => x.Status == OrderStatus.Cancelled);
        (await GetReservedAsync()).ShouldBe(3, "only the new order holds stock");
        (await db.DraftOrders.SingleAsync()).ConvertedInvoiceId.ShouldBe(invoice.Id);
    }

    [Theory]
    [InlineData("save")]
    [InlineData("cancel")]
    [InlineData("delete")]
    public async Task DraftChanged_TheOrdersOfTheCancelledCheckoutInvoiceAreCancelledToo(string action)
    {
        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "shop rate");
        var unpaid = await _store.PlaceOrderAsync(await _store.OpenLinkAsync(draft));
        var drafts = _fixture.GetService<IDraftOrderService>();

        var isChanged = action switch
        {
            "save" => (await drafts.UpdateAsync(draft.Id, Edit(draft, dto => dto.ShippingAmount = 1m))).Success,
            "cancel" => (await drafts.CancelAsync(draft.Id)).Success,
            _ => (await drafts.DeleteAsync(draft.Id)).Success
        };

        isChanged.ShouldBeTrue();
        await using var db = _fixture.CreateDbContext();
        (await db.Orders.AsNoTracking().Where(x => x.InvoiceId == unpaid.Id).ToListAsync()).ShouldAllBe(x => x.Status == OrderStatus.Cancelled);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task DigitalProduct_NeedsNoStock(bool alsoHasAMachineOnHold, bool isOrderedByBuyer)
    {
        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "shop rate");
        var digitalId = await CreateDigitalProductAsync();
        var updated = await _fixture.GetService<IDraftOrderService>().UpdateAsync(draft.Id, Edit(draft, dto =>
        {
            dto.ReserveInventory = alsoHasAMachineOnHold;
            dto.LineItems =
            [
                .. alsoHasAMachineOnHold ? dto.LineItems.Take(1) : [],
                new CreateDraftOrderLineItemDto { ProductId = digitalId, Name = "Manual", Quantity = 2, UnitPrice = 9m, IsTaxable = true, LineItemType = LineItemType.Product }
            ];
        }));
        updated.Success.ShouldBeTrue(Messages(updated));

        var invoice = await OrderAsync(updated.ResultObject!, isOrderedByBuyer);

        invoice.Total.ShouldBe(updated.ResultObject!.Total);
        invoice.Orders!.SelectMany(x => x.LineItems!).Single(x => x.Name == "Manual")
            .ExtendedData.ShouldContainKey(Constants.ExtendedDataKeys.IsDigital);
        (await GetReservedAsync()).ShouldBe(alsoHasAMachineOnHold ? 3 : 0);
    }

    [Fact]
    public async Task DraftWithADigitalProduct_KeepsItsStock_WhenAChangeIsRefused()
    {
        var digitalId = default(Guid);
        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "shop rate");
        digitalId = await CreateDigitalProductAsync();
        var drafts = _fixture.GetService<IDraftOrderService>();
        var held = await drafts.UpdateAsync(draft.Id, Edit(draft, dto =>
        {
            dto.ReserveInventory = true;
            dto.LineItems.Add(new CreateDraftOrderLineItemDto { ProductId = digitalId, Name = "Manual", Quantity = 1, UnitPrice = 9m, IsTaxable = true, LineItemType = LineItemType.Product });
        }));
        held.Success.ShouldBeTrue(Messages(held));

        var refused = await drafts.UpdateAsync(draft.Id, Edit(held.ResultObject!, dto =>
        {
            dto.ReserveInventory = true;
            dto.LineItems[0].Quantity = 9999;
        }));

        refused.Success.ShouldBeFalse();
        (await GetReservedAsync()).ShouldBe(3);
        await using var db = _fixture.CreateDbContext();
        (await db.DraftOrders.SingleAsync()).ReserveInventory.ShouldBeTrue();
    }

    [Theory]
    [InlineData("GBP", false)]
    [InlineData("EUR", false)]
    [InlineData("GBP", true)]
    [InlineData("EUR", true)]
    public async Task CostOfGoods_IsKeptInTheCurrencyOfTheStore(string currency, bool isOrderedByBuyer)
    {
        var draft = await _store.CreateQuoteAsync(false, false, currency, "shop rate");
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Products.SingleAsync(x => x.Id == _store.ProductId)).CostOfGoods = 100m;
            await db.SaveChangesAsync();
        }

        var drafts = _fixture.GetService<IDraftOrderService>();
        // Staff save twice: the page sends back the cost it was given.
        for (var i = 0; i < 2; i++)
        {
            draft = (await drafts.UpdateAsync(draft.Id, Edit(draft, _ => { }))).ResultObject!;
        }

        var rate = currency == "GBP" ? 1m : 0.8547m;
        draft.LineItems.Single(x => x.ProductId != null).Cost.ShouldBe(Math.Round(100m / rate, 2));

        var line = (await OrderAsync(draft, isOrderedByBuyer)).Orders!.SelectMany(x => x.LineItems!).Single(x => x.ProductId != null);

        line.Cost.ShouldBe(Math.Round(100m / rate, 2));
        (line.CostInStoreCurrency ?? line.Cost).ShouldBe(100m);
    }

    /// <summary>Until now a quote in another currency kept the cost of a product as it is in the shop.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QuoteFromBeforeTheUpgrade_CostOfGoodsIsReadInTheCurrencyOfTheStore(bool isOrderedByBuyer)
    {
        var draft = await _store.CreateQuoteAsync(false, false, "EUR", "shop rate");
        await using (var db = _fixture.CreateDbContext())
        {
            var saved = await db.DraftOrders.Include(x => x.LineItems).SingleAsync();
            saved.ExtendedData = [];
            var machine = saved.LineItems.Single(x => x.ProductId != null);
            (machine.Cost, machine.ExtendedData) = (100m, []);
            await db.SaveChangesAsync();
        }

        _fixture.DbContext.ChangeTracker.Clear();
        draft = (await _fixture.GetService<IDraftOrderService>().GetByIdAsync(draft.Id))!;

        var line = (await OrderAsync(draft, isOrderedByBuyer)).Orders!.SelectMany(x => x.LineItems!).Single(x => x.ProductId != null);

        line.Cost.ShouldBe(Math.Round(100m / 0.8547m, 2));
        line.CostInStoreCurrency.ShouldBe(100m);
    }

    [Theory]
    [InlineData("", "", "GB", "NIR", 5)]
    [InlineData("GB", "", "GB", "NIR", 5)]
    [InlineData("GB", "", "DE", "", 20)]
    [InlineData("", "", "", "", 20)]
    public async Task NoCompleteDeliveryAddress_TheOrderGoesWhereTheQuoteWasTaxed(
        string country, string region, string billingCountry, string billingRegion, int rate)
    {
        var draft = await _store.CreateQuoteAsync(
            false, false, "GBP", "shop rate", delivery: QuoteStore.Address(country, region), billing: QuoteStore.Address(billingCountry, billingRegion));
        draft.LineItems.ShouldAllBe(x => x.TaxRate == rate);
        _store.Settings.DefaultShippingCountry = "DE";

        var invoice = await ConvertAsync(draft.Id);

        (invoice.ShippingAddress.CountryCode, invoice.ShippingAddress.CountyState?.RegionCode ?? "")
            .ShouldBe(("GB", rate == 5 ? "NIR" : ""));
        (invoice.Tax, invoice.Total).ShouldBe((draft.Tax, draft.Total));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShopSettingsChanged_TheAmountsOfTheOrderAreThoseOfTheQuote(bool pricesIncludeTax)
    {
        var draft = await _store.CreateQuoteAsync(pricesIncludeTax, true, "GBP", "shop rate");
        var untouched = await ConvertAsync(draft.Id);
        _fixture.ResetDatabase();
        draft = await _store.CreateQuoteAsync(pricesIncludeTax, true, "GBP", "shop rate");
        _store.Settings.ShippingPricesIncludeTax = false;
        await _store.ChangeShopTaxAsync(12m, Core.Tax.Providers.Models.ShippingTaxConfigurationResult.FixedRate(12m));

        var invoice = await ConvertAsync(draft.Id);

        Amounts(invoice).ShouldBe(Amounts(untouched));
        invoice.ExtendedData[Constants.ExtendedDataKeys.EffectiveShippingTaxRate].ToString()
            .ShouldBe(untouched.ExtendedData[Constants.ExtendedDataKeys.EffectiveShippingTaxRate].ToString());

        static (decimal, decimal, decimal, decimal, decimal, decimal) Amounts(Invoice x) =>
            (x.SubTotal, x.Discount, x.AdjustedSubTotal, x.Orders!.Sum(o => o.ShippingCost), x.Tax, x.Total);
    }

    /// <summary>
    /// A control: pressing the button again worked before conversion was locked to the draft order, and must keep working.
    /// The tests for the lock are <see cref="DraftOrderSlowTaxProviderTests"/> and the ones where the buyer orders meanwhile.
    /// </summary>
    [Fact]
    public async Task PressedTwice_WithMarkAsPaid_MakesOneOrder_ThatIsPaidOnce()
    {
        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "shop rate");
        var drafts = _fixture.GetService<IDraftOrderService>();
        var parameters = new ConvertDraftOrderParameters { DraftOrderId = draft.Id };
        var first = await drafts.ConvertToInvoiceAsync(parameters);
        parameters.MarkAsPaid = true;

        var second = await drafts.ConvertToInvoiceAsync(parameters);
        var third = await drafts.ConvertToInvoiceAsync(parameters);

        second.ResultObject!.Id.ShouldBe(first.ResultObject!.Id);
        third.ResultObject!.Id.ShouldBe(first.ResultObject.Id);
        await using var db = _fixture.CreateDbContext();
        (await db.Invoices.CountAsync()).ShouldBe(1);
        (await db.Payments.SingleAsync()).Amount.ShouldBe(draft.Total);
        (await GetReservedAsync()).ShouldBe(3);
    }

    /// <summary>Staff have the page open from before, and press the button for an order the buyer placed.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrderedByPurchaseOrder_StaffAreToldTheInvoice_AndItIsNotMarkedAsPaid(bool markAsPaid)
    {
        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "shop rate");
        var ordered = await _store.PlaceOrderAsync(await _store.OpenLinkAsync(draft));
        var drafts = _fixture.GetService<IDraftOrderService>();
        (await drafts.CompleteFromCheckoutAsync(draft.Id, ordered.Id)).ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        var result = await drafts.ConvertToInvoiceAsync(new ConvertDraftOrderParameters { DraftOrderId = draft.Id, MarkAsPaid = markAsPaid });

        result.Success.ShouldBeFalse();
        Messages(result).ShouldContain(ordered.InvoiceNumber);
        await using var db = _fixture.CreateDbContext();
        (await db.Payments.CountAsync()).ShouldBe(0);
        (await db.Invoices.CountAsync()).ShouldBe(1);
    }

    /// <summary>
    /// Another server converts, saves or cancels the draft order just before this request opens the database for the n-th
    /// time.
    /// </summary>
    [Theory]
    [MemberData(nameof(Moments))]
    public async Task ChangedOnAnotherServer_WhileConverting_OneOrderOfTheNewestQuote(string change, bool draftHoldsStock, int scope)
    {
        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "shop rate", change: dto => dto.ReserveInventory = draftHoldsStock);
        await _store.PlaceOrderAsync(await _store.OpenLinkAsync(draft));
        _fixture.DbContext.ChangeTracker.Clear();
        var isChanged = false;
        var scopes = DraftOrderStaffChangeTests.BeforeScope.Create(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(), scope, () => isChanged = Task.Run(ChangeAsync).GetAwaiter().GetResult());
        using var services = _fixture.CreateScope();

        var result = await ActivatorUtilities.CreateInstance<DraftOrderService>(services.ServiceProvider, scopes)
            .ConvertToInvoiceAsync(new ConvertDraftOrderParameters { DraftOrderId = draft.Id, MarkAsPaid = true });

        await using var db = _fixture.CreateDbContext();
        var after = await db.DraftOrders.AsNoTracking().SingleAsync();
        var open = await db.Invoices.AsNoTracking().Where(x => !x.IsCancelled).ToListAsync();
        if (after.Status == DraftOrderStatus.Completed)
        {
            open.ShouldHaveSingleItem().Id.ShouldBe(after.ConvertedInvoiceId!.Value);
            (open[0].Total, open[0].Tax).ShouldBe((after.Total, after.Tax));
            (await GetReservedAsync()).ShouldBe(3);
            if (result.Success)
            {
                result.ResultObject!.Id.ShouldBe(open[0].Id);
                (await db.Payments.SingleAsync()).Amount.ShouldBe(open[0].Total);
            }
        }
        else
        {
            result.Success.ShouldBeFalse();
            result.Messages.ShouldNotBeEmpty();
            isChanged.ShouldBeTrue();
            open.ShouldBeEmpty();
            (await GetReservedAsync()).ShouldBe(after.ReserveInventory ? 3 : 0);
        }

        // This runs inside the lock of the conversion, so it does not wait for it, just like another server.
        async Task<bool> ChangeAsync()
        {
            using var other = _fixture.CreateScope();
            var drafts = other.ServiceProvider.GetRequiredService<IDraftOrderService>();
            return change switch
            {
                "convert" => (await drafts.ConvertToInvoiceAsync(new ConvertDraftOrderParameters { DraftOrderId = draft.Id })).Success,
                "save" => (await drafts.UpdateAsync(draft.Id, Edit(draft, dto =>
                {
                    dto.ReserveInventory = draftHoldsStock;
                    dto.LineItems[0].UnitPrice = 444m;
                }))).Success,
                _ => (await drafts.CancelAsync(draft.Id)).Success
            };
        }
    }

    public static TheoryData<string, bool, int> Moments()
    {
        var moments = new TheoryData<string, bool, int>();
        foreach (var change in new[] { "convert", "save", "cancel" })
        {
            foreach (var hold in new[] { false, true })
            {
                for (var scope = 1; scope <= 14; scope++)
                {
                    moments.Add(change, hold, scope);
                }
            }
        }

        return moments;
    }

    internal static CreateDraftOrderDto Edit(DraftOrder draft, Action<CreateDraftOrderDto> change)
    {
        var dto = new CreateDraftOrderDto
        {
            CustomerId = draft.CustomerId, CustomerEmail = draft.CustomerEmail, CurrencyCode = draft.CurrencyCode, TaxExempt = draft.TaxExempt,
            BillingAddress = Dto(draft.BillingAddress), ShippingAddress = Dto(draft.ShippingAddress), ShippingSameAsBilling = draft.ShippingSameAsBilling,
            SelectedShippingOptionId = draft.SelectedShippingOptionId, ShippingAmount = draft.ShippingAmount, DiscountAmount = draft.DiscountAmount,
            PurchaseOrder = draft.PurchaseOrder,
            LineItems = draft.LineItems.OrderBy(x => x.SortOrder).Select(x => new CreateDraftOrderLineItemDto
            {
                Id = x.Id, ProductId = x.ProductId, WarehouseId = x.WarehouseId, Sku = x.Sku, Name = x.Name, Quantity = x.Quantity, UnitPrice = x.UnitPrice,
                Cost = x.Cost, IsTaxable = x.IsTaxable, TaxGroupId = x.TaxGroupId, LineItemType = x.LineItemType,
                TaxRate = x.ProductId == null && x.TaxGroupId == null && x.TaxRate > 0m ? x.TaxRate : null
            }).ToList()
        };
        change(dto);
        return dto;

        static AddressDto Dto(Core.Locality.Models.Address x) => new()
        {
            Name = x.Name, AddressOne = x.AddressOne, TownCity = x.TownCity, PostalCode = x.PostalCode, Email = x.Email,
            CountryCode = x.CountryCode, RegionCode = x.CountyState?.RegionCode
        };
    }

    /// <summary>Staff make the order for a customer who may buy on account, whether they chose the customer or typed the email.</summary>
    [Theory]
    [InlineData(true, 30, true)]
    [InlineData(true, 30, false)]
    [InlineData(false, 30, true)]
    [InlineData(true, null, true)]
    public async Task CustomerOnAccount_GetsTheirPaymentTerms(bool hasAccount, int? days, bool isChosen)
    {
        var customer = new Core.Customers.Models.Customer { Email = "buyer@example.com", HasAccountTerms = hasAccount, PaymentTermsDays = days };
        await using (var db = _fixture.CreateDbContext())
        {
            db.Customers.Add(customer);
            await db.SaveChangesAsync();
        }

        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "shop rate", change: dto => dto.CustomerId = isChosen ? customer.Id : null);

        var invoice = await ConvertAsync(draft.Id);

        invoice.CustomerId.ShouldBe(customer.Id);
        DateTime? expected = hasAccount && days.HasValue ? invoice.DateCreated.AddDays(days.Value).Date : null;
        (invoice.DueDate?.Date).ShouldBe(expected);
    }

    private async Task<Invoice> OrderAsync(DraftOrder draft, bool isOrderedByBuyer) =>
        isOrderedByBuyer ? await _store.PlaceOrderAsync(await _store.OpenLinkAsync(draft)) : await ConvertAsync(draft.Id);

    private async Task<Invoice> ConvertAsync(Guid draftId)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        var result = await _fixture.GetService<IDraftOrderService>().ConvertToInvoiceAsync(new ConvertDraftOrderParameters { DraftOrderId = draftId });
        result.Success.ShouldBeTrue(Messages(result));
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().Include(x => x.Orders!).ThenInclude(x => x.LineItems).SingleAsync(x => x.Id == result.ResultObject!.Id);
    }

    private async Task<Guid> CreateDigitalProductAsync()
    {
        var data = _fixture.CreateDataBuilder();
        var root = data.CreateProductRoot("Manual");
        root.IsDigitalProduct = true;
        var product = data.CreateProduct("Manual", root, price: 9m);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return product.Id;
    }

    private async Task SetStockAsync(int stock)
    {
        await using var db = _fixture.CreateDbContext();
        (await db.ProductWarehouses.SingleAsync(x => x.ProductId == _store.ProductId)).Stock = stock;
        await db.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<int> GetReservedAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return (await db.ProductWarehouses.AsNoTracking().SingleAsync(x => x.ProductId == _store.ProductId)).ReservedStock;
    }

    private static string Messages<T>(CrudResult<T> result) => string.Join("; ", result.Messages.Select(x => x.Message));
}
