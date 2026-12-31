using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Shared;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// Goods of 100 (20% tax) and a gift card of 100. A discount on the whole order counts the gift card, a minimum does not.
/// Staff who edit an order get what checkout gives, and every discount line holds what is taken off.
/// </summary>
[Collection("Integration Tests")]
public class GiftCardOrderDiscountTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>, IDisposable
{
    private const string Code = "WHOLEORDER";

    // The settings of the shop stay in place until the test has edited the order.
    private MixedTaxBasisStore? _store;

    public void Dispose() => _store?.Dispose();

    [Theory]
    [InlineData(true, false, 10, false, 20, 180)]
    [InlineData(true, true, 10, false, 20, 165)]
    [InlineData(false, false, 10, false, 20, 198)]
    [InlineData(false, true, 10, false, 20, 180)]
    [InlineData(true, false, 10, true, 20, 180)]
    [InlineData(true, true, 10, true, 20, 165)]
    [InlineData(false, false, 10, true, 20, 198)]
    [InlineData(false, true, 10, true, 20, 180)]
    public async Task Percentage_CountsTheGiftCard_InCheckoutAndForStaff(bool isGross, bool isExempt, int percentage, bool isAutomatic, int off, int total)
    {
        var checkout = await CheckOutWithDiscountAsync(isGross, isExempt, DiscountValueType.Percentage, percentage, isAutomatic);
        ShouldTakeOff(checkout, off, total);

        ShouldTakeOff(await EditAsync(await CheckOutAsync(isGross, isExempt), Add(DiscountValueType.Percentage, percentage)), off, total);
    }

    [Theory]
    [InlineData(true, false, 50)]
    [InlineData(true, true, 45.83)]
    [InlineData(false, false, 55)]
    [InlineData(false, true, 50)]
    public async Task FixedAmount_CanTakeFromTheGiftCard_InCheckoutAndForStaff(bool isGross, bool isExempt, double total)
    {
        var checkout = await CheckOutWithDiscountAsync(isGross, isExempt, DiscountValueType.FixedAmount, 150m);
        ShouldTakeOff(checkout, 150m, (decimal)total);

        ShouldTakeOff(await EditAsync(await CheckOutAsync(isGross, isExempt), Add(DiscountValueType.FixedAmount, 150m)), 150m, (decimal)total);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task FreeOrder_IsRefusedInCheckout_AndIsEverythingForStaff(bool isGross, bool isExempt)
    {
        (await TryCodeAsync(isGross, isExempt, DiscountValueType.Free, 0m)).ShouldBeNull();

        ShouldTakeOff(await EditAsync(await CheckOutAsync(isGross, isExempt), Add(DiscountValueType.Free, 0m)), 200m, 0m);
    }

    [Theory]
    [InlineData(true, false, DiscountRequirementType.MinimumPurchaseAmount, 150)]
    [InlineData(true, true, DiscountRequirementType.MinimumPurchaseAmount, 150)]
    [InlineData(false, false, DiscountRequirementType.MinimumPurchaseAmount, 150)]
    [InlineData(false, true, DiscountRequirementType.MinimumPurchaseAmount, 150)]
    [InlineData(true, false, DiscountRequirementType.MinimumQuantity, 2)]
    [InlineData(false, false, DiscountRequirementType.MinimumQuantity, 2)]
    public async Task Minimum_LeavesTheGiftCardOut_InCheckoutAndForStaff(bool isGross, bool isExempt, DiscountRequirementType type, int minimum)
    {
        (await TryCodeAsync(isGross, isExempt, DiscountValueType.Percentage, 10m, type, minimum)).ShouldBeNull();

        var invoiceId = await CheckOutAsync(isGross, isExempt);
        await CreateDiscountAsync(DiscountValueType.Percentage, 10m, false, type, minimum);
        var request = new EditInvoiceDto { EditReason = "Code", OrderDiscountCodes = [Code] };
        (await fixture.GetService<IInvoiceEditService>().PreviewInvoiceEditAsync(invoiceId, request))!.DiscountTotal.ShouldBe(0m);
        fixture.DbContext.ChangeTracker.Clear();
        (await SaveAsync(invoiceId, request)).Success.ShouldBeFalse();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task CodeAddedByStaff_IsWorthWhatItIsInCheckout(bool isGross, bool isExempt)
    {
        var checkout = await CheckOutWithDiscountAsync(isGross, isExempt, DiscountValueType.Percentage, 10m);
        var invoiceId = await CheckOutAsync(isGross, isExempt);
        await CreateDiscountAsync(DiscountValueType.Percentage, 10m);

        var edited = await EditAsync(invoiceId, new EditInvoiceDto { EditReason = "Code", OrderDiscountCodes = [Code] });

        ShouldTakeOff(edited, checkout.Discount, checkout.Total);
    }

    /// <summary>Several discounts can be worth more than the order. The lines still hold what is taken off.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task DiscountsTogether_NeverExceedTheOrder(bool isGross, bool isExempt)
    {
        var invoiceId = await CheckOutAsync(isGross, isExempt);
        var request = Add(DiscountValueType.Percentage, 60m);
        request.OrderDiscounts.Add(new LineItemDiscountDto { Type = DiscountValueType.Percentage, Value = 60m, Reason = "Second" });
        request.OrderDiscounts.Add(new LineItemDiscountDto { Type = DiscountValueType.FixedAmount, Value = 30m, Reason = "Third" });

        var edited = await EditAsync(invoiceId, request);

        ShouldTakeOff(edited, 200m, 0m);
        Rows(edited).Select(d => -d.Amount).OrderDescending().ShouldBe([120m, 80m, 0m]);

        // Without the first one, the others count in full again.
        var first = Rows(edited).Single(d => d.Amount == -120m);
        edited = await EditAsync(invoiceId, new EditInvoiceDto { EditReason = "Less", RemovedOrderDiscounts = [first.Id] });
        Rows(edited).Select(d => -d.Amount).OrderDescending().ShouldBe([120m, 30m]);
        edited.Discount.ShouldBe(150m);
    }

    [Fact]
    public async Task FixedAmountAboveTheOrder_IsLimited_AndCountsInFullWhenTheOrderGrows()
    {
        var invoiceId = await CheckOutAsync(isGross: true, isExempt: false);

        var edited = await EditAsync(invoiceId, Add(DiscountValueType.FixedAmount, 250m));
        ShouldTakeOff(edited, 200m, 0m);
        var opened = (await fixture.GetService<IInvoiceEditService>().GetInvoiceForEditAsync(invoiceId))!;
        opened.OrderDiscounts.Single().Amount.ShouldBe(200m);
        fixture.DbContext.ChangeTracker.Clear();

        ShouldTakeOff(await EditAsync(invoiceId, SetGoods(edited, 2)), 250m, 50m);
    }

    /// <summary>10% of 200 of goods and the gift card of 100.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MoreGoods_KeepThePercentageOfTheWholeOrder(bool isFromCheckout)
    {
        var invoice = isFromCheckout
            ? await CheckOutWithDiscountAsync(true, false, DiscountValueType.Percentage, 10m)
            : await EditAsync(await CheckOutAsync(isGross: true, isExempt: false), Add(DiscountValueType.Percentage, 10m));

        ShouldTakeOff(await EditAsync(invoice.Id, SetGoods(invoice, 2)), 30m, 270m);
    }

    /// <summary>
    /// Earlier versions saved 10 on the line and took off 20. Opening the order changes nothing. The preview shows the
    /// line that saving will store. The total was right and stays.
    /// </summary>
    [Fact]
    public async Task OlderOrder_KeepsItsLineUntilStaffSaveAnEdit()
    {
        var invoiceId = await CheckOutAsync(isGross: true, isExempt: false);
        await EditAsync(invoiceId, Add(DiscountValueType.Percentage, 10m));
        await using (var db = fixture.CreateDbContext())
        {
            (await db.LineItems.SingleAsync(l => l.Order!.InvoiceId == invoiceId && l.LineItemType == LineItemType.Discount)).Amount = -10m;
            await db.SaveChangesAsync();
        }

        var edits = fixture.GetService<IInvoiceEditService>();
        var opened = (await edits.GetInvoiceForEditAsync(invoiceId))!;
        opened.OrderDiscounts.Single().Amount.ShouldBe(10m);
        opened.Total.ShouldBe(180m);
        fixture.DbContext.ChangeTracker.Clear();
        Rows(await LoadAsync(invoiceId)).Single().Amount.ShouldBe(-10m);

        var request = new EditInvoiceDto { EditReason = "Note" };
        var preview = (await edits.PreviewInvoiceEditAsync(invoiceId, request))!;
        preview.Discounts!.Single().ShownAmount.ShouldBe(20m);
        preview.Total.ShouldBe(180m);
        fixture.DbContext.ChangeTracker.Clear();

        ShouldTakeOff(await EditAsync(invoiceId, request), 20m, 180m);
    }

    private static void ShouldTakeOff(Invoice invoice, decimal off, decimal total)
    {
        Rows(invoice).Sum(d => -d.Amount * d.Quantity).ShouldBe(off);
        invoice.Discount.ShouldBe(off);
        invoice.Total.ShouldBe(total);
    }

    private static List<LineItem> Rows(Invoice invoice) =>
        invoice.Orders!.SelectMany(o => o.LineItems!).Where(l => l.LineItemType == LineItemType.Discount).ToList();

    private static EditInvoiceDto Add(DiscountValueType type, decimal value) => new()
    {
        EditReason = "Sorry",
        OrderDiscounts = [new LineItemDiscountDto { Type = type, Value = value, Reason = "Sorry" }]
    };

    private static EditInvoiceDto SetGoods(Invoice invoice, int quantity) => new()
    {
        EditReason = "More",
        LineItems = [new EditLineItemDto { Id = invoice.Orders!.SelectMany(o => o.LineItems!).Single(l => l.LineItemType == LineItemType.Product).Id, Quantity = quantity }]
    };

    /// <summary>Previews and saves, and checks that both say the same.</summary>
    private async Task<Invoice> EditAsync(Guid invoiceId, EditInvoiceDto request)
    {
        var preview = (await fixture.GetService<IInvoiceEditService>().PreviewInvoiceEditAsync(invoiceId, request))!;
        fixture.DbContext.ChangeTracker.Clear();
        var saved = await SaveAsync(invoiceId, request);
        saved.Success.ShouldBeTrue(saved.ErrorMessage);
        fixture.DbContext.ChangeTracker.Clear();

        var invoice = await LoadAsync(invoiceId);
        new[] { preview.SubTotal, preview.DiscountTotal, preview.Tax, preview.Total }
            .ShouldBe([invoice.SubTotal, invoice.Discount, invoice.Tax, invoice.Total]);
        foreach (var discount in preview.Discounts!.Where(d => !d.IsRemoved))
        {
            discount.Amount.ShouldBe(-Rows(invoice).Single(r => r.Id == discount.Id).Amount);
        }

        return invoice;
    }

    private Task<OperationResult<EditInvoiceResultDto>> SaveAsync(Guid invoiceId, EditInvoiceDto request) =>
        fixture.GetService<IInvoiceEditService>().EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = invoiceId,
            AuthorId = Guid.NewGuid(),
            AuthorName = "Staff",
            Request = request
        });

    private async Task<Guid> CheckOutAsync(bool isGross, bool isExempt)
    {
        var store = await CreateStoreAsync(isGross);
        return (await store.CheckOutAsync(await FillBasketAsync(store, isExempt))).Id;
    }

    private async Task<Invoice> CheckOutWithDiscountAsync(bool isGross, bool isExempt, DiscountValueType type, decimal value, bool isAutomatic = false)
    {
        var store = await CreateStoreAsync(isGross);
        await CreateDiscountAsync(type, value, isAutomatic);
        var basket = await FillBasketAsync(store, isExempt);
        var discounts = fixture.GetService<ICheckoutDiscountService>();
        if (isAutomatic)
        {
            basket = await discounts.RefreshAutomaticDiscountsAsync(basket, "GB");
        }
        else
        {
            var applied = await discounts.ApplyDiscountCodeAsync(basket, Code, "GB");
            applied.Success.ShouldBeTrue(string.Join("; ", applied.Messages.Select(m => m.Message)));
            basket = applied.ResultObject!;
        }

        await store.CalculateAsync(basket);
        await store.SaveAsync(basket);
        return await LoadAsync((await store.CheckOutAsync(basket)).Id);
    }

    /// <returns>The basket, or null when checkout refuses the code.</returns>
    private async Task<Basket?> TryCodeAsync(
        bool isGross, bool isExempt, DiscountValueType type, decimal value, DiscountRequirementType requirement = DiscountRequirementType.None, decimal? minimum = null)
    {
        var store = await CreateStoreAsync(isGross);
        await CreateDiscountAsync(type, value, false, requirement, minimum);
        var applied = await fixture.GetService<ICheckoutDiscountService>().ApplyDiscountCodeAsync(await FillBasketAsync(store, isExempt), Code, "GB");
        return applied.Success ? applied.ResultObject : null;
    }

    private async Task<MixedTaxBasisStore> CreateStoreAsync(bool isGross)
    {
        _store?.Dispose();
        _store = null;
        return _store = await MixedTaxBasisStore.CreateAsync(fixture, "GBP", isGross, isGross, 100m, 100m, listCurrency: "GBP");
    }

    private static async Task<Basket> FillBasketAsync(MixedTaxBasisStore store, bool isExempt)
    {
        var basket = await store.FillBasketAsync(isExempt ? store.ExemptBuyer : store.Buyer, 1, 1);
        basket.LineItems.Single(l => l.ProductId == store.StoreProduct.Id).LineItemType = LineItemType.GiftCard;
        await store.CalculateAsync(basket);
        await store.SaveAsync(basket);
        return basket;
    }

    private async Task CreateDiscountAsync(
        DiscountValueType type, decimal value, bool isAutomatic = false, DiscountRequirementType requirement = DiscountRequirementType.None, decimal? minimum = null)
    {
        var created = await fixture.GetService<IDiscountService>().CreateAsync(new CreateDiscountParameters
        {
            Name = Code,
            Code = isAutomatic ? null : Code,
            Category = DiscountCategory.AmountOffOrder,
            Method = isAutomatic ? DiscountMethod.Automatic : DiscountMethod.Code,
            ValueType = type,
            Value = value,
            RequirementType = requirement,
            RequirementValue = minimum,
            StartsAt = DateTime.UtcNow.AddHours(-1)
        });
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(m => m.Message)));
        fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<Invoice> LoadAsync(Guid invoiceId)
    {
        await using var db = fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().Include(i => i.Orders)!.ThenInclude(o => o.LineItems).SingleAsync(i => i.Id == invoiceId);
    }
}
