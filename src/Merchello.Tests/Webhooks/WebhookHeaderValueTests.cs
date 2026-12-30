using Merchello.Core.Shared.Models;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Services;
using Merchello.Core.Webhooks.Services.Interfaces;
using Merchello.Core.Webhooks.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Webhooks;

/// <summary>
/// The Backoffice never sees the value of a custom header: it gets a mask, and the mask sent back means "keep the
/// saved value". These tests check that the mask itself is never saved as the value.
/// </summary>
[Collection("Integration Tests")]
public class WebhookHeaderValueTests : IClassFixture<ServiceTestFixture>
{
    private const string Mask = WebhookService.MaskedHeaderValuePlaceholder;

    private readonly ServiceTestFixture _fixture;
    private readonly IWebhookService _webhooks;

    public WebhookHeaderValueTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _webhooks = _fixture.GetService<IWebhookService>();
    }

    [Fact]
    public async Task ARenamedHeader_NeedsItsValueAgain_AndTheSavedHeadersStay()
    {
        var id = await CreateAsync(new() { ["X-Api-Key"] = "secret", ["X-Source"] = "shop" });

        var renamed = await UpdateHeadersAsync(id, new() { ["X-ERP-Key"] = Mask, ["X-Source"] = Mask });

        renamed.Success.ShouldBeFalse();
        renamed.Messages.ShouldHaveSingleItem().Message.ShouldBe("Enter the value of header 'X-ERP-Key' again.");
        (await HeadersAsync(id)).ShouldBe(["X-Api-Key: secret", "X-Source: shop"], ignoreOrder: true);
    }

    [Fact]
    public async Task ARenamedHeader_WithItsValue_IsSaved()
    {
        var id = await CreateAsync(new() { ["X-Api-Key"] = "secret", ["X-Source"] = "shop" });

        var renamed = await UpdateHeadersAsync(id, new() { ["X-ERP-Key"] = "secret", ["x-source"] = Mask });

        renamed.Success.ShouldBeTrue(renamed.Messages.FirstOrDefault()?.Message);
        (await HeadersAsync(id)).ShouldBe(["X-ERP-Key: secret", "x-source: shop"], ignoreOrder: true);
    }

    [Fact]
    public async Task ANewSubscription_CannotHaveTheMaskAsAValue()
    {
        var created = await _webhooks.CreateSubscriptionAsync(Subscription(new() { ["X-Api-Key"] = Mask }));

        created.Success.ShouldBeFalse();
        created.Messages.ShouldHaveSingleItem().Message.ShouldBe("Enter the value of header 'X-Api-Key' again.");
    }

    private async Task<Guid> CreateAsync(Dictionary<string, string> headers)
    {
        var created = await _webhooks.CreateSubscriptionAsync(Subscription(headers));
        created.Success.ShouldBeTrue(created.Messages.FirstOrDefault()?.Message);
        return created.ResultObject!.Id;
    }

    private static CreateWebhookSubscriptionParameters Subscription(Dictionary<string, string> headers) => new()
    {
        Name = "ERP",
        Topic = "order.created",
        TargetUrl = "https://erp.example.com/hook",
        Headers = headers
    };

    private Task<CrudResult<WebhookSubscription>> UpdateHeadersAsync(
        Guid id,
        Dictionary<string, string> headers) =>
        _webhooks.UpdateSubscriptionAsync(new UpdateWebhookSubscriptionParameters { Id = id, Headers = headers });

    private async Task<List<string>> HeadersAsync(Guid id) =>
        [.. (await _webhooks.GetSubscriptionAsync(id)).ShouldNotBeNull().Headers.Select(h => $"{h.Key}: {h.Value}")];
}
