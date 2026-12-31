using Merchello.Core.Accounting.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Core.Returns.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.GiftCards;

/// <summary>
/// A jacket (150) and a gift card (50) are paid with one or two payments, the jacket is returned and refunded, and then
/// the hold on the order is lifted. The card must be issued, because every refund of the return was for the jacket.
/// </summary>
[Collection("Integration Tests")]
public class SplitReturnAndHeldGiftCardTests(ServiceTestFixture fixture) : PurchasedGiftCardTestBase(fixture), IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData(1)] // Control
    [InlineData(2)] // The refund is 100 of one payment and 50 of the other
    public async Task AReturnRefundedOverTwoPayments_StillExplainsTheRefund(int payments)
    {
        var invoice = await SeedAsync(OrderStatus.Pending, giftCards: 1, jacketPrice: 150m);
        await HoldAsync(invoice);
        for (var i = 0; i < payments; i++)
        {
            await PayAsync(invoice, invoice.Total / payments);
        }

        var ret = new Return
        {
            InvoiceId = invoice.Id, CustomerId = invoice.CustomerId, RmaNumber = "RMA-1",
            Status = ReturnStatus.Received, RefundAmount = 150m, CurrencyCode = "GBP"
        };
        await using (var db = Fixture.CreateDbContext())
        {
            db.Returns.Add(ret);
            await db.SaveChangesAsync();
        }

        using (var scope = Fixture.CreateScope())
        {
            var result = await scope.ServiceProvider.GetRequiredService<IReturnService>().ProcessRefundAsync(
                new ProcessReturnRefundParameters { ReturnId = ret.Id, OverrideRefundAmount = 150m, IsManualRefund = true });
            result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
            result.ResultObject!.Status.ShouldBe(ReturnStatus.Completed);
        }

        await ReleaseAsync(invoice);

        using var after = Fixture.CreateScope();
        (await after.ServiceProvider.GetRequiredService<IPurchasedGiftCardService>().GetWaitingAsync(invoice.Id)).ShouldBeEmpty();
        (await GetCardsAsync(invoice)).Count.ShouldBe(1);
    }
}
