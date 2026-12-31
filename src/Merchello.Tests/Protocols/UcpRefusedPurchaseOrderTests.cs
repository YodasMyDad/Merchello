using Merchello.Core;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.UCP.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// The buyer of an agent places a purchase order on the checkout page. Its number is saved before anybody knows whether the
/// order can be placed, so only an order that was accepted may be announced later.
/// </summary>
[Collection("Integration Tests")]
public class UcpRefusedPurchaseOrderTests(ServiceTestFixture fixture) : UcpAgentTestBase(fixture)
{
    [Fact]
    public async Task RefusedPurchaseOrder_IsNeverAnnounced()
    {
        await SubscribeAsync(Constants.WebhookTopics.OrderCreated);
        var (id, _) = await SavePurchaseOrderOnThePageAsync();

        await RunJobAsync();
        Json(await Adapter.GetSessionAsync(id.ToString(), Agent))["status"]!.GetValue<string>().ShouldNotBe("completed");

        (await StatusAsync(id)).ShouldBe("buyer_is_paying");
        (await AnnouncedAsync(Constants.WebhookTopics.OrderCreated)).ShouldBe(0);
    }

    /// <summary>The process stops after the order was accepted. The job need not wait to be sure.</summary>
    [Fact]
    public async Task AcceptedPurchaseOrder_IsAnnouncedByTheJob_WhenTheProcessStopped()
    {
        OfferPurchaseOrders();
        await SubscribeAsync(Constants.WebhookTopics.OrderCreated);
        var (id, invoiceId) = await SavePurchaseOrderOnThePageAsync();
        (await Fixture.GetService<IPaymentService>().ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = Constants.PaymentProviders.Aliases.Manual,
            MethodAlias = Constants.PaymentProviders.Aliases.PurchaseOrder,
            FormData = new() { [Constants.FormFields.PurchaseOrderNumber] = "PO-1" }
        })).Success.ShouldBeTrue();

        await RunJobAsync();
        await RunJobAsync();

        (await StatusAsync(id)).ShouldBe("completed");
        (await AnnouncedAsync(Constants.WebhookTopics.OrderCreated)).ShouldBe(1);
    }

    /// <summary>What the checkout page does up to the payment, a while ago.</summary>
    private async Task<(Guid SessionId, Guid InvoiceId)> SavePurchaseOrderOnThePageAsync()
    {
        var id = Guid.Parse((await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>());
        var basket = await Fixture.GetService<ICheckoutService>().GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = id });
        using (ProtocolExecutionContext.BeginScope())
        {
            var session = await Fixture.GetService<ICheckoutSessionService>().GetSessionAsync(id);
            var created = await Fixture.GetService<IInvoiceService>().CreateOrderFromBasketAsync(
                basket!, session, source: null, purchaseOrder: "PO-1", suppressNotifications: true);
            created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(m => m.Message)));
        }

        (await StatusAsync(id)).ShouldBe("buyer_is_paying", "control: the page has the session");
        await using var db = Fixture.CreateDbContext();
        var past = DateTimeOffset.UtcNow.AddMinutes(-3);
        await db.ProtocolSessions.Where(s => s.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.UpdatedAtUtc, past));
        return (id, await db.Invoices.Select(i => i.Id).SingleAsync());
    }

    private async Task RunJobAsync()
    {
        await using var scope = Fixture.ServiceProvider.CreateAsyncScope();
        await ActivatorUtilities.CreateInstance<UcpLatePaidOrders>(scope.ServiceProvider).FinishAsync(CancellationToken.None);
    }

    private async Task<string> StatusAsync(Guid id)
    {
        await using var db = Fixture.CreateDbContext();
        return await db.ProtocolSessions.Where(s => s.Id == id).Select(s => s.Status).SingleAsync();
    }
}
