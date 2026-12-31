using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Webhooks.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// The job of a real site, with its real services and handlers, finishes orders whose work was interrupted.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class InterruptedOrderHttpTests(MerchelloHttpFixture site)
{
    [Fact]
    public async Task TheJobOfTheSite_AnnouncesTheOrder_AndFinishesTheRenewal()
    {
        Guid invoiceId = default, orderId = default, renewalId = default, renewalOrderId = default, subscriptionId = default, productId = default;
        var interrupted = UnfinishedWork.Start(DateTime.UtcNow.AddHours(-1));
        await site.SeedAsync(data =>
        {
            var invoice = data.CreateInvoice();
            interrupted.Set(invoice.ExtendedData, UnfinishedWork.AnnouncementsKey);
            interrupted.Set(invoice.ExtendedData, UnfinishedWork.SubmissionKey);
            invoice.ExtendedData[Constants.ExtendedDataKeys.NotificationsPublished] = true;
            (invoiceId, orderId) = (invoice.Id, data.CreateOrder(invoice, status: OrderStatus.ReadyToFulfill).Id);

            var warehouse = data.CreateWarehouse();
            var product = data.CreateProduct("Renewed", data.CreateProductRoot("Renewed", data.CreateTaxGroup("None", 0m)), 10m);
            data.CreateProductWarehouse(product, warehouse, stock: 10, trackStock: true);
            var renewal = data.CreateInvoice();
            interrupted.Set(renewal.ExtendedData, UnfinishedWork.RenewalKey);
            var order = data.CreateOrder(renewal, warehouse, status: OrderStatus.ReadyToFulfill);
            var line = data.CreateLineItem(order, product, quantity: 2);
            UnreservedStock.Set(order, [KeyValuePair.Create(line.Id, 2)]);
            (renewalId, renewalOrderId, productId) = (renewal.Id, order.Id, product.Id);
        });
        await ChangeAsync(async db =>
        {
            var customerId = await db.Invoices.Where(i => i.Id == renewalId).Select(i => i.CustomerId).SingleAsync();
            var subscription = new Subscription
            {
                CustomerId = customerId,
                ProductId = productId,
                PlanName = "Monthly",
                PaymentProviderAlias = "stripe",
                ProviderSubscriptionId = $"sub_{Guid.NewGuid():N}"
            };
            subscriptionId = subscription.Id;
            db.Subscriptions.Add(subscription);
            db.SubscriptionInvoices.Add(new SubscriptionInvoice { SubscriptionId = subscription.Id, InvoiceId = renewalId });
            foreach (var topic in new[] { "order.created", "subscription.renewed" })
            {
                db.WebhookSubscriptions.Add(new WebhookSubscription
                {
                    Id = Guid.NewGuid(),
                    Name = "Interrupted",
                    Topic = topic,
                    TargetUrl = "https://127.0.0.1:1/hook",
                    Secret = "secret",
                    IsActive = true
                });
            }

            return await db.SaveChangesAsync();
        });
        var job = ActivatorUtilities.CreateInstance<UnfinishedOrderJob>(site.Services);

        await job.FinishInterruptedWorkAsync(CancellationToken.None);
        await job.FinishInterruptedWorkAsync(CancellationToken.None);

        var (deliveries, marks, renewed, reserved) = await ReadAsync(async db => (
            await db.OutboundDeliveries.AsNoTracking()
                .Where(d => d.EntityId == orderId || d.EntityId == subscriptionId)
                .Select(d => d.Topic)
                .ToListAsync(),
            await db.Invoices.AsNoTracking().Where(i => i.Id == invoiceId || i.Id == renewalId).Select(i => i.ExtendedData).ToListAsync(),
            await db.Orders.AsNoTracking().SingleAsync(o => o.Id == renewalOrderId),
            await db.ProductWarehouses.Where(pw => pw.ProductId == productId).Select(pw => pw.ReservedStock).SingleAsync()));
        deliveries.ShouldBe(["order.created", "subscription.renewed"], ignoreOrder: true);
        marks.SelectMany(m => m.Keys).ShouldNotContain(key => key.StartsWith(UnfinishedWork.KeyPrefix));
        reserved.ShouldBe(2);
        UnreservedStock.Has(renewed).ShouldBeFalse();
        await ChangeAsync(db => db.WebhookSubscriptions.Where(w => w.Name == "Interrupted").ExecuteDeleteAsync());
    }

    private Task ChangeAsync(Func<MerchelloDbContext, Task<int>> change) => ReadAsync(change);

    private async Task<T> ReadAsync<T>(Func<MerchelloDbContext, Task<T>> read)
    {
        await using var services = site.Services.CreateAsyncScope();
        using var scope = services.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope();
        var result = await scope.ExecuteWithContextAsync(read);
        scope.Complete();
        return result;
    }
}
