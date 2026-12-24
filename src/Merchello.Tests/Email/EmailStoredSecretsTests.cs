using Merchello.Core;
using Merchello.Core.Data;
using Merchello.Core.Email;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.Notifications.GiftCard;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Mail;
using Umbraco.Cms.Core.Models.Email;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Email;

/// <summary>
/// A gift card code reaches the shopper, but never the stored email that staff can open.
/// </summary>
[Collection("Integration Tests")]
public class EmailStoredSecretsTests : IDisposable
{
    private const string Code = "GIFT-7H2K-99QX-41MB";

    private readonly ServiceTestFixture _fixture;
    private readonly IEmailService _emailService;
    private readonly Mock<IEmailSender> _emailSender;
    private readonly List<EmailMessage> _sent = [];
    private bool _mailServerIsDown;

    public EmailStoredSecretsTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _emailService = _fixture.GetService<IEmailService>();
        _emailSender = Mock.Get(_fixture.GetService<IEmailSender>());
        _emailSender
            .Setup(x => x.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<TimeSpan?>()))
            .Returns((EmailMessage message, string _, bool _, TimeSpan? _) =>
            {
                if (_mailServerIsDown)
                {
                    return Task.FromException(new InvalidOperationException("Mail server unavailable"));
                }

                _sent.Add(message);
                return Task.CompletedTask;
            });
    }

    public void Dispose() => _emailSender
        .Setup(x => x.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<TimeSpan?>()))
        .Returns(Task.CompletedTask);

    [Fact]
    public async Task GiftCardExpiring_StoresNeitherTheBodyNorTheCodeInTheSubject()
    {
        var delivery = await QueueExpiringAsync("Your card {{giftCard.code}} ends soon");

        var waiting = await GetAsync(delivery.Id);
        waiting.EmailSubject.ShouldBe("Your card [hidden] ends soon");
        waiting.EmailBody.ShouldNotBeNull().ShouldNotContain("<p>");
        var detail = (await _emailService.GetDeliveryDetailAsync(delivery.Id))!;
        detail.IsBodyRedacted.ShouldBeTrue();
        detail.EmailBody.ShouldBe(EmailService.RedactedBodyPlaceholder);
        detail.EmailSubject.ShouldBe("Your card [hidden] ends soon");

        (await _emailService.DeliverAsync(delivery.Id)).ShouldBeTrue();

        var message = _sent.ShouldHaveSingleItem();
        message.Subject.ShouldBe($"Your card {Code} ends soon");
        message.Body.ShouldNotBeNull().ShouldNotContain("merchello-subject");
        (await GetAsync(delivery.Id)).EmailBody.ShouldBe(EmailService.RedactedBodyPlaceholder);
    }

    [Fact]
    public async Task HiddenSubject_IsStillCompleteOnARetry()
    {
        var delivery = await QueueExpiringAsync("Card {{giftCard.code}}");
        _mailServerIsDown = true;
        (await _emailService.DeliverAsync(delivery.Id)).ShouldBeFalse();
        _mailServerIsDown = false;

        var result = await _emailService.RetryDeliveryAsync(delivery.Id);

        result.Success.ShouldBeTrue();
        _sent.ShouldHaveSingleItem().Subject.ShouldBe($"Card {Code}");
    }

    [Fact]
    public async Task Retry_OfASentGiftCardEmail_IsRefusedWithAReason()
    {
        var delivery = await QueueExpiringAsync("Card");
        await _emailService.DeliverAsync(delivery.Id);

        var result = await _emailService.RetryDeliveryAsync(delivery.Id);

        result.Success.ShouldBeFalse();
        result.Messages[0].Message.ShouldNotBeNull().ShouldContain("Send the email again");
        _sent.Count.ShouldBe(1);
    }

    [Fact]
    public async Task UnresolvedToken_DoesNotPutTheCodeInTheErrorMessage()
    {
        var delivery = await QueueExpiringAsync("{{giftCard.code}} {{giftCard.doesNotExist}}");

        delivery.Status.ShouldBe(OutboundDeliveryStatus.Failed);
        delivery.ErrorMessage.ShouldNotBeNull().ShouldNotContain(Code);
        delivery.EmailSubject.ShouldNotBeNull().ShouldNotContain(Code);
    }

    [Fact]
    public async Task RowsStoredByAnEarlierVersion_LoseTheirCodeOnceFinished()
    {
        var card = CreateGiftCard();
        var sent = CreateOldRow(card.Id, OutboundDeliveryStatus.Succeeded);
        var waiting = CreateOldRow(card.Id, OutboundDeliveryStatus.Pending);
        await using (var db = _fixture.CreateDbContext())
        {
            db.GiftCards.Add(card);
            db.OutboundDeliveries.AddRange(sent, waiting);
            await db.SaveChangesAsync();
        }

        (await _emailService.GetDeliveryDetailAsync(sent.Id))!.EmailBody.ShouldBe(EmailService.RedactedBodyPlaceholder);

        await CreateJob().HideStoredEmailSecretsAsync(CancellationToken.None);

        var cleaned = await GetAsync(sent.Id);
        cleaned.EmailBody.ShouldBe(EmailService.RedactedBodyPlaceholder);
        cleaned.EmailSubject.ShouldBe("Your card [hidden]");

        (await _emailService.DeliverAsync(waiting.Id)).ShouldBeTrue();
        _sent.ShouldHaveSingleItem().Body.ShouldNotBeNull().ShouldContain(Code);
        await CreateJob().HideStoredEmailSecretsAsync(CancellationToken.None);
        (await GetAsync(waiting.Id)).EmailSubject.ShouldBe("Your card [hidden]");
    }

    [Theory]
    [InlineData("Your basket: https://shop.example.com/checkout/recover/abc123", "Your basket: [hidden]")]
    [InlineData("Pay HTTPS://pay.example.com?token=abc123 today", "Pay [hidden] today")]
    [InlineData("Come back to https://shop.example.com", "Come back to https://shop.example.com")]
    [InlineData("Your basket is waiting", "Your basket is waiting")]
    public async Task LinkInASubjectStoredByAnEarlierVersion_IsHiddenOnceFinished(string subject, string expected)
    {
        var sent = CreateOldLinkRow(subject, OutboundDeliveryStatus.Succeeded);
        var waiting = CreateOldLinkRow(subject, OutboundDeliveryStatus.Retrying);
        await SaveAsync(sent, waiting);

        await CreateJob().HideStoredEmailSecretsAsync(CancellationToken.None);

        (await GetAsync(sent.Id)).EmailSubject.ShouldBe(expected);
        (await GetAsync(waiting.Id)).EmailSubject.ShouldBe(subject);

        (await _emailService.DeliverAsync(waiting.Id)).ShouldBeTrue();
        _sent.ShouldHaveSingleItem().Subject.ShouldBe(subject);
        await CreateJob().HideStoredEmailSecretsAsync(CancellationToken.None);
        (await GetAsync(waiting.Id)).EmailSubject.ShouldBe(expected);
    }

    [Fact]
    public async Task ManyLinksStoredByAnEarlierVersion_AreAllHiddenInOneRun()
    {
        await SaveAsync([.. Enumerable.Range(0, 1_100).Select(i => CreateOldLinkRow(
            i % 2 == 0 ? $"https://shop.example.com/checkout/recover/{i}" : "https://shop.example.com",
            OutboundDeliveryStatus.Succeeded))]);

        await CreateJob().HideStoredEmailSecretsAsync(CancellationToken.None);

        await using var db = _fixture.CreateDbContext();
        (await db.OutboundDeliveries.CountAsync(d => d.EmailSubject == EmailSecretTokens.HiddenValue)).ShouldBe(550);
    }

    [Fact]
    public async Task ManyCodesStoredByAnEarlierVersion_AreHiddenInEveryStore()
    {
        var cards = Enumerable.Range(0, 600).Select(i =>
        {
            var card = CreateGiftCard();
            card.Code = $"GIFT-{i:0000}-AB_%";
            return card;
        }).ToList();
        await using (var db = _fixture.CreateDbContext())
        {
            db.GiftCards.AddRange(cards);
            await db.SaveChangesAsync();
        }

        await SaveAsync([.. cards.Select((card, i) =>
        {
            var row = CreateOldRow(card.Id, OutboundDeliveryStatus.Succeeded);
            row.StoreId = i % 2 == 0 ? null : Guid.NewGuid();
            row.EmailSubject = $"Card {card.Code}!";
            return row;
        })]);

        await CreateJob().HideStoredEmailSecretsAsync(CancellationToken.None);
        await CreateJob().HideStoredEmailSecretsAsync(CancellationToken.None);

        await using var after = _fixture.CreateDbContext();
        (await after.OutboundDeliveries.CountAsync(d => d.EmailSubject!.Contains("GIFT-"))).ShouldBe(0);
    }

    [Fact]
    public async Task EmailWhoseSubjectWasHidden_CannotBeSentAgainWithTheHiddenSubject()
    {
        var card = CreateGiftCard();
        var failed = CreateOldRow(card.Id, OutboundDeliveryStatus.Failed);
        failed.Topic = Constants.EmailTopics.OrderCreated;
        await using (var db = _fixture.CreateDbContext())
        {
            db.GiftCards.Add(card);
            await db.SaveChangesAsync();
        }

        await SaveAsync(failed);
        await CreateJob().HideStoredEmailSecretsAsync(CancellationToken.None);

        (await GetAsync(failed.Id)).EmailSubject.ShouldBe("Your card [hidden]");
        (await _emailService.RetryDeliveryAsync(failed.Id)).Success.ShouldBeFalse();
        _sent.ShouldBeEmpty();
    }

    private static OutboundDelivery CreateOldLinkRow(string subject, OutboundDeliveryStatus status)
    {
        var row = CreateOldRow(Guid.NewGuid(), status);
        row.Topic = Constants.EmailTopics.CheckoutAbandonedFirst;
        row.EntityType = "AbandonedCheckout";
        row.EmailSubject = subject;
        return row;
    }

    private async Task SaveAsync(params OutboundDelivery[] rows)
    {
        await using var db = _fixture.CreateDbContext();
        db.OutboundDeliveries.AddRange(rows);
        await db.SaveChangesAsync();
    }

    private OutboundDeliveryJob CreateJob() => new(
        _fixture.GetService<IServiceScopeFactory>(),
        _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
        Mock.Of<ISeedDataInstallationState>(),
        Options.Create(new WebhookSettings()),
        Options.Create(new EmailSettings()),
        Mock.Of<IRuntimeState>(),
        NullLogger<OutboundDeliveryJob>.Instance);

    private static OutboundDelivery CreateOldRow(Guid giftCardId, OutboundDeliveryStatus status) => new()
    {
        DeliveryType = OutboundDeliveryType.Email,
        ConfigurationId = Guid.NewGuid(),
        Topic = Constants.EmailTopics.GiftCardExpiring,
        EntityId = giftCardId,
        EntityType = "GiftCard",
        Status = status,
        AttemptNumber = 0,
        EmailRecipients = "holder@example.com",
        EmailFrom = "shop@example.com",
        EmailSubject = $"Your card {Code}",
        EmailBody = $"<p>{Code}</p>"
    };

    private async Task<OutboundDelivery> QueueExpiringAsync(string subject)
    {
        var card = CreateGiftCard();
        var config = new EmailConfiguration
        {
            Name = "Expiring",
            Topic = Constants.EmailTopics.GiftCardExpiring,
            TemplatePath = "GiftCardExpiring.cshtml",
            ToExpression = "holder@example.com",
            SubjectExpression = subject,
            Enabled = true
        };
        await using (var db = _fixture.CreateDbContext())
        {
            db.GiftCards.Add(card);
            db.EmailConfigurations.Add(config);
            await db.SaveChangesAsync();
        }

        return await _emailService.QueueDeliveryAsync(config, new GiftCardExpiringNotification(card, 7), card.Id, "GiftCard");
    }

    private static GiftCard CreateGiftCard() => new()
    {
        Code = Code,
        InitialBalance = 50m,
        CurrentBalance = 50m,
        CurrencyCode = "USD",
        ExpirationDate = DateTime.UtcNow.AddDays(7)
    };

    private async Task<OutboundDelivery> GetAsync(Guid id)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.OutboundDeliveries.AsNoTracking().SingleAsync(d => d.Id == id);
    }
}
