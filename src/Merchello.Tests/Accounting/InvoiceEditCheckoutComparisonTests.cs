using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Tests.Checkout;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.Accounting;

[Collection("Integration Tests")]
public class InvoiceEditCheckoutComparisonTests(ServiceTestFixture fixture, ITestOutputHelper output) : IClassFixture<ServiceTestFixture>
{
    /// <summary>Stacked automatic promotions: an edit to q2 costs what checkout charges for q2, when the same promotions apply.</summary>
    [Theory]
    [InlineData(1, true)] [InlineData(2, true)] [InlineData(3, true)] [InlineData(4, false)] [InlineData(5, false)] [InlineData(6, false)]
    public async Task StackedPromotions_EqualCheckout(int seed, bool exempt)
    {
        var random = new Random(seed * 7919);
        var bad = new List<string>();
        var compared = 0;
        for (var i = 0; i < 40; i++)
        {
            bool storeGross = random.Next(2) == 0, listGross = random.Next(2) == 0;
            using var shop = await MixedTaxBasisStore.CreateAsync(fixture, "GBP", storeGross, listGross, random.Next(500, 20000) / 100m, random.Next(500, 20000) / 100m);
            var what = $"[{seed}/{i} storeGross={storeGross} listGross={listGross} exempt={exempt}] ";
            var count = random.Next(1, 4);
            for (var n = 0; n < count; n++)
            {
                var category = random.Next(2) == 0 ? DiscountCategory.AmountOffOrder : DiscountCategory.AmountOffProducts;
                var type = random.Next(2) == 0 ? DiscountValueType.Percentage : DiscountValueType.FixedAmount;
                var value = type == DiscountValueType.Percentage ? random.Next(1, 40) : random.Next(50, 900) / 100m;
                var target = category == DiscountCategory.AmountOffProducts && random.Next(2) == 0 ? shop.ListProduct.Id : (Guid?)null;
                var priority = random.Next(1, 5) * 100;
                await AddAsync(category, type, value, priority, target);
                what += $"{category} {type} {value} p{priority} target={(target != null ? "list" : "all")}; ";
            }

            var buyer = exempt ? shop.ExemptBuyer : shop.Buyer;
            var (a1, b1, a2, b2) = (random.Next(1, 6), random.Next(1, 6), random.Next(1, 6), random.Next(1, 6));
            var expected = await shop.CheckOutAsync(await shop.FillBasketAsync(buyer, a2, b2));
            var invoice = await shop.CheckOutAsync(await shop.FillBasketAsync(buyer, a1, b1));
            var request = new EditInvoiceDto
            {
                EditReason = "x",
                LineItems = [new EditLineItemDto { Id = Line(invoice, shop.ListProduct.Id).Id, Quantity = a2 }, new EditLineItemDto { Id = Line(invoice, shop.StoreProduct.Id).Id, Quantity = b2 }]
            };
            var preview = await fixture.GetService<IInvoiceEditService>().PreviewInvoiceEditAsync(invoice.Id, request);
            var after = await EditAsync(invoice.Id, request);
            if ((preview!.Total, preview.Tax, preview.DiscountTotal) != (after.Total, after.Tax, after.Discount)) bad.Add(what + $"PREVIEW {preview.Total}/{preview.Tax}/{preview.DiscountTotal} saved {after.Total}/{after.Tax}/{after.Discount}");
            if (Ids(invoice).SetEquals(Ids(expected)))
            {
                compared++;
                if (Math.Abs(after.Total - expected.Total) > 0.02m || Math.Abs(after.Discount - expected.Discount) > 0.02m)
                    bad.Add(what + $"{a1}/{b1}->{a2}/{b2} edited {after.Total}/{after.Tax}/{after.Discount} checkout {expected.Total}/{expected.Tax}/{expected.Discount} was {invoice.Total}/{invoice.Discount}\n    E {Dump(after)}\n    C {Dump(expected)}");
            }

            // Nothing changed: nothing may move
            var again = await EditAsync(invoice.Id, new EditInvoiceDto { EditReason = "note" });
            if (Money(again) != Money(after)) bad.Add(what + "NOOP moved " + Money(after) + " to " + Money(again));

            // Back to the start restores the start
            var back = await EditAsync(invoice.Id, new EditInvoiceDto { EditReason = "x", LineItems = [new EditLineItemDto { Id = request.LineItems[0].Id, Quantity = a1 }, new EditLineItemDto { Id = request.LineItems[1].Id, Quantity = b1 }] });
            if (Math.Abs(back.Total - invoice.Total) > 0.02m) bad.Add(what + $"BACK {invoice.Total} became {back.Total}");
        }

        output.WriteLine($"compared {compared}, bad {bad.Count}");
        foreach (var line in bad) output.WriteLine(line);
        bad.ShouldBeEmpty();
        compared.ShouldBeGreaterThan(20);
    }

    /// <summary>Old orders: any stored shape of a discount, no line touched.</summary>
    [Theory]
    [InlineData("deleted")] [InlineData("limit")] [InlineData("expired")] [InlineData("noid")] [InlineData("nokeys")]
    public async Task NoOpEdit_OldOrder(string what)
    {
        var random = new Random(what.Length * 31);
        for (var i = 0; i < 12; i++)
        {
            using var shop = await MixedTaxBasisStore.CreateAsync(fixture, "GBP", random.Next(2) == 0, random.Next(2) == 0, random.Next(500, 20000) / 100m, random.Next(500, 20000) / 100m);
            await AddAsync(DiscountCategory.AmountOffOrder, DiscountValueType.Percentage, 13, 100, null);
            await AddAsync(DiscountCategory.AmountOffProducts, DiscountValueType.Percentage, 7, 200, null);
            var invoice = await shop.CheckOutAsync(await shop.FillBasketAsync(random.Next(2) == 0 ? shop.Buyer : shop.ExemptBuyer, 3, 2));
            await using (var db = fixture.CreateDbContext())
            {
                if (what == "deleted") { db.DiscountUsages.RemoveRange(db.DiscountUsages); db.Discounts.RemoveRange(db.Discounts); }
                foreach (var d in await db.Discounts.ToListAsync())
                {
                    if (what == "limit") { d.TotalUsageLimit = 1; d.PerCustomerUsageLimit = 1; }
                    if (what == "expired") { d.Status = DiscountStatus.Expired; d.EndsAt = DateTime.UtcNow.AddDays(-1); }
                }
                foreach (var l in (await db.Orders.Include(o => o.LineItems).Where(o => o.InvoiceId == invoice.Id).ToListAsync()).SelectMany(o => o.LineItems!).Where(l => l.LineItemType == LineItemType.Discount))
                {
                    if (what is "noid" or "nokeys") foreach (var key in l.ExtendedData.Keys.Where(k => what == "nokeys" || k.Contains("DiscountId")).ToList()) l.ExtendedData.Remove(key);
                    l.ExtendedData = new Dictionary<string, object>(l.ExtendedData);
                }
                await db.SaveChangesAsync();
            }
            fixture.DbContext.ChangeTracker.Clear();
            var start = await LoadAsync(invoice.Id);
            var request = new EditInvoiceDto { EditReason = "note" };
            var preview = await fixture.GetService<IInvoiceEditService>().PreviewInvoiceEditAsync(invoice.Id, request);
            var after = await EditAsync(invoice.Id, request);
            Money(after).ShouldBe(Money(start), what);
            (preview!.Total, preview.Tax).ShouldBe((after.Total, after.Tax));
            Dump(after).ShouldBe(Dump(start));

            // and the same quantity typed again is no change either
            var line = Line(invoice, shop.ListProduct.Id);
            Money(await EditAsync(invoice.Id, new EditInvoiceDto { EditReason = "same", LineItems = [new EditLineItemDto { Id = line.Id, Quantity = 3 }] })).ShouldBe(Money(start), what);
            var changed = await EditAsync(invoice.Id, new EditInvoiceDto { EditReason = "up", LineItems = [new EditLineItemDto { Id = line.Id, Quantity = 6 }] });
            output.WriteLine($"{what} {start.Total}/{start.Discount} x2-> {changed.Total}/{changed.Discount}");
            changed.Total.ShouldBeGreaterThan(start.Total);
        }
    }

    private async Task AddAsync(DiscountCategory category, DiscountValueType type, decimal value, int priority, Guid? product)
    {
        var created = await fixture.GetService<IDiscountService>().CreateAsync(new CreateDiscountParameters
        {
            Name = $"{category} {type} {value}", Category = category, Method = DiscountMethod.Automatic, ValueType = type, Value = value,
            StartsAt = DateTime.UtcNow.AddMinutes(-5), CanCombineWithOrderDiscounts = true, CanCombineWithProductDiscounts = true, CanCombineWithShippingDiscounts = true, Priority = priority,
            TargetRules = product == null ? null : [new CreateDiscountTargetRuleParameters { TargetType = DiscountTargetType.SpecificProducts, TargetIds = [product.Value] }]
        });
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(m => m.Message)));
        fixture.DbContext.ChangeTracker.Clear();
    }

    private static (decimal, decimal, decimal, decimal) Money(Invoice i) => (i.Total, i.Tax, i.Discount, i.SubTotal);
    private static HashSet<string> Ids(Invoice i) => Discounts(i).Select(d => d.Name!).ToHashSet();
    private static List<LineItem> Discounts(Invoice i) => i.Orders!.SelectMany(o => o.LineItems!).Where(l => l.LineItemType == LineItemType.Discount).ToList();
    private static LineItem Line(Invoice i, Guid productId) => i.Orders!.SelectMany(o => o.LineItems!).Single(l => l.ProductId == productId);
    private static string Dump(Invoice i) => string.Join(" | ", i.Orders!.SelectMany(o => o.LineItems!).OrderBy(l => l.LineItemType).ThenBy(l => l.Name).ThenBy(l => l.Amount).Select(l => $"{l.Name} {l.Quantity}x{l.Amount}"));

    private async Task<Invoice> EditAsync(Guid id, EditInvoiceDto request)
    {
        var result = await fixture.GetService<IInvoiceEditService>().EditInvoiceAsync(new EditInvoiceParameters { InvoiceId = id, AuthorId = Guid.NewGuid(), AuthorName = "Staff", Request = request });
        result.Success.ShouldBeTrue(result.ErrorMessage);
        fixture.DbContext.ChangeTracker.Clear();
        return await LoadAsync(id);
    }

    private async Task<Invoice> LoadAsync(Guid id)
    {
        await using var db = fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().Include(i => i.Orders)!.ThenInclude(o => o.LineItems).SingleAsync(i => i.Id == id);
    }
}
