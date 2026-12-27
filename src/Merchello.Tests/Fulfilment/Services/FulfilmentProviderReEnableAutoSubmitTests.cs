using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Providers.SupplierDirect;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Models;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.Fulfilment.Providers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Services;
using Xunit;

namespace Merchello.Tests.Fulfilment.Services;

[Collection("Integration Tests")]
public class FulfilmentProviderReEnableAutoSubmitTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Fact]
    public async Task PaidOrderWhileProviderDisabled_AutoSubmitsOnceProviderIsReEnabled_AndSkipsCancelled()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();

        var data = fixture.CreateDataBuilder();
        var supplier = data.CreateSupplier();
        supplier.ExtendedData[SupplierDirectExtendedDataKeys.Profile] = new SupplierDirectProfile
        {
            SubmissionTrigger = SupplierDirectSubmissionTrigger.OnPaid
        }.ToJson();

        var config = data.CreateFulfilmentProviderConfiguration(
            SupplierDirectProviderDefaults.ProviderKey,
            "ShipBob UK",
            isEnabled: false);
        var warehouse = data.CreateWarehouse(supplier: supplier);
        data.AssignFulfilmentProviderToWarehouse(warehouse, config);
        var shippingOption = data.CreateShippingOption(warehouse: warehouse);

        // Order 1: paid while disabled -> should auto-submit once re-enabled
        var invoice1 = data.CreateInvoice(total: 50m);
        var order1 = data.CreateOrder(invoice1, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        data.CreateLineItem(order1, name: "Jacket", amount: 50m);
        data.CreatePayment(invoice1, amount: 50m);

        // Order 2: paid while disabled, then cancelled before re-enable -> must NOT submit
        var invoice2 = data.CreateInvoice(total: 30m);
        var order2 = data.CreateOrder(invoice2, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        data.CreateLineItem(order2, name: "Hat", amount: 30m);
        data.CreatePayment(invoice2, amount: 30m);

        await data.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();

        var provider = new TestFulfilmentProvider();
        var isProviderEnabled = false;
        fixture.FulfilmentProviderManagerMock
            .Setup(m => m.GetConfiguredProviderAsync(config.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                config.IsEnabled = isProviderEnabled;
                return new RegisteredFulfilmentProvider(provider, config);
            });

        var submissionService = fixture.GetService<IFulfilmentSubmissionService>();

        // Initial payment-time attempts fail because provider is disabled, stamping WaitingForEnabledProviderKey
        (await submissionService.SubmitOrderAsync(new SubmitFulfilmentOrderParameters
        {
            OrderId = order1.Id,
            Source = FulfilmentSubmissionSource.PaymentCreated,
            RequirePaidInvoice = true
        })).Success.ShouldBeFalse();

        (await submissionService.SubmitOrderAsync(new SubmitFulfilmentOrderParameters
        {
            OrderId = order2.Id,
            Source = FulfilmentSubmissionSource.PaymentCreated,
            RequirePaidInvoice = true
        })).Success.ShouldBeFalse();

        await using (var db = fixture.CreateDbContext())
        {
            var o1 = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == order1.Id);
            o1.ExtendedData.ShouldContainKey(FulfilmentSubmissionService.WaitingForEnabledProviderKey);
        }

        // Running job while still disabled must leave orders unsubmitted and preserve mark
        var job = new FulfilmentRetryJob(
            fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<ISeedDataInstallationState>(),
            Options.Create(new FulfilmentSettings()),
            Mock.Of<IRuntimeState>(),
            NullLogger<FulfilmentRetryJob>.Instance);

        await job.ProcessWaitingForEnabledProviderOrdersAsync(CancellationToken.None);
        provider.SubmittedOrders.ShouldBeEmpty();

        // Cancel order 2 before provider is re-enabled (DbContext hook cleans its mark too)
        await using (var db = fixture.CreateDbContext())
        {
            var o2 = await db.Orders.SingleAsync(o => o.Id == order2.Id);
            o2.Status = OrderStatus.Cancelled;
            await db.SaveChangesAsync();
            o2.ExtendedData.ShouldNotContainKey(FulfilmentSubmissionService.WaitingForEnabledProviderKey);
        }

        // Re-enable the provider in DB + mock
        isProviderEnabled = true;
        await using (var db = fixture.CreateDbContext())
        {
            var trackedConfig = await db.ProviderConfigurations.OfType<FulfilmentProviderConfiguration>()
                .SingleAsync(c => c.Id == config.Id);
            trackedConfig.IsEnabled = true;
            await db.SaveChangesAsync();
        }

        // Run job twice: order 1 submits exactly once and mark clears
        await job.ProcessWaitingForEnabledProviderOrdersAsync(CancellationToken.None);
        await job.ProcessWaitingForEnabledProviderOrdersAsync(CancellationToken.None);

        provider.SubmittedOrders.Count.ShouldBe(1);
        provider.SubmittedOrders[0].OrderId.ShouldBe(order1.Id);

        await using (var db = fixture.CreateDbContext())
        {
            var o1 = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == order1.Id);
            o1.ExtendedData.ShouldNotContainKey(FulfilmentSubmissionService.WaitingForEnabledProviderKey);
            o1.FulfilmentProviderReference.ShouldNotBeNullOrWhiteSpace();
        }
    }

    [Fact]
    public async Task FulfilmentRetryTrigger_CoalescesAndWakesWaiter()
    {
        var trigger = new FulfilmentRetryTrigger();
        trigger.SignalProviderEnabled();
        trigger.SignalProviderEnabled();

        var signaled = await trigger.WaitForSignalAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        signaled.ShouldBeTrue();
    }
}
