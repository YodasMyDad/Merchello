using System.Collections;
using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Customers.Models;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DraftOrders;

/// <summary>
/// An order from a quote is the same order whether staff convert it or the buyer opens the payment link, so documents,
/// emails and later edits treat both alike.
/// </summary>
[Collection("Integration Tests")]
public class DraftOrderSameFactsTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    /// <summary>What is new for every order, or tells which way it was made.</summary>
    private static readonly HashSet<string> OwnFacts =
    [
        "Id", "InvoiceId", "OrderId", "DateCreated", "DateUpdated", "ConcurrencyStamp", "ConcurrencyToken", "RowVersion", "InvoiceNumber",
        "PricingExchangeRateTimestampUtc"
    ];

    /// <summary>
    /// What only one way stores, or stores in its own words: where the order comes from, what checkout needs to charge the
    /// quote again, and a copy of the tax group that the line has too. An order in the currency of the store has the same
    /// amounts in store currency, so checkout leaves those out. The purchase order number of the quote is told in a note
    /// by checkout: on an order from checkout it means that the buyer ordered on account.
    /// </summary>
    private static readonly HashSet<string> FactsOfOneWay =
    [
        "Invoice.Channel", "Invoice.Notes", "Invoice.PurchaseOrder", "Invoice.BasketId", "Invoice.ExtendedData.CheckoutBasketHash",
        "Invoice.ExtendedData.DraftOrderId", "Invoice.ExtendedData.DraftOrderNumber", "Order.Status", "Order.ProtectedExtendedDataJson",
        "Discount.Name", "Discount.Sku",
        .. new[] { "Machine", "Stand" }.SelectMany(line => new[]
        {
            $"{line}.ExtendedData.TaxGroupId", $"{line}.ExtendedData.DraftOrderId", $"{line}.ExtendedData.DraftOrderNumber",
            $"{line}.ExtendedData.PresentmentPriceOverrideCurrency", $"{line}.PresentmentUnitPriceOverride"
        })
    ];

    private readonly ServiceTestFixture _fixture;
    private readonly QuoteStore _store;
    private readonly bool _originalDynamicVat;

    public DraftOrderSameFactsTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _store = new QuoteStore(fixture);
        _originalDynamicVat = _store.Settings.EnableCrossBorderDynamicVat;
    }

    public void Dispose()
    {
        _store.Settings.EnableCrossBorderDynamicVat = _originalDynamicVat;
        _store.Dispose();
    }

    [Theory]
    [InlineData(false, false, "GBP", "shop rate", "GB")]
    [InlineData(true, true, "EUR", "shop rate", "DE")]
    [InlineData(false, true, "GBP", "typed rate", "GB")]
    [InlineData(true, false, "GBP", "exempt", "GB")]
    [InlineData(true, true, "GBP", "shop rate", "DE", true)]
    public async Task BothWaysStoreTheSameFacts(
        bool pricesIncludeTax, bool deliveryIncludesTax, string currency, string tax, string country, bool replacesHomeTax = false)
    {
        _store.Settings.EnableCrossBorderDynamicVat = replacesHomeTax;
        var customer = await AddCustomerAsync();
        var drafts = _fixture.GetService<IDraftOrderService>();
        var first = await _store.CreateQuoteAsync(
            pricesIncludeTax, deliveryIncludesTax, currency, tax, QuoteStore.Address(country), change: dto =>
            {
                dto.CustomerId = customer.Id;
                dto.PurchaseOrder = "PO-7";
            });
        await using (var db = _fixture.CreateDbContext())
        {
            var product = await db.Products.SingleAsync(x => x.Id == _store.ProductId);
            (product.IsPreOrder, product.ExpectedReleaseDateUtc) = (true, new DateTime(2027, 3, 1, 0, 0, 0, DateTimeKind.Utc));
            await db.SaveChangesAsync();
        }

        var second = await drafts.CreateAsync(DraftOrderConversionTests.Edit(first, dto =>
        {
            if (tax == "typed rate")
            {
                dto.LineItems.ForEach(x => (x.TaxRate, x.IsManualTaxRateOverride) = (7.5m, true));
            }
        }));
        second.Success.ShouldBeTrue();
        var draft = await ReloadAsync(second.ResultObject!.Id);

        var converted = await FactsAsync((await ConvertAsync(first)).Id);
        var ordered = await FactsAsync((await _store.PlaceOrderAsync(await _store.OpenLinkAsync(draft))).Id);

        bool IsShared(string fact) => !FactsOfOneWay.Contains(fact.Split('=')[0]) && !(currency == "GBP" && fact.Split('=')[0].EndsWith("InStoreCurrency", StringComparison.Ordinal));
        (converted, ordered) = (converted.Where(IsShared).ToList(), ordered.Where(IsShared).ToList());
        string.Join("\n", converted.Except(ordered).Order().Select(x => $"converted {x}")
            .Concat(ordered.Except(converted).Order().Select(x => $"ordered {x}"))).ShouldBe("");
        converted.Any(x => x.StartsWith($"Invoice.ExtendedData.{Constants.ExtendedDataKeys.HomeTaxRates}=", StringComparison.Ordinal))
            .ShouldBe(replacesHomeTax || (pricesIncludeTax && tax == "exempt"));
        converted.Contains($"Machine.ExtendedData.{Constants.ExtendedDataKeys.ReplacedHomeTaxRate}=20").ShouldBe(replacesHomeTax);
        converted.ShouldContain("Invoice.Culture=de-DE");
        converted.ShouldContain($"Machine.ExtendedData.{Constants.ExtendedDataKeys.IsPreOrder}=True");
    }

    /// <summary>The store starts or stops replacing its home tax after the quote. Its prices are still shown as quoted.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task HomeTaxIsReplacedInAnotherWaySinceTheQuote_TheOrderIsAsQuoted(bool wasReplaced, bool byLink)
    {
        _store.Settings.EnableCrossBorderDynamicVat = wasReplaced;
        var draft = await _store.CreateQuoteAsync(true, true, "GBP", "shop rate", QuoteStore.Address("DE"));
        _store.Settings.EnableCrossBorderDynamicVat = !wasReplaced;

        var invoice = byLink ? await _store.PlaceOrderAsync(await _store.OpenLinkAsync(draft)) : await ConvertAsync(draft);

        (invoice.Tax, invoice.Total).ShouldBe((draft.Tax, draft.Total));
        var facts = await FactsAsync(invoice.Id);
        facts.Contains($"Machine.ExtendedData.{Constants.ExtendedDataKeys.ReplacedHomeTaxRate}=20").ShouldBe(wasReplaced);
        facts.Any(x => x.StartsWith($"Invoice.ExtendedData.{Constants.ExtendedDataKeys.HomeTaxRates}=", StringComparison.Ordinal)).ShouldBe(wasReplaced);
    }

    public static TheoryData<bool, bool, bool, bool> DeliveryPrices()
    {
        var cases = new TheoryData<bool, bool, bool, bool>();
        for (var bits = 0; bits < 16; bits++)
        {
            cases.Add((bits & 8) != 0, (bits & 4) != 0, (bits & 2) != 0, (bits & 1) != 0);
        }

        return cases;
    }

    /// <summary>Documents show delivery without the tax that has a row of its own. They need to know how it was priced.</summary>
    [Theory]
    [MemberData(nameof(DeliveryPrices))]
    public async Task RowsOfTheOrderAddUp(bool pricesIncludeTax, bool deliveryIncludesTax, bool isExempt, bool byLink)
    {
        var draft = await _store.CreateQuoteAsync(pricesIncludeTax, deliveryIncludesTax, "GBP", isExempt ? "exempt" : "shop rate");
        var id = (byLink ? await _store.PlaceOrderAsync(await _store.OpenLinkAsync(draft)) : await ConvertAsync(draft)).Id;

        await using var db = _fixture.CreateDbContext();
        var invoice = await db.Invoices.AsNoTracking().Include(x => x.Orders)!.ThenInclude(x => x.LineItems).SingleAsync(x => x.Id == id);
        var currencies = _fixture.GetService<ICurrencyService>();
        var prices = ShownLinePrices.For(invoice, currencies);
        var delivery = ShownInvoiceCharges.For(invoice, prices, currencies).Shipping;
        (prices.SubTotal - prices.Discount + delivery + (pricesIncludeTax ? 0m : invoice.Tax)).ShouldBe(draft.Total);
        invoice.ExtendedData[TaxLifecycleExtendedDataKeys.ShippingPricesIncludeTax].UnwrapJsonElement().ShouldBe(deliveryIncludesTax);
        invoice.ExtendedData[Constants.ExtendedDataKeys.ShippingPricesIncludeTaxOverride].UnwrapJsonElement().ShouldBe(deliveryIncludesTax);
    }

    /// <summary>The store changes how it prices delivery after the quote. An order from it stays as quoted when staff edit it.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DeliveryIsPricedInAnotherWaySinceTheQuote_AnEditKeepsTheTotal(bool deliveryIncludedTax, bool byLink)
    {
        var draft = await _store.CreateQuoteAsync(false, deliveryIncludedTax, "GBP", "shop rate");
        _store.Settings.ShippingPricesIncludeTax = !deliveryIncludedTax;
        var invoiceId = (byLink ? await _store.PlaceOrderAsync(await _store.OpenLinkAsync(draft)) : await ConvertAsync(draft)).Id;
        _fixture.DbContext.ChangeTracker.Clear();

        var edited = await _fixture.GetService<IInvoiceEditService>().EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = invoiceId, AuthorId = Guid.NewGuid(), AuthorName = "Staff",
            Request = new EditInvoiceDto
            {
                EditReason = "Gift", CustomItems = [new AddCustomItemDto { Name = "Free gift", Sku = "GIFT", Price = 0m, Quantity = 1 }]
            }
        });

        edited.Success.ShouldBeTrue(edited.ErrorMessage);
        await using var db = _fixture.CreateDbContext();
        var invoice = await db.Invoices.AsNoTracking().Include(x => x.Orders!).ThenInclude(x => x.LineItems).SingleAsync(x => x.Id == invoiceId);
        invoice.Orders!.SelectMany(x => x.LineItems!).ShouldContain(x => x.Sku == "GIFT");
        (invoice.Tax, invoice.Total).ShouldBe((draft.Tax, draft.Total));
    }

    /// <summary>The Backoffice sends an item without a product without a type too. The buyer can order it like any other.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ItemsWithoutAProduct_AreCustomItems_ByBothWays(bool hasProduct, bool byLink)
    {
        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "shop rate", change: dto =>
        {
            (dto.LineItems[1].LineItemType, dto.LineItems[1].WarehouseId) = (new CreateDraftOrderLineItemDto().LineItemType, null);
            if (!hasProduct)
            {
                dto.LineItems.RemoveAt(0);
            }
        });

        var invoiceId = (byLink ? await _store.PlaceOrderAsync(await _store.OpenLinkAsync(draft)) : await ConvertAsync(draft)).Id;

        await using var db = _fixture.CreateDbContext();
        var invoice = await db.Invoices.AsNoTracking().Include(x => x.Orders!).ThenInclude(x => x.LineItems).SingleAsync(x => x.Id == invoiceId);
        (invoice.Tax, invoice.Total).ShouldBe((draft.Tax, draft.Total));
        var lines = invoice.Orders!.SelectMany(x => x.LineItems!).ToList();
        lines.Single(x => x.Name == "Stand").LineItemType.ShouldBe(LineItemType.Custom);
        lines.Count(x => x.LineItemType == LineItemType.Product).ShouldBe(hasProduct ? 1 : 0);
        invoice.Orders!.Sum(x => x.ShippingCost).ShouldBe(draft.ShippingAmount);
    }

    private async Task<Customer> AddCustomerAsync()
    {
        await using var db = _fixture.CreateDbContext();
        var customer = new Customer { Email = "buyer@example.com", HasAccountTerms = true, PaymentTermsDays = 30, PreferredCulture = "de-DE" };
        db.Customers.Add(customer);
        await db.SaveChangesAsync();
        return customer;
    }

    private async Task<DraftOrder> ReloadAsync(Guid id)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        return (await _fixture.GetService<IDraftOrderService>().GetByIdAsync(id))!;
    }

    private async Task<Invoice> ConvertAsync(DraftOrder draft)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        var converted = await _fixture.GetService<IDraftOrderService>().ConvertToInvoiceAsync(new ConvertDraftOrderParameters { DraftOrderId = draft.Id });
        converted.Success.ShouldBeTrue(string.Join("; ", converted.Messages.Select(x => x.Message)));
        return converted.ResultObject!;
    }

    private async Task<List<string>> FactsAsync(Guid invoiceId)
    {
        await using var db = _fixture.CreateDbContext();
        var invoice = await db.Invoices.Include(x => x.Orders!).ThenInclude(x => x.LineItems).SingleAsync(x => x.Id == invoiceId);
        List<string> facts = [];
        Add("Invoice", invoice);
        foreach (var order in invoice.Orders!)
        {
            Add("Order", order);
            foreach (var line in order.LineItems!)
            {
                Add(line.LineItemType == LineItemType.Discount ? "Discount" : line.Name!, line);
            }
        }

        return facts;

        void Add(string name, object entity)
        {
            foreach (var property in db.Entry(entity).Properties.Where(x => !OwnFacts.Contains(x.Metadata.Name)))
            {
                AddValue($"{name}.{property.Metadata.Name}", property.CurrentValue);
            }
        }

        void AddValue(string name, object? value)
        {
            switch (value.UnwrapJsonElement())
            {
                case null or "" or 0m or false: break;
                case Dictionary<string, object> values:
                    foreach (var (key, item) in values)
                    {
                        AddValue($"{name}.{key}", item);
                    }

                    break;
                case DateTime date: facts.Add($"{name}={date:yyyy-MM-dd}"); break;
                case decimal number: facts.Add($"{name}={number:0.############}"); break;
                case IEnumerable list and not string: facts.Add($"{name}={string.Join(", ", list.Cast<object>().Count())}"); break;
                case var other: facts.Add($"{name}={other}"); break;
            }
        }
    }
}
