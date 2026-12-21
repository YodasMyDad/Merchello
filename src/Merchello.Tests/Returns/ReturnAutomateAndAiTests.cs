using System.Reflection;
using System.Text.Json;
using Merchello.AI.EntityAdapters;
using Merchello.AI.Security;
using Merchello.AI.Tools;
using Merchello.Automate.Bridge;
using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Returns;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Notifications.Return;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Core.Returns.Services.Parameters;
using Merchello.Core.Shared.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.AI.Core.EntityAdapter;
using Umbraco.AI.Core.Tools;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Xunit;

namespace Merchello.Tests.Returns;

public class ReturnAutomateAndAiTests
{
    [Fact]
    public async Task GetReturnTool_SearchReturnsTool_AndReturnEntityAdapter_WorkEndToEnd()
    {
        var retId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var ret = new Return
        {
            Id = retId,
            InvoiceId = invoiceId,
            Invoice = new Invoice { Id = invoiceId, InvoiceNumber = "INV-500" },
            CustomerId = Guid.NewGuid(),
            RmaNumber = "RMA-2026-0042",
            Status = ReturnStatus.Approved,
            ReturnType = ReturnType.Refund,
            RefundAmount = 49.99m,
            CurrencyCode = "GBP",
            Carrier = "DPD",
            TrackingNumber = "DPD9988"
        };

        var returnService = new Mock<IReturnService>();
        returnService.Setup(s => s.GetReturnAsync(retId, It.IsAny<CancellationToken>())).ReturnsAsync(ret);
        returnService.Setup(s => s.QueryReturnsAsync(It.IsAny<ReturnQueryParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaginatedList<Return>([ret], 1, 1, 25));

        var authorizer = new Mock<IMerchelloAIToolAuthorizer>();
        authorizer.Setup(a => a.CanAccessMerchello()).Returns(true);
        authorizer.Setup(a => a.HasPermission(It.IsAny<string>())).Returns(true);
        authorizer.Setup(a => a.HasStoreAccessAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var services = new ServiceCollection();
        services.AddScoped(_ => returnService.Object);
        services.AddScoped(_ => authorizer.Object);
        using var sp = services.BuildServiceProvider();
        var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();

        IAITool getTool = new GetReturnTool(scopeFactory);
        var getResult = await getTool.ExecuteAsync(new GetReturnArgs(retId), CancellationToken.None);
        JsonSerializer.Serialize(getResult).ShouldContain("RMA-2026-0042");

        IAITool searchTool = new SearchReturnsTool(scopeFactory);
        var searchResult = await searchTool.ExecuteAsync(new SearchReturnsArgs { Search = "RMA-2026-0042" }, CancellationToken.None);
        JsonSerializer.Serialize(searchResult).ShouldContain("RMA-2026-0042");

        var adapter = new MerchelloReturnEntityAdapter();
        adapter.EntityType.ShouldBe(Constants.EntityTypes.Returns);
        var payload = JsonDocument.Parse(
            """{"rmaNumber":"RMA-2026-0042","statusLabel":"Approved","lineItems":[{"name":"Wool Coat","sku":"COAT-1","quantityRequested":1,"quantityReceived":1,"conditionLabel":"New","returnReasonName":"Wrong size"}]}""")
            .RootElement;
        var formatted = adapter.FormatForLlm(new AISerializedEntity
        {
            EntityType = Constants.EntityTypes.Returns,
            Unique = retId.ToString(),
            Name = "RMA-2026-0042",
            Data = payload
        });
        formatted.ShouldContain("RMA-2026-0042");
        formatted.ShouldContain("Wool Coat");
    }

    [Fact]
    public async Task AutomateBridgeHandler_PublishesAllFourReturnBridgeNotifications_AndTriggersHaveExpectedAliases()
    {
        var published = new List<INotification>();
        var aggregator = new Mock<IEventAggregator>();
        aggregator
            .Setup(a => a.PublishAsync(It.IsAny<INotification>(), It.IsAny<CancellationToken>()))
            .Callback<INotification, CancellationToken>((n, _) => published.Add(n))
            .Returns(Task.CompletedTask);

        var optionsMonitor = new Mock<IOptionsMonitor<MerchelloAutomateOptions>>();
        optionsMonitor.Setup(o => o.CurrentValue).Returns(new MerchelloAutomateOptions { Enabled = true });

        var services = new ServiceCollection();
        using var sp = services.BuildServiceProvider();

        var handler = new MerchelloAutomateNotificationBridgeHandler(
            aggregator.Object,
            sp.GetRequiredService<IServiceScopeFactory>(),
            optionsMonitor.Object,
            NullLogger<MerchelloAutomateNotificationBridgeHandler>.Instance);

        var ret = new Return
        {
            Id = Guid.NewGuid(),
            InvoiceId = Guid.NewGuid(),
            CustomerId = Guid.NewGuid(),
            RmaNumber = "RMA-2026-AUTO",
            Status = ReturnStatus.Approved,
            ReturnType = ReturnType.Refund,
            RefundAmount = 25m,
            CurrencyCode = "USD",
            ApprovedBy = "admin@example.com"
        };

        await handler.HandleAsync(new ReturnRequestedNotification(ret), CancellationToken.None);
        await handler.HandleAsync(new ReturnApprovedNotification(ret), CancellationToken.None);
        await handler.HandleAsync(new ReturnReceivedNotification(ret), CancellationToken.None);
        await handler.HandleAsync(new ReturnRefundedNotification(ret, 25m, refundPayment: null, giftCard: null), CancellationToken.None);

        published.OfType<MerchelloAutomateReturnRequestedNotification>().Count().ShouldBe(1);
        published.OfType<MerchelloAutomateReturnApprovedNotification>().Count().ShouldBe(1);
        published.OfType<MerchelloAutomateReturnReceivedNotification>().Count().ShouldBe(1);
        published.OfType<MerchelloAutomateReturnRefundedNotification>().Count().ShouldBe(1);

        // Verify trigger attribute aliases match constants
        typeof(ReturnRequestedTrigger).GetCustomAttribute<TriggerAttribute>()!.Alias
            .ShouldBe(MerchelloAutomateConstants.TriggerAliases.ReturnRequested);
        typeof(ReturnApprovedTrigger).GetCustomAttribute<TriggerAttribute>()!.Alias
            .ShouldBe(MerchelloAutomateConstants.TriggerAliases.ReturnApproved);
        typeof(ReturnReceivedTrigger).GetCustomAttribute<TriggerAttribute>()!.Alias
            .ShouldBe(MerchelloAutomateConstants.TriggerAliases.ReturnReceived);
        typeof(ReturnRefundedTrigger).GetCustomAttribute<TriggerAttribute>()!.Alias
            .ShouldBe(MerchelloAutomateConstants.TriggerAliases.ReturnRefunded);
    }
}
