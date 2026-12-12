using System.Text.Json;
using Merchello.AI.EntityAdapters;
using Merchello.AI.Security;
using Merchello.AI.Tools;
using Merchello.Automate.Actions.Orders;
using Merchello.Automate.Bridge;
using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Orders;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.AI.Core.EntityAdapter;
using Umbraco.AI.Core.Tools;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Settings;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Automate.Testing;
using Umbraco.Cms.Core.Events;
using Xunit;

namespace Merchello.Tests.MilestoneP1;

[Collection("Integration Tests")]
public class MilestoneP1AutomateAndAiTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public MilestoneP1AutomateAndAiTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public void OrderCustomStatusChangedTrigger_MapsAndFiltersSynchronously()
    {
        var trigger = new OrderCustomStatusChangedTrigger(
            new TriggerInfrastructure(new Mock<IEditableModelResolver>().Object));
        var warehouseId = Guid.NewGuid();
        var notification = new MerchelloAutomateOrderCustomStatusChangedNotification
        {
            OrderId = Guid.NewGuid(),
            InvoiceId = Guid.NewGuid(),
            InvoiceNumber = "INV-1042",
            WarehouseId = warehouseId,
            CoreOrderStatus = "Processing",
            PreviousCustomStatusAlias = "queued",
            NewCustomStatusAlias = "awaiting-engraving",
            NewCustomStatusName = "Awaiting Engraving",
            DateUpdatedUtc = DateTime.UtcNow
        };

        var events = trigger.MapEvent(notification).ToList();
        events.Count.ShouldBe(1);
        var typedEvent = events[0].ShouldBeOfType<TriggerEvent<OrderCustomStatusChangedTriggerOutput>>();
        typedEvent.Output.NewCustomStatusAlias.ShouldBe("awaiting-engraving");
        typedEvent.Output.InvoiceNumber.ShouldBe("INV-1042");
    }

    [Fact]
    public async Task SetOrderCustomStatusAction_And_BridgeHandler_WorkEndToEnd()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Automate WH", "US");
        var customer = dataBuilder.CreateCustomer("auto@example.com", "Auto", "Buyer");
        var invoice = dataBuilder.CreateInvoice("auto@example.com", total: 50m, customer: customer);
        var shippingOption = dataBuilder.CreateShippingOption("Std", warehouse, fixedCost: 0m);
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        await dataBuilder.SaveChangesAsync();

        var customStatusService = _fixture.GetService<ICustomOrderStatusService>();
        var createdStatus = await customStatusService.CreateAsync(new CreateCustomOrderStatusParameters
        {
            Alias = "vip-qc",
            Name = "VIP Quality Check",
            ColorHex = "#10b981",
            MappedOrderStatus = OrderStatus.Processing
        });
        createdStatus.Success.ShouldBeTrue();

        // Execute SetOrderCustomStatusAction via ActionTestHarness (singleton-safe IServiceScopeFactory)
        var result = await ActionTestHarness.For<SetOrderCustomStatusAction>()
            .WithService(customStatusService)
            .WithSettings(new SetOrderCustomStatusActionSettings
            {
                OrderId = order.Id.ToString(),
                CustomStatusAliasOrId = "vip-qc",
                SyncMappedOrderStatus = true,
                Reason = "Assigned by Automate test",
                SuppressReTrigger = true
            })
            .ExecuteAsync();

        result.Status.ShouldBe(ActionResultStatus.Success);
        var output = result.OutputData.ShouldBeOfType<SetOrderCustomStatusActionOutput>();
        output.CustomOrderStatusAlias.ShouldBe("vip-qc");
        output.CoreOrderStatus.ShouldBe("Processing");

        // Verify bridge handler publishes MerchelloAutomateOrderCustomStatusChangedNotification
        var published = new List<object>();
        var eventAggregator = new Mock<IEventAggregator>();
        eventAggregator
            .Setup(e => e.PublishAsync(It.IsAny<MerchelloAutomateOrderCustomStatusChangedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<MerchelloAutomateOrderCustomStatusChangedNotification, CancellationToken>((n, _) => published.Add(n))
            .Returns(Task.CompletedTask);

        var options = new Mock<IOptionsMonitor<MerchelloAutomateOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new MerchelloAutomateOptions { Enabled = true });

        var bridge = new MerchelloAutomateNotificationBridgeHandler(
            eventAggregator.Object,
            _fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
            options.Object,
            NullLogger<MerchelloAutomateNotificationBridgeHandler>.Instance);

        await bridge.HandleAsync(
            new OrderCustomStatusChangedNotification(order, null, createdStatus.ResultObject, "QC check"),
            CancellationToken.None);

        published.Count.ShouldBe(1);
        var bridged = published[0].ShouldBeOfType<MerchelloAutomateOrderCustomStatusChangedNotification>();
        bridged.NewCustomStatusAlias.ShouldBe("vip-qc");
        bridged.InvoiceNumber.ShouldBe(invoice.InvoiceNumber);
    }

    [Fact]
    public async Task MerchelloAI_GetOrderTool_And_EntityAdapter_SurfaceCustomStatusAndPaymentFee()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("AI WH", "GB");
        var customer = dataBuilder.CreateCustomer("ai@example.com", "Ada", "Lovelace");
        var invoice = dataBuilder.CreateInvoice("ai@example.com", total: 102.50m, customer: customer);
        invoice.PaymentFee = 2.50m;
        var shippingOption = dataBuilder.CreateShippingOption("Std", warehouse, fixedCost: 0m);
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Processing);
        await dataBuilder.SaveChangesAsync();

        var customStatusService = _fixture.GetService<ICustomOrderStatusService>();
        var createdStatus = await customStatusService.CreateAsync(new CreateCustomOrderStatusParameters
        {
            Alias = "gift-wrap",
            Name = "Gift Wrapping",
            ColorHex = "#ec4899",
            MappedOrderStatus = OrderStatus.Processing
        });
        await customStatusService.AssignToOrderAsync(new AssignCustomOrderStatusParameters
        {
            OrderId = order.Id,
            CustomOrderStatusId = createdStatus.ResultObject!.Id
        });

        var authorizer = new Mock<IMerchelloAIToolAuthorizer>();
        authorizer.Setup(a => a.HasPermission(It.IsAny<string>())).Returns(true);
        authorizer.Setup(a => a.HasStoreAccessAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var sc = new ServiceCollection();
        sc.AddScoped(_ => authorizer.Object);
        sc.AddScoped(_ => _fixture.GetService<IInvoiceService>());
        sc.AddScoped(_ => _fixture.GetService<IPaymentService>());
        using var sp = sc.BuildServiceProvider();

        var tool = new GetOrderTool(sp.GetRequiredService<IServiceScopeFactory>());
        var toolResult = await ((IAITool)tool).ExecuteAsync(new GetOrderArgs(invoice.Id), CancellationToken.None);
        var serialized = JsonSerializer.Serialize(toolResult);
        serialized.ShouldContain("\"paymentFee\":2.5");
        serialized.ShouldContain("\"customOrderStatusAlias\":\"gift-wrap\"");
        using var toolDoc = JsonDocument.Parse(serialized);
        var customStatusName = toolDoc.RootElement
            .GetProperty("orders")[0]
            .GetProperty("customOrderStatusName")
            .GetString();
        customStatusName.ShouldBe("<untrusted>Gift Wrapping</untrusted>");

        // Entity adapter formatting check
        var adapter = new MerchelloOrderEntityAdapter();
        using var doc = JsonDocument.Parse("""{"orders":[{"statusLabel":"Processing","customOrderStatusName":"Gift Wrapping","deliveryMethod":"Standard","shippingCost":0,"lineItems":[]}]}""");
        var formatted = adapter.FormatForLlm(new AISerializedEntity
        {
            EntityType = Core.Constants.EntityTypes.Orders,
            Unique = invoice.Id.ToString(),
            Name = invoice.InvoiceNumber,
            Data = doc.RootElement.Clone()
        });
        formatted.ShouldContain("Processing / Gift Wrapping");
    }
}
