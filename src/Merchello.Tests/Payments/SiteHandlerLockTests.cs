using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// Handlers of a customer's own site that make or pay an invoice while Merchello makes or pays one.
/// </summary>
[Collection("Integration Tests")]
public class SiteHandlerLockTests : IClassFixture<SiteHandlersFixture>
{
    private readonly SiteHandlersFixture _fixture;

    public SiteHandlerLockTests(SiteHandlersFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public void TheHandlersOfTheSite_AreSeen_SoAPaymentLeavesItsTransactionForThem() =>
        ((INotificationHandlerLookup)_fixture.GetService<IMerchelloNotificationPublisher>())
            .HasHandlers<PaymentCreatingNotification>().ShouldBeTrue();

    /// <summary>For example a site that makes a second invoice for the deposit.</summary>
    [Fact]
    public async Task AHandlerThatMakesAnInvoiceWhileOneIsMade_DoesNotWaitForItself()
    {
        var data = _fixture.CreateDataBuilder();
        data.CreateShippingOption("Post", data.CreateWarehouse("Main", "GB"), fixedCost: 0m);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var made = 0;
        _fixture.Handlers.On<InvoiceSavingNotification>(async _ =>
        {
            if (Interlocked.Increment(ref made) == 1)
            {
                (await CreateManualOrderAsync()).Success.ShouldBeTrue();
            }
        });

        var order = Together.StartRequest(CreateManualOrderAsync);
        await Together.ShouldFinishAsync(("order", order));

        (await order).Success.ShouldBeTrue((await order).ErrorMessage);
        await using var db = _fixture.CreateDbContext();
        (await db.Invoices.Select(i => i.InvoiceNumber).Distinct().CountAsync()).ShouldBe(2);
    }

    /// <summary>
    /// The one circle that a site can still make: two handlers that can stop a payment and first pay each other's
    /// invoice. It ends, and money that was taken is recorded.
    /// </summary>
    [Fact]
    public async Task HandlersThatPayEachOthersInvoices_EndByThemselves_AndEveryPaymentIsRecorded()
    {
        var data = _fixture.CreateDataBuilder();
        var first = data.CreateInvoice("a@example.com", total: 10m);
        var second = data.CreateInvoice("b@example.com", total: 10m);
        while (ReferenceEquals(InvoicePaymentLocks.GetLock(first.Id), InvoicePaymentLocks.GetLock(second.Id)))
        {
            second.Id = Guid.NewGuid();
        }

        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        using var both = new CountdownEvent(2);
        _fixture.Handlers.On<PaymentCreatingNotification>(async n =>
        {
            if (n.Payment.TransactionId!.StartsWith("outer", StringComparison.Ordinal))
            {
                both.Signal();
                await Task.Run(both.Wait);
                (await RecordAsync(n.Payment.InvoiceId == first.Id ? second.Id : first.Id, $"inner-{n.Payment.InvoiceId:N}")).Success.ShouldBeTrue();
            }
        });

        var results = await Task.WhenAll(
            Together.StartRequest(() => RecordAsync(first.Id, "outer-1")),
            Together.StartRequest(() => RecordAsync(second.Id, "outer-2"))).WaitAsync(TimeSpan.FromMinutes(4));

        results.ShouldAllBe(r => r.Success);
        await using var db = _fixture.CreateDbContext();
        (await db.Payments.CountAsync()).ShouldBe(4);

        async Task<CrudResult<Payment>> RecordAsync(Guid invoiceId, string transactionId)
        {
            using var scope = _fixture.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
            {
                InvoiceId = invoiceId,
                ProviderAlias = "manual",
                TransactionId = transactionId,
                Amount = 5m
            });
        }
    }

    private async Task<OperationResult<CreateManualOrderResultDto>> CreateManualOrderAsync()
    {
        using var scope = _fixture.CreateScope();
        var address = new AddressDto { Name = "A", Email = "a@example.com", AddressOne = "1", TownCity = "London", PostalCode = "E1 1AA", CountryCode = "GB" };
        return await scope.ServiceProvider.GetRequiredService<IInvoiceService>().CreateManualOrderAsync(
            new CreateManualOrderDto { BillingAddress = address, ShippingAddress = address }, authorId: null, authorName: "Sam");
    }
}
