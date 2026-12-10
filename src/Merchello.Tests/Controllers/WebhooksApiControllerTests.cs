using Merchello.Controllers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Dtos;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Models.Enums;
using Merchello.Core.Webhooks.Services;
using Merchello.Core.Webhooks.Services.Interfaces;
using Merchello.Core.Webhooks.Services.Parameters;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Controllers;

public class WebhooksApiControllerTests
{
    [Fact]
    public async Task SendTest_WithMissingSubscription_ReturnsNotFound()
    {
        var webhookServiceMock = new Mock<IWebhookService>();
        webhookServiceMock
            .Setup(x => x.GetSubscriptionAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((WebhookSubscription?)null);

        var topicRegistryMock = new Mock<IWebhookTopicRegistry>();
        var controller = new WebhooksApiController(webhookServiceMock.Object, topicRegistryMock.Object);

        var result = await controller.SendTest(Guid.NewGuid(), CancellationToken.None);

        result.ShouldBeOfType<NotFoundResult>();
        webhookServiceMock.Verify(
            x => x.SendTestAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GetDeliveries_WithStatusesFilter_PassesMultiStatusQueryParameters()
    {
        var capturedParameters = default(OutboundDeliveryQueryParameters);
        var webhookServiceMock = new Mock<IWebhookService>();
        webhookServiceMock
            .Setup(x => x.QueryDeliveriesAsync(It.IsAny<OutboundDeliveryQueryParameters>(), It.IsAny<CancellationToken>()))
            .Callback<OutboundDeliveryQueryParameters, CancellationToken>((parameters, _) => capturedParameters = parameters)
            .ReturnsAsync(new PaginatedList<OutboundDelivery>([], 0, 1, 20));

        var topicRegistryMock = new Mock<IWebhookTopicRegistry>();
        var controller = new WebhooksApiController(webhookServiceMock.Object, topicRegistryMock.Object);

        var subscriptionId = Guid.NewGuid();
        var result = await controller.GetDeliveries(
            subscriptionId,
            OutboundDeliveryStatus.Pending,
            [OutboundDeliveryStatus.Failed, OutboundDeliveryStatus.Abandoned],
            1,
            20,
            CancellationToken.None);

        result.ShouldNotBeNull();
        capturedParameters.ShouldNotBeNull();
        capturedParameters!.ConfigurationId.ShouldBe(subscriptionId);
        capturedParameters.DeliveryType.ShouldBe(OutboundDeliveryType.Webhook);
        capturedParameters.Statuses.ShouldNotBeNull();
        capturedParameters.Statuses!.Count.ShouldBe(2);
        capturedParameters.Statuses.ShouldContain(OutboundDeliveryStatus.Failed);
        capturedParameters.Statuses.ShouldContain(OutboundDeliveryStatus.Abandoned);
    }

    [Fact]
    public async Task GetDelivery_AndRetryDelivery_WithEmailDelivery_ReturnNotFound()
    {
        var emailDeliveryId = Guid.NewGuid();
        var webhookServiceMock = new Mock<IWebhookService>();
        webhookServiceMock
            .Setup(x => x.GetDeliveryAsync(emailDeliveryId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OutboundDelivery
            {
                Id = emailDeliveryId,
                DeliveryType = OutboundDeliveryType.Email,
                Status = OutboundDeliveryStatus.Failed
            });

        var controller = new WebhooksApiController(webhookServiceMock.Object, new Mock<IWebhookTopicRegistry>().Object);

        (await controller.GetDelivery(emailDeliveryId, CancellationToken.None)).ShouldBeOfType<NotFoundResult>();
        (await controller.RetryDelivery(emailDeliveryId, CancellationToken.None)).ShouldBeOfType<NotFoundResult>();
        webhookServiceMock.Verify(x => x.RetryDeliveryAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RetryDelivery_WhenCurrentlySending_ReturnsConflict()
    {
        var deliveryId = Guid.NewGuid();
        var webhookServiceMock = new Mock<IWebhookService>();
        webhookServiceMock
            .Setup(x => x.GetDeliveryAsync(deliveryId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OutboundDelivery
            {
                Id = deliveryId,
                DeliveryType = OutboundDeliveryType.Webhook,
                Status = OutboundDeliveryStatus.Sending
            });

        var controller = new WebhooksApiController(webhookServiceMock.Object, new Mock<IWebhookTopicRegistry>().Object);

        var result = await controller.RetryDelivery(deliveryId, CancellationToken.None);

        result.ShouldBeOfType<ConflictObjectResult>();
        webhookServiceMock.Verify(x => x.RetryDeliveryAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CreateSubscription_ReturnsUmbracoPrefixedLocationAndSecretOnce()
    {
        var subscriptionId = Guid.NewGuid();
        var webhookServiceMock = new Mock<IWebhookService>();
        webhookServiceMock
            .Setup(x => x.CreateSubscriptionAsync(It.IsAny<CreateWebhookSubscriptionParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<WebhookSubscription>
            {
                ResultObject = new WebhookSubscription
                {
                    Id = subscriptionId,
                    Name = "Orders",
                    Topic = "order.created",
                    TargetUrl = "https://example.com/hook",
                    Secret = "generated-secret-value",
                    AuthType = WebhookAuthType.HmacSha256
                }
            });

        var controller = new WebhooksApiController(webhookServiceMock.Object, new Mock<IWebhookTopicRegistry>().Object);

        var result = await controller.CreateSubscription(new CreateWebhookSubscriptionDto
        {
            Name = "Orders",
            Topic = "order.created",
            TargetUrl = "https://example.com/hook"
        }, CancellationToken.None);

        var created = result.ShouldBeOfType<CreatedResult>();
        created.Location.ShouldBe($"/umbraco/api/v1/webhooks/{subscriptionId}");
        var dto = created.Value.ShouldBeOfType<WebhookSubscriptionDto>();
        dto.Secret.ShouldBe("generated-secret-value");
    }

    [Fact]
    public async Task GetSubscription_ExposesHasAuthHeaderValueWithoutLeakingCredential()
    {
        var subscriptionId = Guid.NewGuid();
        var webhookServiceMock = new Mock<IWebhookService>();
        webhookServiceMock
            .Setup(x => x.GetSubscriptionAsync(subscriptionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebhookSubscription
            {
                Id = subscriptionId,
                Name = "Bearer Hook",
                Topic = "order.created",
                TargetUrl = "https://example.com/hook",
                AuthType = WebhookAuthType.BearerToken,
                AuthHeaderValue = "super-secret-bearer-token",
                Headers = new Dictionary<string, string>
                {
                    ["X-Partner-Secret"] = "super-secret-partner-header"
                }
            });
        webhookServiceMock
            .Setup(x => x.GetRecentDeliveriesAsync(subscriptionId, 10, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var controller = new WebhooksApiController(webhookServiceMock.Object, new Mock<IWebhookTopicRegistry>().Object);

        var result = await controller.GetSubscription(subscriptionId, CancellationToken.None);

        var ok = result.ShouldBeOfType<OkObjectResult>();
        var dto = ok.Value.ShouldBeOfType<WebhookSubscriptionDetailDto>();
        dto.HasAuthHeaderValue.ShouldBeTrue();
        dto.HasCustomHeaders.ShouldBeTrue();
        dto.Headers["X-Partner-Secret"].ShouldBe(WebhookService.MaskedHeaderValuePlaceholder);
        dto.Headers["X-Partner-Secret"].ShouldNotContain("super-secret-partner-header");
        dto.Secret.ShouldBeNull();
    }
}
