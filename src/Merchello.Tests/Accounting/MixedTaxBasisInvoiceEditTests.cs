using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Discounts.Models;
using Merchello.Tests.Checkout;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting;

/// <summary>
/// Staff edit an invoice that holds, or comes to hold, prices with and without tax. What the preview shows is what is
/// saved, and going back gives the first total again.
/// </summary>
[Collection("Integration Tests")]
public class MixedTaxBasisInvoiceEditTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData(true, false, false, null)]
    [InlineData(false, true, true, null)]
    [InlineData(true, false, true, MixedTaxBasisStore.PercentageCode)]
    [InlineData(false, true, false, MixedTaxBasisStore.PercentageCode)]
    [InlineData(true, false, false, MixedTaxBasisStore.FixedCode)]
    [InlineData(false, true, true, MixedTaxBasisStore.FixedCode)]
    [InlineData(true, false, false, MixedTaxBasisStore.BuyXGetYCode)]
    [InlineData(false, true, false, MixedTaxBasisStore.BuyXGetYCode)]
    public async Task ANote_ChangesNoAmount(bool storeGross, bool listGross, bool isExempt, string? code)
    {
        using var store = await MixedTaxBasisStore.CreateAsync(fixture, "GBP", storeGross, listGross, 123.77m, 31.93m, fixedDiscount: 7.77m, delivery: 4.99m);
        var invoice = await store.CheckOutAsync(await store.FillBasketAsync(isExempt ? store.ExemptBuyer : store.Buyer, 3, 7, code, 4.99m));

        var after = await EditAsync(invoice.Id, new EditInvoiceDto { EditReason = "Only a note" });

        (after.Total, after.Tax, after.SubTotal, after.Discount, after.AdjustedSubTotal, after.TotalInStoreCurrency)
            .ShouldBe((invoice.Total, invoice.Tax, invoice.SubTotal, invoice.Discount, invoice.AdjustedSubTotal, invoice.TotalInStoreCurrency));
    }

    /// <summary>
    /// 100 net with 5% VAT and 10 off is 94.50. A product with a price that includes tax makes the invoice count with
    /// tax: 200 net is then 225, so the 10 becomes 11.25. Taking the product off again must give 10 and 94.50, however
    /// often it happens.
    /// </summary>
    [Fact]
    public async Task AddingAndRemovingAProduct_KeepsTheEnteredDiscount()
    {
        using var store = await MixedTaxBasisStore.CreateAsync(fixture, "GBP", false, true, 120m, 100m);
        var invoice = await store.CheckOutAsync(await store.FillBasketAsync(store.Buyer, 0, 1));
        var before = await EditAsync(invoice.Id, new EditInvoiceDto
        {
            EditReason = "Goodwill",
            OrderDiscounts = [new LineItemDiscountDto { Type = DiscountValueType.FixedAmount, Value = 10m, Reason = "Goodwill" }]
        });
        (before.Total, before.Discount, before.PricesIncludeTax).ShouldBe((94.5m, 10m, false));

        for (var round = 0; round < 3; round++)
        {
            var with = await EditAsync(invoice.Id, new EditInvoiceDto { EditReason = "Add", ProductsToAdd = [Add(store, store.ListProduct, 1)] });
            (with.Total, with.Discount, with.PricesIncludeTax).ShouldBe((213.75m, 11.25m, true));
            GetDiscount(with).ExtendedData["DiscountValue"].ToString().ShouldBe("10");

            var added = with.Orders!.SelectMany(o => o.LineItems!).Single(l => l.ProductId == store.ListProduct.Id);
            var after = await EditAsync(invoice.Id, new EditInvoiceDto { EditReason = "Remove", RemovedLineItems = [new RemoveLineItemDto { Id = added.Id }] });
            (after.Total, after.Tax, after.Discount, after.PricesIncludeTax).ShouldBe((before.Total, before.Tax, before.Discount, false));
            GetDiscount(after).Amount.ShouldBe(-10m);
        }
    }

    [Theory]
    [InlineData(true, 225.5)]
    [InlineData(false, 270.6)]
    public async Task RemovingTheLastPriceWithTax_ShowsTheSavedTotal(bool isExempt, decimal expectedTotal)
    {
        // At checkout: 3 x 90 + 20% VAT is 324, 2 x 105 is 210, and 10% off was 53.40 with VAT.
        // Left are 324 - 53.40 = 270.60, or 270 - 44.50 = 225.50 without VAT.
        using var store = await MixedTaxBasisStore.CreateAsync(fixture, "GBP", true, false, 90m, 105m);
        var invoice = await store.CheckOutAsync(await store.FillBasketAsync(isExempt ? store.ExemptBuyer : store.Buyer, 3, 2, MixedTaxBasisStore.PercentageCode));
        var gross = invoice.Orders!.SelectMany(o => o.LineItems!).Single(l => l.ProductId == store.StoreProduct.Id);

        var after = await EditAsync(invoice.Id, new EditInvoiceDto { EditReason = "Remove", RemovedLineItems = [new RemoveLineItemDto { Id = gross.Id }] });

        after.Total.ShouldBe(expectedTotal);
    }

    /// <summary>
    /// Three edits after each other on generated invoices. A new quantity for a line with a fixed discount per unit is
    /// left out: its preview is wrong for every invoice, not only for these.
    /// </summary>
    [Theory]
    [InlineData("GBP", 101)]
    [InlineData("GBP", 102)]
    [InlineData("GBP", 103)]
    [InlineData("JPY", 104)]
    [InlineData("KWD", 105)]
    public async Task GeneratedEdits_ShowWhatIsSaved(string currency, int seed)
    {
        var random = new Random(seed);
        var unit = currency switch { "JPY" => 1m, "KWD" => 0.001m, _ => 0.01m };
        for (var i = 0; i < 25; i++)
        {
            var storeGross = random.Next(2) == 0;
            var isExempt = random.Next(4) == 0;
            using var store = await MixedTaxBasisStore.CreateAsync(
                fixture, currency, storeGross, !storeGross, random.Next(1000, 20000) * unit, random.Next(1000, 20000) * unit, fixedDiscount: random.Next(1, 900) * unit, delivery: 500 * unit);
            store.SetShippingPricesIncludeTax(random.Next(2) == 0);
            var code = random.Next(3) switch { 0 => null, 1 => MixedTaxBasisStore.PercentageCode, _ => MixedTaxBasisStore.FixedCode };
            var (listQuantity, storeQuantity) = random.Next(3) switch { 0 => (0, 3), 1 => (3, 0), _ => (random.Next(1, 5), random.Next(1, 5)) };
            var invoice = await store.CheckOutAsync(
                await store.FillBasketAsync(isExempt ? store.ExemptBuyer : store.Buyer, listQuantity, storeQuantity, code, 500 * unit));
            for (var step = 0; step < 3; step++)
            {
                var request = CreateEdit(random, store, await LoadAsync(invoice.Id), unit);
                var after = await EditAsync(invoice.Id, request);
                if (isExempt || request.ShouldRemoveTax)
                {
                    after.Tax.ShouldBe(0m, request.EditReason);
                    isExempt = true;
                }
            }
        }
    }

    private static EditInvoiceDto CreateEdit(Random random, MixedTaxBasisStore store, Invoice invoice, decimal unit)
    {
        var lines = invoice.Orders!.SelectMany(o => o.LineItems!).ToList();
        var products = lines.Where(l => l.LineItemType == LineItemType.Product).ToList();
        var request = new EditInvoiceDto { EditReason = $"Edit of {invoice.Total}:" };
        if (random.Next(2) == 0)
        {
            var product = random.Next(2) == 0 ? store.ListProduct : store.StoreProduct;
            request.ProductsToAdd = [Add(store, product, random.Next(1, 4))];
            request.EditReason += $" add {product.Name};";
        }

        if (random.Next(3) == 0)
        {
            var isFixed = random.Next(2) == 0;
            var value = random.Next(1, 10) * (isFixed ? 100 * unit : 1m);
            request.OrderDiscounts = [new LineItemDiscountDto { Type = isFixed ? DiscountValueType.FixedAmount : DiscountValueType.Percentage, Value = value, Reason = "Goodwill" }];
            request.EditReason += $" order discount {value} fixed={isFixed};";
        }

        var withoutOwnDiscount = products
            .Where(p => !lines.Any(d => d.LineItemType == LineItemType.Discount && (d.DependantLineItemSku == p.Sku || d.GetParentLineItemId() == p.Id)))
            .ToList();
        if (withoutOwnDiscount.Count > 0 && random.Next(3) == 0)
        {
            var line = withoutOwnDiscount[random.Next(withoutOwnDiscount.Count)];
            request.LineItems =
            [
                new EditLineItemDto
                {
                    Id = line.Id,
                    Quantity = random.Next(1, 6),
                    Discount = random.Next(2) == 0 ? new LineItemDiscountDto { Type = DiscountValueType.Percentage, Value = random.Next(1, 50) } : null
                }
            ];
            request.EditReason += $" {line.Name} x{request.LineItems[0].Quantity} -{request.LineItems[0].Discount?.Value}%;";
        }
        else if (products.Count > 1 && random.Next(3) == 0)
        {
            request.RemovedLineItems = [new RemoveLineItemDto { Id = products[0].Id }];
            request.EditReason += $" remove {products[0].Name};";
        }

        if (random.Next(6) == 0)
        {
            request.ShouldRemoveTax = true;
            request.EditReason += " remove tax;";
        }

        return request;
    }

    private static AddProductToOrderDto Add(MixedTaxBasisStore store, Merchello.Core.Products.Models.Product product, int quantity) =>
        new() { ProductId = product.Id, Quantity = quantity, WarehouseId = store.Warehouse.Id, ShippingOptionId = store.Delivery.Id };

    private static LineItem GetDiscount(Invoice invoice) =>
        invoice.Orders!.SelectMany(o => o.LineItems!).Single(l => l.LineItemType == LineItemType.Discount);

    /// <summary>Saves an edit and checks that staff were shown the amounts that are saved.</summary>
    private async Task<Invoice> EditAsync(Guid invoiceId, EditInvoiceDto request)
    {
        var edits = fixture.GetService<IInvoiceEditService>();
        var preview = await edits.PreviewInvoiceEditAsync(invoiceId, request);
        var result = await edits.EditInvoiceAsync(new EditInvoiceParameters { InvoiceId = invoiceId, AuthorId = Guid.NewGuid(), AuthorName = "Staff", Request = request });
        result.Success.ShouldBeTrue(result.ErrorMessage);
        fixture.DbContext.ChangeTracker.Clear();
        var saved = await LoadAsync(invoiceId);
        (preview!.Total, preview.Tax, preview.SubTotal, preview.AdjustedSubTotal, preview.PricesIncludeTax)
            .ShouldBe((saved.Total, saved.Tax, saved.SubTotal, saved.AdjustedSubTotal, saved.PricesIncludeTax), request.EditReason);
        return saved;
    }

    private async Task<Invoice> LoadAsync(Guid invoiceId)
    {
        await using var db = fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().Include(i => i.Orders)!.ThenInclude(o => o.LineItems).SingleAsync(i => i.Id == invoiceId);
    }
}
