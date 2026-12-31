using System.Reflection;
using System.Text.Json;
using Merchello.AI.Security;
using Merchello.AI.Tools;
using Merchello.Automate.Actions.GiftCards;
using Merchello.Automate.Actions.Orders;
using Merchello.Automate.Bridge;
using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.GiftCards;
using Merchello.Automate.Triggers.Orders;
using Merchello.Core.Authorization;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Notifications.DraftOrder;
using Merchello.Core.Notifications.GiftCard;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.AI.Core.Tools;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Settings;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Automate.Testing;
using Umbraco.Cms.Core.Events;
using Xunit;

namespace Merchello.Tests.MilestoneP2;

[Collection("Integration Tests")]
public class MerchelloP2AiAndAutomateTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public MerchelloP2AiAndAutomateTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task MerchelloAI_GiftCardAndDraftOrderTools_EnforceRbacAndMaskSecrets()
    {
        var giftCardService = _fixture.GetService<IGiftCardService>();
        var draftOrderService = _fixture.GetService<IDraftOrderService>();

        // A generated PIN is four digits, and an ID or a time in the answers can have the same four by chance.
        const string rawPin = "QZXWVK";
        var createdCard = await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 75m,
            CurrencyCode = "USD",
            ActivateImmediately = true,
            Pin = rawPin,
            RecipientEmail = "vip@example.com",
            RecipientName = "VIP Buyer"
        });
        createdCard.Success.ShouldBeTrue();
        var card = createdCard.ResultObject!;
        var rawCode = card.Code;
        card.ExtendedData["_TransientPin"].ShouldBe(rawPin);

        var createdDraft = await draftOrderService.CreateAsync(new CreateDraftOrderDto
        {
            CustomerEmail = "b2b@example.com",
            CurrencyCode = "USD",
            LineItems =
            [
                new CreateDraftOrderLineItemDto { Name = "Enterprise Pack", Sku = "ENT-1", Quantity = 2, UnitPrice = 200m, IsTaxable = false }
            ]
        });
        createdDraft.Success.ShouldBeTrue();
        var draft = createdDraft.ResultObject!;
        var linkRes = await draftOrderService.GeneratePaymentLinkAsync(new GenerateDraftPaymentLinkParameters
        {
            DraftOrderId = draft.Id,
            ExpiryMinutes = 120
        });
        linkRes.Success.ShouldBeTrue();
        var rawLinkToken = linkRes.ResultObject!.Token;

        // 1. Unauthorized authorizer blocks all 4 P2 AI tools
        var denyAuth = new Mock<IMerchelloAIToolAuthorizer>();
        denyAuth.Setup(a => a.HasPermission(It.IsAny<string>())).Returns(false);
        var denyScopeFactory = BuildToolScopeFactory(denyAuth.Object, giftCardService, draftOrderService);

        var denyCardJson = JsonSerializer.Serialize(await ((IAITool)new GetGiftCardTool(denyScopeFactory))
            .ExecuteAsync(new GetGiftCardArgs(card.Id), CancellationToken.None));
        denyCardJson.ShouldContain("unauthorized");

        var denyDraftJson = JsonSerializer.Serialize(await ((IAITool)new GetDraftOrderTool(denyScopeFactory))
            .ExecuteAsync(new GetDraftOrderArgs(draft.Id), CancellationToken.None));
        denyDraftJson.ShouldContain("unauthorized");

        // 2. Authorized authorizer returns accurate data while redacting raw code, PIN, and payment link token
        var allowAuth = new Mock<IMerchelloAIToolAuthorizer>();
        allowAuth.Setup(a => a.HasPermission(MerchelloPermissions.Discounts.Read)).Returns(true);
        allowAuth.Setup(a => a.HasPermission(MerchelloPermissions.Orders.Read)).Returns(true);
        allowAuth.Setup(a => a.HasStoreAccessAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var allowScopeFactory = BuildToolScopeFactory(allowAuth.Object, giftCardService, draftOrderService);

        var getCardJson = JsonSerializer.Serialize(await ((IAITool)new GetGiftCardTool(allowScopeFactory))
            .ExecuteAsync(new GetGiftCardArgs(card.Id), CancellationToken.None));
        getCardJson.ShouldContain($"****-{rawCode[^4..]}");
        getCardJson.ShouldNotContain(rawCode);
        getCardJson.ShouldNotContain(rawPin);
        getCardJson.ShouldNotContain("pinHash");

        var searchCardJson = JsonSerializer.Serialize(await ((IAITool)new SearchGiftCardsTool(allowScopeFactory))
            .ExecuteAsync(new SearchGiftCardsArgs { Status = "Active" }, CancellationToken.None));
        searchCardJson.ShouldContain(card.Id.ToString());
        searchCardJson.ShouldNotContain(rawCode);
        searchCardJson.ShouldNotContain(rawPin);

        var getDraftJson = JsonSerializer.Serialize(await ((IAITool)new GetDraftOrderTool(allowScopeFactory))
            .ExecuteAsync(new GetDraftOrderArgs(draft.Id), CancellationToken.None));
        getDraftJson.ShouldContain(draft.DraftNumber);
        getDraftJson.ShouldContain("\"hasActivePaymentLink\":true");
        getDraftJson.ShouldNotContain(rawLinkToken);

        // Without Customers.Read, searching by email is blocked (S12-03 email oracle defense), while searching by DraftNumber succeeds
        var emailSearchWithoutCustomersJson = JsonSerializer.Serialize(await ((IAITool)new SearchDraftOrdersTool(allowScopeFactory))
            .ExecuteAsync(new SearchDraftOrdersArgs { Search = "b2b@example.com" }, CancellationToken.None));
        emailSearchWithoutCustomersJson.ShouldContain("\"totalItems\":0");

        var searchDraftJson = JsonSerializer.Serialize(await ((IAITool)new SearchDraftOrdersTool(allowScopeFactory))
            .ExecuteAsync(new SearchDraftOrdersArgs { Search = draft.DraftNumber }, CancellationToken.None));
        searchDraftJson.ShouldContain(draft.DraftNumber);
        searchDraftJson.ShouldNotContain(rawLinkToken);
    }

    [Fact]
    public void GiftCardAutomatePayloads_NeverExposeRawCodeOrPinProperties()
    {
        var giftCardPayloadTypes = new[]
        {
            typeof(MerchelloAutomateGiftCardCreatedNotification),
            typeof(MerchelloAutomateGiftCardRedeemedNotification),
            typeof(GiftCardCreatedTriggerOutput),
            typeof(GiftCardRedeemedTriggerOutput),
            typeof(IssueGiftCardActionOutput)
        };

        foreach (var type in giftCardPayloadTypes)
        {
            var props = type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name).ToList();
            props.ShouldNotContain("Code", customMessage: $"{type.Name} must only expose MaskedCode, never raw Code.");
            props.ShouldNotContain("Pin", customMessage: $"{type.Name} must never expose Pin.");
            props.ShouldNotContain("PinHash", customMessage: $"{type.Name} must never expose PinHash.");
            props.ShouldContain("MaskedCode");
        }
    }

    [Fact]
    public async Task AutomateP2TriggersBridgeAndActions_WorkEndToEndWithSingletonScopeFactory()
    {
        var giftCardService = _fixture.GetService<IGiftCardService>();
        var draftOrderService = _fixture.GetService<IDraftOrderService>();
        var triggerInfra = new TriggerInfrastructure(new Mock<IEditableModelResolver>().Object);

        // 1. IssueGiftCardAction via ActionTestHarness
        var issueResult = await ActionTestHarness.For<IssueGiftCardAction>()
            .WithService(giftCardService)
            .WithSettings(new IssueGiftCardActionSettings
            {
                InitialBalance = 50m,
                CurrencyCode = "USD",
                ActivateImmediately = true,
                RecipientEmail = "reward@example.com",
                RecipientName = "Reward User",
                ExpiryDays = 90,
                SuppressReTrigger = true
            })
            .ExecuteAsync();

        issueResult.Status.ShouldBe(ActionResultStatus.Success);
        var issueOutput = issueResult.OutputData.ShouldBeOfType<IssueGiftCardActionOutput>();
        issueOutput.GiftCardId.ShouldNotBe(Guid.Empty);
        issueOutput.MaskedCode.ShouldStartWith("****-");
        issueOutput.InitialBalance.ShouldBe(50m);

        // 2. CreateDraftOrderPaymentLinkAction via ActionTestHarness
        var createdDraft = await draftOrderService.CreateAsync(new CreateDraftOrderDto
        {
            CustomerEmail = "quote@example.com",
            CurrencyCode = "USD",
            LineItems =
            [
                new CreateDraftOrderLineItemDto { Name = "B2B Kit", Sku = "B2B-1", Quantity = 1, UnitPrice = 300m, IsTaxable = false }
            ]
        });
        createdDraft.Success.ShouldBeTrue();
        var draft = createdDraft.ResultObject!;

        var linkResult = await ActionTestHarness.For<CreateDraftOrderPaymentLinkAction>()
            .WithService(draftOrderService)
            .WithSettings(new CreateDraftOrderPaymentLinkActionSettings
            {
                DraftOrderId = draft.Id.ToString(),
                ExpiresInHours = 48,
                BaseUrl = "https://shop.example.com"
            })
            .ExecuteAsync();

        linkResult.Status.ShouldBe(ActionResultStatus.Success);
        var linkOutput = linkResult.OutputData.ShouldBeOfType<CreateDraftOrderPaymentLinkActionOutput>();
        linkOutput.DraftOrderId.ShouldBe(draft.Id);
        linkOutput.PaymentLinkUrl.ShouldStartWith("https://shop.example.com/checkout/draft/");

        // 3. Bridge handler publishes all 4 P2 notifications synchronously with masked gift card codes
        var published = new List<object>();
        var eventAggregator = new Mock<IEventAggregator>();
        eventAggregator
            .Setup(e => e.PublishAsync(It.IsAny<MerchelloAutomateGiftCardCreatedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<MerchelloAutomateGiftCardCreatedNotification, CancellationToken>((n, _) => published.Add(n))
            .Returns(Task.CompletedTask);
        eventAggregator
            .Setup(e => e.PublishAsync(It.IsAny<MerchelloAutomateGiftCardRedeemedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<MerchelloAutomateGiftCardRedeemedNotification, CancellationToken>((n, _) => published.Add(n))
            .Returns(Task.CompletedTask);
        eventAggregator
            .Setup(e => e.PublishAsync(It.IsAny<MerchelloAutomateDraftOrderCreatedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<MerchelloAutomateDraftOrderCreatedNotification, CancellationToken>((n, _) => published.Add(n))
            .Returns(Task.CompletedTask);
        eventAggregator
            .Setup(e => e.PublishAsync(It.IsAny<MerchelloAutomateDraftOrderConvertedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<MerchelloAutomateDraftOrderConvertedNotification, CancellationToken>((n, _) => published.Add(n))
            .Returns(Task.CompletedTask);

        var options = new Mock<IOptionsMonitor<MerchelloAutomateOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new MerchelloAutomateOptions { Enabled = true });

        var bridge = new MerchelloAutomateNotificationBridgeHandler(
            eventAggregator.Object,
            _fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
            options.Object,
            NullLogger<MerchelloAutomateNotificationBridgeHandler>.Instance);

        var persistedCard = (await giftCardService.GetGiftCardAsync(issueOutput.GiftCardId))!;
        await bridge.HandleAsync(new GiftCardCreatedNotification(persistedCard), CancellationToken.None);
        await bridge.HandleAsync(new GiftCardRedeemedNotification(persistedCard, new GiftCardTransaction
        {
            Id = Guid.NewGuid(),
            GiftCardId = persistedCard.Id,
            TransactionType = GiftCardTransactionType.Redemption,
            Amount = -50m,
            BalanceAfter = 0m,
            DateCreated = DateTime.UtcNow
        }), CancellationToken.None);
        await bridge.HandleAsync(new DraftOrderCreatedNotification(draft), CancellationToken.None);
        await bridge.HandleAsync(new DraftOrderConvertedNotification(draft, Guid.NewGuid(), "INV-B2B-1"), CancellationToken.None);

        published.Count.ShouldBe(4);

        var gcCreatedNotif = published[0].ShouldBeOfType<MerchelloAutomateGiftCardCreatedNotification>();
        gcCreatedNotif.MaskedCode.ShouldBe($"****-{persistedCard.Code[^4..]}");
        var gcCreatedEvents = new GiftCardCreatedTrigger(triggerInfra).MapEvent(gcCreatedNotif).ToList();
        gcCreatedEvents.Count.ShouldBe(1);

        var gcRedeemedNotif = published[1].ShouldBeOfType<MerchelloAutomateGiftCardRedeemedNotification>();
        gcRedeemedNotif.AmountRedeemed.ShouldBe(50m);
        gcRedeemedNotif.BalanceAfter.ShouldBe(0m);
        var gcRedeemedEvents = new GiftCardRedeemedTrigger(triggerInfra).MapEvent(gcRedeemedNotif).ToList();
        gcRedeemedEvents.Count.ShouldBe(1);

        var draftCreatedNotif = published[2].ShouldBeOfType<MerchelloAutomateDraftOrderCreatedNotification>();
        var draftCreatedEvents = new DraftOrderCreatedTrigger(triggerInfra).MapEvent(draftCreatedNotif).ToList();
        draftCreatedEvents.Count.ShouldBe(1);

        var draftConvertedNotif = published[3].ShouldBeOfType<MerchelloAutomateDraftOrderConvertedNotification>();
        draftConvertedNotif.InvoiceNumber.ShouldBe("INV-B2B-1");
        var draftConvertedEvents = new DraftOrderConvertedTrigger(triggerInfra).MapEvent(draftConvertedNotif).ToList();
        draftConvertedEvents.Count.ShouldBe(1);
    }

    private static IServiceScopeFactory BuildToolScopeFactory(
        IMerchelloAIToolAuthorizer authorizer,
        IGiftCardService giftCardService,
        IDraftOrderService draftOrderService)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => authorizer);
        services.AddScoped(_ => giftCardService);
        services.AddScoped(_ => draftOrderService);
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }
}
