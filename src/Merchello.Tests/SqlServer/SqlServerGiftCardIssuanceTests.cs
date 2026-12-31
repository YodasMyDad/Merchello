using Merchello.Core.Accounting.Models;
using Merchello.Core.GiftCards.Handlers;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.SqlServer;

/// <summary>
/// Two servers work on the same gift cards at the same moment. Between servers only the database keeps them apart.
/// </summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class SqlServerGiftCardIssuanceTests(SqlServerFixture fixture)
{
    [SqlServerFact]
    public async Task SameCardOnManyServers_IsIssuedOnce()
    {
        var services = fixture.ResetServices();
        var (invoice, line, _) = await SeedAsync(services);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => IssueAsync(services, invoice, line))));

        results.ShouldAllBe(card => card != null);
        results.Select(card => card!.Id).Distinct().Count().ShouldBe(1);
        await using var db = services.CreateDbContext();
        (await db.GiftCards.CountAsync()).ShouldBe(1);
    }

    [SqlServerFact]
    public async Task SameCodeOnManyServers_IsSavedOnce_WithoutADatabaseError()
    {
        var services = fixture.ResetServices();

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            using var scope = services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IGiftCardService>().CreateGiftCardAsync(
                new CreateGiftCardParameters { InitialBalance = 10m, CurrencyCode = "GBP", CustomCode = "SUMMER-SECRET-1" });
        })));

        // The database itself never had to refuse one: EF Core would log its message, which holds the code.
        results.Count(r => r.Success).ShouldBe(1);
        results.Where(r => !r.Success).ShouldAllBe(r => r.Messages.Single().Message == "A gift card with this code already exists.");
    }

    /// <summary>
    /// One server has just checked that the card is paid for, when another one refunds it.
    /// </summary>
    [SqlServerFact]
    public async Task RefundWhileTheCardIsBeingSaved_StillCancelsTheCard()
    {
        var services = fixture.ResetServices();
        var (invoice, line, payment) = await SeedAsync(services);
        var hasChecked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var issue = Task.Run(() => IssueAsync(services, invoice, line, async () =>
        {
            hasChecked.TrySetResult();
            await Task.Delay(1500);
        }));
        await hasChecked.Task;

        var refund = await RefundAsync(services, invoice, payment);
        using (var scope = services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<GiftCardRefundClawbackHandler>()
                .HandleAsync(new PaymentRefundedNotification(payment, refund), CancellationToken.None);
        }

        (await issue).ShouldNotBeNull();
        await using var db = services.CreateDbContext();
        (await db.GiftCards.SingleAsync()).Status.ShouldBe(GiftCardStatus.Cancelled);
    }

    private static async Task<GiftCard?> IssueAsync(ServiceTestFixture services, Invoice invoice, LineItem line, Func<Task>? afterCheck = null)
    {
        using var scope = services.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IGiftCardService>().CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 50m,
            CurrencyCode = "GBP",
            SourceInvoiceId = invoice.Id,
            SourceLineItemId = line.Id,
            IssuanceIndex = 0,
            IsStillWanted = async (_, _) =>
            {
                await (afterCheck?.Invoke() ?? Task.CompletedTask);
                return true;
            }
        });
        return result.ResultObject;
    }

    private static async Task<Payment> RefundAsync(ServiceTestFixture services, Invoice invoice, Payment payment)
    {
        var refund = new Payment
        {
            InvoiceId = invoice.Id,
            ParentPaymentId = payment.Id,
            Amount = -50m,
            CurrencyCode = "GBP",
            PaymentType = PaymentType.Refund,
            PaymentSuccess = true
        };
        await using var db = services.CreateDbContext();
        db.Payments.Add(refund);
        await db.SaveChangesAsync();
        return refund;
    }

    private static async Task<(Invoice Invoice, LineItem Line, Payment Payment)> SeedAsync(ServiceTestFixture services)
    {
        var data = services.CreateDataBuilder();
        var invoice = data.CreateInvoice(total: 50m);
        var order = data.CreateOrder(invoice, status: OrderStatus.ReadyToFulfill);
        var line = data.CreateLineItem(order, null, name: "Gift card", quantity: 1, amount: 50m, taxRate: 0m);
        line.LineItemType = LineItemType.GiftCard;
        var payment = data.CreatePayment(invoice);
        await data.SaveChangesAsync();
        services.DbContext.ChangeTracker.Clear();
        return (invoice, line, payment);
    }
}
