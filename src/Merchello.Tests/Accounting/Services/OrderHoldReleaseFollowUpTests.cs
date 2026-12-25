using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.DigitalProducts.Extensions;
using Merchello.Core.DigitalProducts.Models;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting.Services;

/// <summary>
/// Everything that waits for a hold to end follows once when staff release the order, also when two people press the
/// button together.
/// </summary>
[Collection("Integration Tests")]
public class OrderHoldReleaseFollowUpTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public OrderHoldReleaseFollowUpTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task Release_LatePaymentHold_DeliversEverythingOnce()
    {
        var (invoice, orderId) = await SeedAsync();
        var provider = await SetUpFulfilmentProviderAsync();
        (await _fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
        { InvoiceId = invoice.Id, ProviderAlias = "stripe", TransactionId = "pi_late", Amount = invoice.Total })).Success.ShouldBeTrue();
        await AssertDeliveredAsync(provider, times: 0);
        var hold = (await _fixture.GetService<IOrderHoldService>().GetHoldsAsync(invoice.Id)).ShouldHaveSingleItem();
        hold.Source.ShouldBe(OrderHoldSource.LatePayment);

        var results = await ConcurrentTestHelper.RunConcurrentlyAsync(2, async i =>
        {
            using var scope = _fixture.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IOrderHoldService>().ReleaseAsync(new ReleaseOrderHoldParameters
            { OrderId = orderId, HoldVersion = hold.Version, AcknowledgedWarnings = hold.Warnings, Reason = $"Checked {i}" });
        });

        results.Count(r => r.ResultObject != null).ShouldBe(1);
        await AssertDeliveredAsync(provider, times: 1);
    }

    private async Task AssertDeliveredAsync(Mock<IFulfilmentProvider> provider, int times)
    {
        await using var db = _fixture.CreateDbContext();
        (await db.DownloadLinks.CountAsync()).ShouldBe(times);
        (await db.GiftCards.CountAsync()).ShouldBe(times);
        provider.Verify(p => p.SubmitOrderAsync(It.IsAny<FulfilmentOrderRequest>(), It.IsAny<CancellationToken>()), Times.Exactly(times));
    }

    private async Task<Mock<IFulfilmentProvider>> SetUpFulfilmentProviderAsync()
    {
        var config = new FulfilmentProviderConfiguration { ProviderKey = "shipbob", DisplayName = "ShipBob", IsEnabled = true };
        _fixture.DbContext.ProviderConfigurations.Add(config);
        (await _fixture.DbContext.Warehouses.SingleAsync()).FulfilmentProviderConfigurationId = config.Id;
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var provider = new Mock<IFulfilmentProvider>();
        provider.SetupGet(p => p.Metadata).Returns(new FulfilmentProviderMetadata
        {
            Key = "shipbob",
            DisplayName = "ShipBob",
            SupportsOrderSubmission = true
        });
        provider.Setup(p => p.SubmitOrderAsync(It.IsAny<FulfilmentOrderRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FulfilmentOrderResult { Success = true, ProviderReference = "3PL-1" });
        var registered = new RegisteredFulfilmentProvider(provider.Object, config);
        _fixture.FulfilmentProviderManagerMock
            .Setup(m => m.GetConfiguredProviderAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(registered);
        _fixture.FulfilmentProviderManagerMock
            .Setup(m => m.GetProviderAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(registered);
        return provider;
    }

    private async Task<(Invoice Invoice, Guid OrderId)> SeedAsync()
    {
        var data = _fixture.CreateDataBuilder();
        var customer = data.CreateCustomer("held@example.com");
        var warehouse = data.CreateWarehouse("Main", "GB");
        var digitalRoot = data.CreateProductRoot("Guide", data.CreateTaxGroup("Zero", 0m));
        digitalRoot.IsDigitalProduct = true;
        digitalRoot.SetDigitalDeliveryMethod(DigitalDeliveryMethod.InstantDownload);
        digitalRoot.SetDigitalFileIds([Guid.NewGuid().ToString()]);
        var digital = data.CreateProduct("Guide", digitalRoot, 10m);
        var parcel = data.CreateProduct();
        data.CreateProductWarehouse(parcel, warehouse, 10);

        var invoice = data.CreateInvoice(customer: customer, total: 100m);
        invoice.BasketId = Guid.NewGuid();
        invoice.IsCancelled = true;
        invoice.DateCancelled = DateTime.UtcNow;
        invoice.CancelledBy = "System";
        invoice.CancellationReason = "Superseded by newer checkout invoice INV-2";
        var order = data.CreateOrder(invoice, warehouse, data.CreateShippingOption("Standard", warehouse, fixedCost: 0m), OrderStatus.Cancelled);
        data.CreateLineItem(order, product: parcel, quantity: 1, amount: 40m, taxRate: 0m);
        data.CreateLineItem(order, product: digital, quantity: 1, amount: 10m, taxRate: 0m);
        data.CreateLineItem(order, null, name: "Gift card", quantity: 1, amount: 50m, taxRate: 0m).LineItemType = LineItemType.GiftCard;
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return (invoice, order.Id);
    }
}
