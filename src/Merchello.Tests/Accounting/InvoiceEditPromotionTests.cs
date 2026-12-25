using System.Globalization;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Tests.Checkout;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting;

/// <summary>
/// After staff edit an order, a promotion is worth what the edited lines earn, and the preview shows what is saved.
/// </summary>
[Collection("Integration Tests")]
public class InvoiceEditPromotionTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData(MixedTaxBasisStore.PercentageCode)]
    [InlineData(MixedTaxBasisStore.FixedCode)]
    [InlineData(MixedTaxBasisStore.BuyXGetYCode)]
    public async Task ChangedQuantities_CostWhatCheckoutChargesForThem(string code)
    {
        foreach (var (storeGross, listGross) in new[] { (false, false), (true, true), (true, false), (false, true) })
        {
            foreach (var isExempt in new[] { false, true })
            {
                foreach (var (list, store) in new[] { (1, 1), (4, 2), (2, 5) })
                {
                    using var shop = await MixedTaxBasisStore.CreateAsync(fixture, "GBP", storeGross, listGross, 40m, 25m, fixedDiscount: 7.5m);
                    var buyer = isExempt ? shop.ExemptBuyer : shop.Buyer;
                    var expected = await shop.CheckOutAsync(await shop.FillBasketAsync(
                        buyer, list, store, code == MixedTaxBasisStore.BuyXGetYCode && list < 2 ? null : code));
                    var invoice = await shop.CheckOutAsync(await shop.FillBasketAsync(buyer, 3, 3, code));

                    var after = await EditAsync(invoice.Id, new EditInvoiceDto
                    {
                        LineItems =
                        [
                            new EditLineItemDto { Id = GetLine(invoice, shop.ListProduct.Id).Id, Quantity = list },
                            new EditLineItemDto { Id = GetLine(invoice, shop.StoreProduct.Id).Id, Quantity = store }
                        ]
                    });

                    (after.Total, after.Tax, after.Discount).ShouldBe(
                        (expected.Total, expected.Tax, expected.Discount),
                        $"{code} {list}/{store} store gross={storeGross} list gross={listGross} exempt={isExempt}");
                }
            }
        }
    }

    [Theory]
    [InlineData(DiscountCategory.AmountOffOrder, DiscountValueType.Percentage, 10, 90)]
    [InlineData(DiscountCategory.AmountOffOrder, DiscountValueType.FixedAmount, 15, 85)]
    [InlineData(DiscountCategory.AmountOffProducts, DiscountValueType.Percentage, 10, 90)]
    [InlineData(DiscountCategory.AmountOffProducts, DiscountValueType.FixedAmount, 15, 85)]
    [InlineData(DiscountCategory.AmountOffProducts, DiscountValueType.Free, 0, 0)]
    public async Task AutomaticPromotion_FollowsTheQuantity(DiscountCategory category, DiscountValueType valueType, int value, int expectedTotal)
    {
        using var shop = await CreateShopAsync();
        var discount = await AddPromotionAsync(category, valueType, value);
        var invoice = await shop.CheckOutAsync(await FillAsync(shop, 0, 2));

        var after = await SetQuantityAsync(invoice, shop.StoreProduct.Id, 1);

        after.Total.ShouldBe(expectedTotal);
        await using var db = fixture.CreateDbContext();
        (await db.DiscountUsages.SingleAsync(u => u.DiscountId == discount.Id && u.InvoiceId == invoice.Id)).Amount.ShouldBe(100m - expectedTotal);
    }

    [Fact]
    public async Task RemovedLine_LeavesThePercentageOfTheRest()
    {
        using var shop = await CreateShopAsync();
        await AddPromotionAsync(DiscountCategory.AmountOffOrder, DiscountValueType.Percentage, 20);
        var invoice = await shop.CheckOutAsync(await FillAsync(shop, 1, 1));
        invoice.Total.ShouldBe(120m);

        var after = await EditAsync(invoice.Id, new EditInvoiceDto { RemovedLineItems = [new RemoveLineItemDto { Id = GetLine(invoice, shop.ListProduct.Id).Id }] });

        after.Total.ShouldBe(80m);
    }

    [Fact]
    public async Task ForeignCurrency_FollowsTheQuantity()
    {
        using var shop = await CreateShopAsync();
        await AddPromotionAsync(DiscountCategory.AmountOffOrder, DiscountValueType.Percentage, 10);
        var invoice = await shop.CheckOutAsync(await FillAsync(shop, 0, 3));
        await using (var db = fixture.CreateDbContext())
        {
            // The same order placed in US dollars: 1 USD is 0.8 GBP
            var stored = await db.Invoices.Include(i => i.Orders)!.ThenInclude(o => o.LineItems).SingleAsync(i => i.Id == invoice.Id);
            (stored.CurrencyCode, stored.StoreCurrencyCode, stored.PricingExchangeRate) = ("USD", "GBP", 0.8m);
            foreach (var line in stored.Orders!.SelectMany(o => o.LineItems!))
            {
                line.AmountInStoreCurrency = line.Amount;
                line.Amount /= 0.8m;
            }

            await db.SaveChangesAsync();
        }

        var after = await SetQuantityAsync(invoice, shop.StoreProduct.Id, 1);

        (after.Total, after.Discount, after.TotalInStoreCurrency).ShouldBe((112.5m, 12.5m, 90m));
    }

    [Theory]
    [InlineData(DiscountRequirementType.MinimumPurchaseAmount, 150)]
    [InlineData(DiscountRequirementType.MinimumQuantity, 2)]
    public async Task OrderBelowTheMinimum_LosesThePromotion(DiscountRequirementType requirement, int minimum)
    {
        using var shop = await CreateShopAsync();
        var discount = await AddPromotionAsync(DiscountCategory.AmountOffOrder, DiscountValueType.Percentage, 10, d => (d.RequirementType, d.RequirementValue) = (requirement, minimum));
        var invoice = await shop.CheckOutAsync(await FillAsync(shop, 0, 3));

        (await SetQuantityAsync(invoice, shop.StoreProduct.Id, 2)).Total.ShouldBe(180m);
        var request = new EditInvoiceDto { LineItems = [new EditLineItemDto { Id = GetLine(invoice, shop.StoreProduct.Id).Id, Quantity = 1 }] };
        var preview = await fixture.GetService<IInvoiceEditService>().PreviewInvoiceEditAsync(invoice.Id, request);
        preview!.Warnings.ShouldContain(w => w.Contains(discount.Name) && w.Contains("minimum"));
        preview.Discounts!.ShouldHaveSingleItem().IsRemoved.ShouldBeTrue();

        var after = await EditAsync(invoice.Id, request);

        after.Total.ShouldBe(100m);
        GetDiscounts(after).ShouldBeEmpty();
        await using var db = fixture.CreateDbContext();
        (await db.DiscountUsages.AnyAsync(u => u.DiscountId == discount.Id && u.InvoiceId == invoice.Id)).ShouldBeFalse();
    }

    /// <summary>The customer keeps the deal they bought under, also when the shop has changed or deleted it.</summary>
    [Theory]
    [InlineData("changed")]
    [InlineData("expired")]
    [InlineData("deleted")]
    public async Task PromotionThatNoLongerRuns_StillFollowsTheLines(string what)
    {
        foreach (var category in new[] { DiscountCategory.AmountOffOrder, DiscountCategory.AmountOffProducts })
        {
            using var shop = await CreateShopAsync();
            var discount = await AddPromotionAsync(category, DiscountValueType.Percentage, 10);
            var invoice = await shop.CheckOutAsync(await FillAsync(shop, 0, 2));
            await using (var db = fixture.CreateDbContext())
            {
                var stored = await db.Discounts.SingleAsync(d => d.Id == discount.Id);
                stored.Value = what == "changed" ? 50m : stored.Value;
                stored.Status = what == "expired" ? DiscountStatus.Expired : stored.Status;
                if (what == "deleted")
                {
                    db.DiscountUsages.RemoveRange(db.DiscountUsages.Where(u => u.DiscountId == discount.Id));
                    db.Discounts.Remove(stored);
                }

                await db.SaveChangesAsync();
            }

            (await SetQuantityAsync(invoice, shop.StoreProduct.Id, 1)).Total.ShouldBe(90m, $"{category}");
        }
    }

    [Fact]
    public async Task AddedProduct_EarnsThePromotionToo()
    {
        using var shop = await CreateShopAsync();
        await AddPromotionAsync(DiscountCategory.AmountOffProducts, DiscountValueType.Percentage, 10);
        var invoice = await shop.CheckOutAsync(await FillAsync(shop, 0, 1));

        var after = await EditAsync(invoice.Id, new EditInvoiceDto { ProductsToAdd = [Add(shop, shop.ListProduct, 1)] });

        after.Total.ShouldBe(135m);
        GetDiscounts(after).Select(d => d.Amount).ShouldBe([-10m, -5m], ignoreOrder: true);
    }

    [Fact]
    public async Task PromotionTakenOffByStaff_DoesNotComeBack()
    {
        using var shop = await CreateShopAsync();
        await AddPromotionAsync(DiscountCategory.AmountOffProducts, DiscountValueType.Percentage, 10);
        var invoice = await shop.CheckOutAsync(await FillAsync(shop, 1, 1));
        var line = GetLine(invoice, shop.StoreProduct.Id);

        var without = await EditAsync(invoice.Id, new EditInvoiceDto { LineItems = [new EditLineItemDto { Id = line.Id, Quantity = 2, ShouldRemoveDiscount = true }] });
        without.Total.ShouldBe(245m);

        (await SetQuantityAsync(invoice, shop.StoreProduct.Id, 3)).Total.ShouldBe(345m);
    }

    /// <summary>4 x 100 with 2 off each is 392. One of them is 98, not 92.</summary>
    [Fact]
    public async Task DiscountPerUnitTypedByStaff_CountsForTheNewQuantity()
    {
        using var shop = await CreateShopAsync();
        var invoice = await shop.CheckOutAsync(await FillAsync(shop, 0, 4));
        var line = GetLine(invoice, shop.StoreProduct.Id);
        var typed = new LineItemDiscountDto { Type = DiscountValueType.FixedAmount, Value = 2m, Reason = "Damaged box" };
        (await EditAsync(invoice.Id, new EditInvoiceDto { LineItems = [new EditLineItemDto { Id = line.Id, Discount = typed }] })).Total.ShouldBe(392m);

        (await SetQuantityAsync(invoice, shop.StoreProduct.Id, 1)).Total.ShouldBe(98m);
        (await SetQuantityAsync(invoice, shop.StoreProduct.Id, 3)).Total.ShouldBe(294m);
    }

    [Fact]
    public async Task OrderDiscountTypedByStaff_StaysAsTyped()
    {
        using var shop = await CreateShopAsync();
        await AddPromotionAsync(DiscountCategory.AmountOffOrder, DiscountValueType.Percentage, 10);
        var invoice = await shop.CheckOutAsync(await FillAsync(shop, 0, 3));
        await EditAsync(invoice.Id, new EditInvoiceDto { OrderDiscounts = [new LineItemDiscountDto { Type = DiscountValueType.FixedAmount, Value = 25m, Reason = "Late" }] });

        var after = await SetQuantityAsync(invoice, shop.StoreProduct.Id, 1);

        after.Total.ShouldBe(65m);
        GetDiscounts(after).Select(d => d.Amount).ShouldBe([-10m, -25m], ignoreOrder: true);
    }

    [Fact]
    public async Task PaidOrder_KeepsConsistentTotals()
    {
        using var shop = await CreateShopAsync();
        await AddPromotionAsync(DiscountCategory.AmountOffOrder, DiscountValueType.Percentage, 10);
        var invoice = await shop.CheckOutAsync(await FillAsync(shop, 0, 2));
        (await fixture.GetService<IPaymentService>().RecordManualPaymentAsync(
            new RecordManualPaymentParameters { InvoiceId = invoice.Id, Amount = 180m, PaymentMethod = "Bank" })).Success.ShouldBeTrue();

        var after = await SetQuantityAsync(invoice, shop.StoreProduct.Id, 1);

        (after.SubTotal, after.Discount, after.AdjustedSubTotal, after.Total).ShouldBe((100m, 10m, 90m, 90m));
        var details = await fixture.GetService<IInvoiceEditService>().PreviewInvoiceEditAsync(invoice.Id, new EditInvoiceDto());
        (details!.AmountPaid, details.CreditDue).ShouldBe((180m, 90m));
    }

    /// <summary>An order from an older version holds only the amount and the percentage it came from.</summary>
    [Fact]
    public async Task OldOrderWithoutTheDiscount_FollowsItsPercentage()
    {
        fixture.ResetDatabase();
        var builder = fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: 90m);
        var warehouse = builder.CreateWarehouse("Main", "GB");
        var order = builder.CreateOrder(invoice, warehouse, builder.CreateShippingOption("Free", warehouse, fixedCost: 0m), OrderStatus.Pending);
        var line = builder.CreateLineItem(order, name: "Item", quantity: 10, amount: 10m, isTaxable: false, taxRate: 0m);
        var discount = builder.CreateDiscountLineItem(order, line, 10m);
        discount.ExtendedData["DiscountValueType"] = "FixedAmount";
        discount.ExtendedData["DiscountValue"] = 10m;
        discount.ExtendedData["PromotionalDiscountValueType"] = "Percentage";
        discount.ExtendedData["PromotionalDiscountValue"] = "10";
        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();

        (await EditAsync(invoice.Id, new EditInvoiceDto())).Total.ShouldBe(90m);
        (await EditAsync(invoice.Id, new EditInvoiceDto { LineItems = [new EditLineItemDto { Id = line.Id, Quantity = 1 }] })).Total.ShouldBe(9m);
    }

    /// <summary>A shop with prices without tax, for an exempt buyer: every total is simply the prices less the discount.</summary>
    private Task<MixedTaxBasisStore> CreateShopAsync() =>
        MixedTaxBasisStore.CreateAsync(fixture, "GBP", false, false, 50m, 100m);

    private static Task<Basket> FillAsync(MixedTaxBasisStore shop, int listQuantity, int storeQuantity) =>
        shop.FillBasketAsync(shop.ExemptBuyer, listQuantity, storeQuantity);

    private async Task<Discount> AddPromotionAsync(DiscountCategory category, DiscountValueType valueType, decimal value, Action<Discount>? change = null)
    {
        var created = await fixture.GetService<IDiscountService>().CreateAsync(new CreateDiscountParameters
        {
            Name = "Summer sale",
            Category = category,
            Method = DiscountMethod.Automatic,
            ValueType = valueType,
            Value = value,
            StartsAt = DateTime.UtcNow.AddMinutes(-5),
            RequirementType = DiscountRequirementType.None,
            CanCombineWithOrderDiscounts = true,
            Priority = 1000
        });
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(m => m.Message)));
        await using var db = fixture.CreateDbContext();
        var discount = await db.Discounts.SingleAsync(d => d.Id == created.ResultObject!.Id);
        if (change != null)
        {
            change(discount);
            await db.SaveChangesAsync();
        }

        fixture.DbContext.ChangeTracker.Clear();
        return discount;
    }

    private static AddProductToOrderDto Add(MixedTaxBasisStore shop, Product product, int quantity) =>
        new() { ProductId = product.Id, Quantity = quantity, WarehouseId = shop.Warehouse.Id, ShippingOptionId = shop.Delivery.Id };

    private static LineItem GetLine(Invoice invoice, Guid productId) =>
        invoice.Orders!.SelectMany(o => o.LineItems!).Single(l => l.ProductId == productId);

    private static List<LineItem> GetDiscounts(Invoice invoice) =>
        invoice.Orders!.SelectMany(o => o.LineItems!).Where(l => l.LineItemType == LineItemType.Discount).ToList();

    private Task<Invoice> SetQuantityAsync(Invoice invoice, Guid productId, int quantity) =>
        EditAsync(invoice.Id, new EditInvoiceDto { LineItems = [new EditLineItemDto { Id = GetLine(invoice, productId).Id, Quantity = quantity }] });

    /// <summary>Saves an edit and checks that staff were shown the amounts that are saved.</summary>
    private async Task<Invoice> EditAsync(Guid invoiceId, EditInvoiceDto request)
    {
        request.EditReason = "Changed by phone";
        var edits = fixture.GetService<IInvoiceEditService>();
        var stored = GetDiscounts(await LoadAsync(invoiceId));
        var preview = await edits.PreviewInvoiceEditAsync(invoiceId, request);
        var result = await edits.EditInvoiceAsync(new EditInvoiceParameters { InvoiceId = invoiceId, AuthorId = Guid.NewGuid(), AuthorName = "Staff", Request = request });
        result.Success.ShouldBeTrue(result.ErrorMessage);
        fixture.DbContext.ChangeTracker.Clear();
        var saved = await LoadAsync(invoiceId);
        (preview!.Total, preview.Tax, preview.SubTotal, preview.DiscountTotal, preview.AdjustedSubTotal)
            .ShouldBe((saved.Total, saved.Tax, saved.SubTotal, saved.Discount, saved.AdjustedSubTotal));
        var savedDiscounts = GetDiscounts(saved);
        preview.Discounts!.Select(d => (d.Id, d.Amount, d.Value, d.IsRemoved)).ShouldBe(
            stored.Select(d => savedDiscounts.SingleOrDefault(s => s.Id == d.Id) is { } after
                ? (d.Id, -after.Amount, Convert.ToDecimal(after.ExtendedData["DiscountValue"].UnwrapJsonElement(), CultureInfo.InvariantCulture), false)
                : (d.Id, 0m, 0m, true)),
            ignoreOrder: true);
        if (savedDiscounts.All(d => stored.Any(s => s.Id == d.Id) && string.IsNullOrEmpty(d.DependantLineItemSku)))
        {
            preview.Discounts!.Sum(d => d.Amount).ShouldBe(preview.DiscountTotal);
        }

        return saved;
    }

    private async Task<Invoice> LoadAsync(Guid invoiceId)
    {
        await using var db = fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().Include(i => i.Orders)!.ThenInclude(o => o.LineItems).SingleAsync(i => i.Id == invoiceId);
    }
}
