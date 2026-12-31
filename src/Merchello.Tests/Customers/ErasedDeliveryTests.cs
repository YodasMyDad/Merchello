using Merchello.Core;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Models.Enums;
using Merchello.Core.Webhooks.Services;
using Merchello.Core.Webhooks.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// A webhook or an email about an erased customer has no content any more, so it is never sent again.
/// </summary>
[Collection("Integration Tests")]
public class ErasedDeliveryTests
{
    private const string Email = "jo@example.com";

    private readonly ServiceTestFixture _fixture;
    private readonly Mock<IWebhookDispatcher> _receiver = new();

    public ErasedDeliveryTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task WebhookThatStaffRetry_IsNotSent()
    {
        var (customer, delivery) = await SeedAsync(OutboundDeliveryType.Webhook);
        await EraseAsync(customer);

        using (var scope = _fixture.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IWebhookService>().RetryDeliveryAsync(delivery);
        }

        (await GetAsync(delivery)).Status.ShouldBe(OutboundDeliveryStatus.Failed, "it is not put in the queue");

        // One that was in the queue already when the customer was erased.
        await SendAsync(delivery);

        _receiver.VerifyNoOtherCalls();
        (await GetAsync(delivery)).Status.ShouldBe(OutboundDeliveryStatus.Abandoned);
    }

    [Theory]
    [InlineData(false, OutboundDeliveryStatus.Abandoned)]
    [InlineData(true, OutboundDeliveryStatus.Succeeded)]
    public async Task WebhookThatIsBeingSentDuringTheErasure_IsNotSentAgain_AndTheAnswerIsNotKept(bool isAccepted, OutboundDeliveryStatus status)
    {
        var (customer, delivery) = await SeedAsync(OutboundDeliveryType.Webhook);
        _receiver
            .Setup(r => r.SendAsync(It.IsAny<OutboundDelivery>(), It.IsAny<WebhookSubscription>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await EraseAsync(customer);
                return new OutboundDeliveryResult
                {
                    Success = isAccepted,
                    StatusCode = isAccepted ? 200 : 500,
                    ResponseBody = $"Unknown customer {Email}",
                    ErrorMessage = isAccepted ? null : $"Unknown customer {Email}"
                };
            });

        await SendAsync(delivery);

        _receiver.Verify(r => r.SendAsync(It.IsAny<OutboundDelivery>(), It.IsAny<WebhookSubscription>(), It.IsAny<CancellationToken>()), Times.Once);
        var stored = await GetAsync(delivery);
        stored.Status.ShouldBe(status);
        stored.NextRetryUtc.ShouldBeNull();
        stored.ResponseBody.ShouldBeNull();
        (stored.ErrorMessage ?? string.Empty).ShouldNotContain(Email);
    }

    [Fact]
    public async Task EmailThatStaffRetry_IsRefusedWithTheReason()
    {
        var (customer, delivery) = await SeedAsync(OutboundDeliveryType.Email);
        await EraseAsync(customer);

        var retried = await _fixture.GetService<IEmailService>().RetryDeliveryAsync(delivery);

        retried.Success.ShouldBeFalse();
        retried.Messages.Single().Message!.ShouldContain("the customer was erased");
        (await GetAsync(delivery)).Status.ShouldBe(OutboundDeliveryStatus.Failed);
    }

    private async Task<(Customer Customer, Guid DeliveryId)> SeedAsync(OutboundDeliveryType type)
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(Email);
        var subscription = new WebhookSubscription
        {
            Name = "ERP",
            Topic = Constants.WebhookTopics.CustomerUpdated,
            TargetUrl = "https://erp.example.com/hook"
        };
        var delivery = new OutboundDelivery
        {
            DeliveryType = type,
            ConfigurationId = subscription.Id,
            Topic = subscription.Topic,
            EntityType = "Customer",
            EntityId = customer.Id,
            Status = OutboundDeliveryStatus.Failed,
            RequestBody = type == OutboundDeliveryType.Webhook ? $$"""{"email":"{{Email}}"}""" : null,
            EmailRecipients = type == OutboundDeliveryType.Email ? Email : null,
            EmailBody = type == OutboundDeliveryType.Email ? "Hello" : null
        };
        _fixture.DbContext.WebhookSubscriptions.Add(subscription);
        _fixture.DbContext.OutboundDeliveries.Add(delivery);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return (customer, delivery.Id);
    }

    private async Task EraseAsync(Customer customer)
    {
        using var scope = _fixture.CreateScope();
        var erased = await scope.ServiceProvider.GetRequiredService<ICustomerPrivacyService>()
            .EraseCustomerAsync(new EraseCustomerParameters { CustomerId = customer.Id, Reason = "Request" });
        erased.Success.ShouldBeTrue(string.Join("; ", erased.Messages.Select(m => m.Message)));
    }

    private async Task SendAsync(Guid deliveryId)
    {
        await using (var db = _fixture.CreateDbContext())
        {
            await db.OutboundDeliveries.Where(d => d.Id == deliveryId)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, OutboundDeliveryStatus.Pending));
        }

        using var scope = _fixture.CreateScope();
        await ActivatorUtilities.CreateInstance<WebhookService>(scope.ServiceProvider, _receiver.Object).DeliverAsync(deliveryId);
    }

    private async Task<OutboundDelivery> GetAsync(Guid id)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.OutboundDeliveries.AsNoTracking().SingleAsync(d => d.Id == id);
    }
}
