using Merchello.Core;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Reflection;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Upgrade.Models;
using Merchello.Core.Upgrade.Services;
using Merchello.Core.Upgrade.Services.Interfaces;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Models.Enums;
using Merchello.Core.Webhooks.Services;
using Merchello.Core.Webhooks.Services.Interfaces;
using Merchello.Core.Webhooks.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using IKeyValueService = Umbraco.Cms.Core.Services.IKeyValueService;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Webhooks;

/// <summary>
/// SA-04: a stored filter that no longer parses must surface as a visible failed delivery (and an upgrade finding)
/// instead of silently dropping the subscription's events.
/// SA-05: masked credentials are only carried over when the full target URL is unchanged (path-routed hosts).
/// </summary>
[Collection("Integration Tests")]
public class PostAuditWebhookFilterAndCredentialTests
{
    private readonly ServiceTestFixture _fixture;

    public PostAuditWebhookFilterAndCredentialTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task SA04_UnparseableStoredFilter_RecordsVisibleFailedDelivery_AndOtherSubscriptionsStillDeliver()
    {
        var dispatcher = new Mock<IWebhookDispatcher>();
        dispatcher
            .Setup(x => x.SendAsync(It.IsAny<OutboundDelivery>(), It.IsAny<WebhookSubscription>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OutboundDeliveryResult { Success = true, StatusCode = 200, DurationMs = 5 });
        var webhookService = CreateWebhookService(dispatcher.Object);

        var unfiltered = await CreateSubscriptionAsync(webhookService, "ERP", "https://erp.partner.example/paid", filterExpression: null);
        var legacyNote = await CreateSubscriptionAsync(webhookService, "Legacy note", "https://legacy.partner.example/paid", filterExpression: null);
        var nonMatching = await CreateSubscriptionAsync(webhookService, "USD only", "https://usd.partner.example/paid", "currencyCode == 'USD'");

        // v1 stored FilterExpression as free text that was never evaluated
        const string legacyText = "Only VIP customers - see ticket #123";
        var legacyRow = await _fixture.DbContext.WebhookSubscriptions.FirstAsync(s => s.Id == legacyNote.Id);
        legacyRow.FilterExpression = legacyText;
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        WebhookFilterExpressionEvaluator.TryParse(legacyText, out _, out var expectedParseError).ShouldBeFalse();

        var firstDeliveryId = await webhookService.QueueDeliveryAsync(
            Constants.WebhookTopics.OrderCreated,
            new { currencyCode = "GBP", total = 120m });
        firstDeliveryId.ShouldNotBe(Guid.Empty);

        _fixture.DbContext.ChangeTracker.Clear();
        var deliveries = await _fixture.DbContext.OutboundDeliveries
            .AsNoTracking()
            .Where(d => d.DeliveryType == OutboundDeliveryType.Webhook)
            .ToListAsync();

        deliveries.Count(d => d.ConfigurationId == unfiltered.Id).ShouldBe(1);
        deliveries.ShouldNotContain(d => d.ConfigurationId == nonMatching.Id);

        var failed = deliveries.Where(d => d.ConfigurationId == legacyNote.Id).ToList()
            .ShouldHaveSingleItem("An unparseable filter must leave a visible delivery-log row, not zero rows.");
        failed.Status.ShouldBe(OutboundDeliveryStatus.Abandoned);
        failed.ErrorMessage.ShouldNotBeNull();
        failed.ErrorMessage.ShouldContain(expectedParseError!);
        failed.ErrorMessage.ShouldContain("filter", Case.Insensitive);

        var legacyReloaded = await _fixture.DbContext.WebhookSubscriptions.AsNoTracking().FirstAsync(s => s.Id == legacyNote.Id);
        legacyReloaded.FailureCount.ShouldBe(1);
        legacyReloaded.LastErrorMessage.ShouldNotBeNull();

        dispatcher.Verify(
            x => x.SendAsync(It.Is<OutboundDelivery>(d => d.ConfigurationId == legacyNote.Id), It.IsAny<WebhookSubscription>(), It.IsAny<CancellationToken>()),
            Times.Never);

        // The upgrade assistant's subscription scan reports the stored filter
        var report = await CreateUpgradeAssistantService().RunAuditAsync();
        var webhookCheck = report.Checks.Single(c => c.Key == "outbound-webhooks-ssrf");
        webhookCheck.AffectedItems.ShouldContain(i =>
            i.Id == legacyNote.Id.ToString() && i.Detail != null && i.Detail.Contains("filter", StringComparison.OrdinalIgnoreCase));
        webhookCheck.AffectedItems.ShouldNotContain(i => i.Id == nonMatching.Id.ToString());
    }

    [Fact]
    public async Task SA05_UpdateSubscription_SameOriginDifferentPathOrQuery_RequiresCredentialReEntry()
    {
        var webhookService = CreateWebhookService(Mock.Of<IWebhookDispatcher>());
        const string originalUrl = "https://hooks.gateway.example/tenants/acme/orders";

        var subscription = await CreateSubscriptionAsync(webhookService, "Gateway hook", originalUrl, filterExpression: null, withCredentials: true);

        // Same scheme/host/port, different path: another tenant on a path-routed host
        var otherTenantNoAuth = await webhookService.UpdateSubscriptionAsync(new UpdateWebhookSubscriptionParameters
        {
            Id = subscription.Id,
            TargetUrl = "https://hooks.gateway.example/tenants/attacker/orders"
        });
        otherTenantNoAuth.Success.ShouldBeFalse();
        otherTenantNoAuth.Messages.Select(m => m.Message).ShouldContain(m => m != null && m.Contains("re-entered"));

        var otherTenantMaskedHeader = await webhookService.UpdateSubscriptionAsync(new UpdateWebhookSubscriptionParameters
        {
            Id = subscription.Id,
            TargetUrl = "https://hooks.gateway.example/tenants/attacker/orders",
            AuthHeaderValue = "new_token",
            Headers = new Dictionary<string, string> { ["X-Partner-Key"] = "********" }
        });
        otherTenantMaskedHeader.Success.ShouldBeFalse();

        var differentQuery = await webhookService.UpdateSubscriptionAsync(new UpdateWebhookSubscriptionParameters
        {
            Id = subscription.Id,
            TargetUrl = $"{originalUrl}?tenant=attacker"
        });
        differentQuery.Success.ShouldBeFalse();

        var differentPathCase = await webhookService.UpdateSubscriptionAsync(new UpdateWebhookSubscriptionParameters
        {
            Id = subscription.Id,
            TargetUrl = "https://hooks.gateway.example/Tenants/ACME/orders"
        });
        differentPathCase.Success.ShouldBeFalse();

        // Identical URL (scheme/host case and a trailing slash ignored): credentials are carried over
        var identical = await webhookService.UpdateSubscriptionAsync(new UpdateWebhookSubscriptionParameters
        {
            Id = subscription.Id,
            Name = "Gateway hook (renamed)",
            TargetUrl = "HTTPS://Hooks.Gateway.example/tenants/acme/orders/",
            Headers = new Dictionary<string, string> { ["X-Partner-Key"] = "********" }
        });
        identical.Success.ShouldBeTrue(identical.Messages.FirstOrDefault()?.Message);

        var reloaded = (await webhookService.GetSubscriptionAsync(subscription.Id)).ShouldNotBeNull();
        reloaded.AuthHeaderValue.ShouldBe("sk_live_partner_secret");
        reloaded.Headers.ShouldContainKeyAndValue("X-Partner-Key", "partner_internal_token");
    }

    private WebhookService CreateWebhookService(IWebhookDispatcher dispatcher) => new(
        _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
        _fixture.GetService<IWebhookTopicRegistry>(),
        dispatcher,
        Options.Create(new WebhookSettings()),
        NullLogger<WebhookService>.Instance);

    private static async Task<WebhookSubscription> CreateSubscriptionAsync(
        WebhookService webhookService,
        string name,
        string targetUrl,
        string? filterExpression,
        bool withCredentials = false)
    {
        var result = await webhookService.CreateSubscriptionAsync(new CreateWebhookSubscriptionParameters
        {
            Name = name,
            Topic = Constants.WebhookTopics.OrderCreated,
            TargetUrl = targetUrl,
            FilterExpression = filterExpression,
            AuthType = withCredentials ? WebhookAuthType.BearerToken : WebhookAuthType.None,
            AuthHeaderValue = withCredentials ? "sk_live_partner_secret" : null,
            Headers = withCredentials
                ? new Dictionary<string, string> { ["X-Partner-Key"] = "partner_internal_token" }
                : []
        });

        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        return result.ResultObject!;
    }

    private UpgradeAssistantService CreateUpgradeAssistantService()
    {
        var keyValues = new Dictionary<string, string?>(StringComparer.Ordinal);
        var keyValueService = new Mock<IKeyValueService>();
        keyValueService.Setup(k => k.GetValue(It.IsAny<string>()))
            .Returns((string key) => keyValues.TryGetValue(key, out var value) ? value : null);
        keyValueService.Setup(k => k.SetValue(It.IsAny<string>(), It.IsAny<string>()))
            .Callback((string key, string value) => keyValues[key] = value);

        var inspector = new Mock<IUpgradeEnvironmentInspector>();
        inspector.Setup(i => i.InspectAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpgradeEnvironmentInspection
            {
                UmbracoVersion = "17.8.2",
                MerchelloVersion = "2.3.0",
                EnvironmentName = "Development",
                IsDevelopment = true,
                HasPersistentDataProtectionKeys = true,
            });

        return new UpgradeAssistantService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            new UpgradeStateStore(keyValueService.Object, NullLogger<UpgradeStateStore>.Instance),
            inspector.Object,
            _fixture.GetService<IMerchelloStoreSettingsService>(),
            Mock.Of<IPaymentProviderManager>(),
            Mock.Of<IShippingProviderManager>(),
            Mock.Of<IFulfilmentProviderManager>(),
            Mock.Of<ISigningKeyStore>(),
            _fixture.GetService<ICacheService>(),
            _fixture.GetService<ExtensionManager>(),
            Mock.Of<IOptionsMonitor<MerchelloSettings>>(m => m.CurrentValue == new MerchelloSettings()),
            Mock.Of<IOptionsMonitor<Merchello.Core.Checkout.Models.CheckoutSettings>>(m => m.CurrentValue == new Merchello.Core.Checkout.Models.CheckoutSettings()),
            new ConfigurationBuilder().Build(),
            NullLogger<UpgradeAssistantService>.Instance);
    }
}
