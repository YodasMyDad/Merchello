using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Shared;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.GiftCards;

/// <summary>
/// The code of a bought gift card can be out already, so nobody can take the card off its order or change it, also not
/// with the API. The rest of the order can still be edited.
/// </summary>
[Collection("Integration Tests")]
public class GiftCardLineEditTests(ServiceTestFixture fixture) : PurchasedGiftCardTestBase(fixture), IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData("remove")]
    [InlineData("less")]
    [InlineData("more")]
    [InlineData("discount")]
    public async Task ChangeOfTheCard_IsRefused_AndThePreviewSaysSo(string change)
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, 2, jacketPrice: 30m);
        await PayAsync(invoice);
        (await GetCardsAsync(invoice)).Count.ShouldBe(2);
        var cardId = await GetLineIdAsync(invoice, "Gift card");
        var request = change switch
        {
            "remove" => new EditInvoiceDto { EditReason = "Edit", RemovedLineItems = [new RemoveLineItemDto { Id = cardId }] },
            "discount" => Change(cardId, discount: new LineItemDiscountDto { Type = DiscountValueType.FixedAmount, Value = 5m, Reason = "Nice" }),
            _ => Change(cardId, quantity: change == "less" ? 1 : 3)
        };

        var preview = await Fixture.GetService<IInvoiceEditService>().PreviewInvoiceEditAsync(invoice.Id, request);
        var result = await EditAsync(invoice, request);

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull().ShouldContain("'Gift card' because it is a gift card");
        preview.ShouldNotBeNull().Warnings.ShouldContain(result.ErrorMessage);
        await using var db = Fixture.CreateDbContext();
        (await db.Invoices.Where(i => i.Id == invoice.Id).Select(i => i.Total).SingleAsync()).ShouldBe(130m);
    }

    [Fact]
    public async Task ChangeOfAnotherLine_IsSaved()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, 2, jacketPrice: 30m);
        await PayAsync(invoice);
        var request = Change(await GetLineIdAsync(invoice, "Jacket"), quantity: 2);
        request.LineItems.Add(new EditLineItemDto { Id = await GetLineIdAsync(invoice, "Gift card"), Quantity = 2 }); // As it was

        var preview = await Fixture.GetService<IInvoiceEditService>().PreviewInvoiceEditAsync(invoice.Id, request);
        var result = await EditAsync(invoice, request);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        preview.ShouldNotBeNull().Warnings.ShouldBeEmpty();
        await using var db = Fixture.CreateDbContext();
        (await db.Invoices.Where(i => i.Id == invoice.Id).Select(i => i.Total).SingleAsync()).ShouldBe(160m);
    }

    private static EditInvoiceDto Change(Guid lineId, int? quantity = null, LineItemDiscountDto? discount = null) => new()
    {
        EditReason = "Edit",
        LineItems = [new EditLineItemDto { Id = lineId, Quantity = quantity, Discount = discount }]
    };

    private async Task<Guid> GetLineIdAsync(Invoice invoice, string name) =>
        (await GetOrdersAsync(invoice)).SelectMany(o => o.LineItems!).Single(l => l.Name == name).Id;

    private async Task<OperationResult<EditInvoiceResultDto>> EditAsync(Invoice invoice, EditInvoiceDto request)
    {
        var result = await Fixture.GetService<IInvoiceEditService>().EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = invoice.Id,
            AuthorId = Guid.NewGuid(),
            AuthorName = "Staff",
            Request = request
        });
        Fixture.DbContext.ChangeTracker.Clear();
        return result;
    }
}
