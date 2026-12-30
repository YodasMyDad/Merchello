using Merchello.Controllers;
using Merchello.Core.Customers.Models;
using Merchello.Core.Data;
using Merchello.Core.Email;
using Merchello.Core.Email.Interfaces;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Email.Services.Parameters;
using Merchello.Core.Localization.Dtos;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Notifications.CustomerNotifications;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Handlers;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Models.Enums;
using Merchello.Core.Webhooks.Services;
using Merchello.Core.Webhooks.Services.Interfaces;
using Merchello.Core.Webhooks.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Mail;
using Umbraco.Cms.Core.Models.Email;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Webhooks;

[Collection("Integration Tests")]
public class AuditBatchB08WebhooksAndEmailTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB08WebhooksAndEmailTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task S10_01_MultiStoreWebhookFanOut_PreservesStoreScopeAcrossSuppressFlow_AndDoesNotAbandon()
    {
        var storeB = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "store-b", IsDefault = false };

        var sub1 = new WebhookSubscription
        {
            Id = Guid.NewGuid(),
            StoreId = storeB.Id,
            Name = "Store B Hook 1",
            Topic = "order.created",
            TargetUrl = "https://partner1.example.com/hook",
            Secret = "sec_1",
            IsActive = true,
            DateCreated = DateTime.UtcNow,
            DateUpdated = DateTime.UtcNow
        };
        var sub2 = new WebhookSubscription
        {
            Id = Guid.NewGuid(),
            StoreId = storeB.Id,
            Name = "Store B Hook 2",
            Topic = "order.created",
            TargetUrl = "https://partner2.example.com/hook",
            Secret = "sec_2",
            IsActive = true,
            DateCreated = DateTime.UtcNow,
            DateUpdated = DateTime.UtcNow
        };

        await using (var db = _fixture.CreateDbContext())
        {
            db.WebhookSubscriptions.AddRange(sub1, sub2);
            await db.SaveChangesAsync();
        }
        _fixture.DbContext.ChangeTracker.Clear();

        // Simulate child notification DI scope reading Store B solely via HttpContext.Items (no _requestState set)
        var httpContextAccessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var outerStoreContext = new StoreContext(httpContextAccessor);
        outerStoreContext.SetStore(storeB.Id, storeB.StoreKey, isDefaultStore: false);
        var childScopeStoreContext = new StoreContext(httpContextAccessor);

        var dispatcherMock = new Mock<IWebhookDispatcher>();
        dispatcherMock
            .Setup(d => d.SendAsync(It.IsAny<OutboundDelivery>(), It.IsAny<WebhookSubscription>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OutboundDeliveryResult
            {
                Success = true,
                StatusCode = 200,
                ResponseBody = "ok",
                DurationMs = 5
            });

        var webhookService = new WebhookService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IWebhookTopicRegistry>(),
            dispatcherMock.Object,
            Options.Create(new WebhookSettings()),
            NullLogger<WebhookService>.Instance,
            storeContext: childScopeStoreContext);

        // Fan-out across 2 Store B subscriptions triggers ExecutionContext.SuppressFlow() + Task.Run
        var deliveryId = await webhookService.QueueDeliveryAsync(
            "order.created",
            new { OrderId = Guid.NewGuid() },
            Guid.NewGuid(),
            "Order");

        deliveryId.ShouldNotBe(Guid.Empty);

        await using var verifyDb = _fixture.CreateDbContext();
        var deliveries = await verifyDb.OutboundDeliveries
            .AsNoTracking()
            .Where(d => d.DeliveryType == OutboundDeliveryType.Webhook && d.StoreId == storeB.Id)
            .ToListAsync();

        deliveries.Count.ShouldBe(2);
        deliveries.ShouldAllBe(d => d.Status == OutboundDeliveryStatus.Succeeded);
        deliveries.ShouldNotContain(d => d.Status == OutboundDeliveryStatus.Abandoned);
    }

    [Fact]
    public async Task S10_01_WebhookNotificationHandler_SynchronouslyBindsEntityStoreScope_FromAllStoresScope()
    {
        var storeB = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "store-b", IsDefault = false };
        var storeContext = new StoreContext(new HttpContextAccessor());
        var multiStoreMock = new Mock<IMerchelloMultiStoreService>();
        multiStoreMock.Setup(m => m.GetStoreByIdAsync(storeB.Id, It.IsAny<CancellationToken>())).ReturnsAsync(storeB);

        Guid? observedStoreId = null;
        bool? observedIsAllStores = null;
        var webhookServiceMock = new Mock<IWebhookService>();
        webhookServiceMock
            .Setup(w => w.QueueDeliveryAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                observedStoreId = storeContext.CurrentStoreId;
                observedIsAllStores = storeContext.IsAllStoresScope;
            })
            .ReturnsAsync(Guid.NewGuid());

        var handler = new WebhookNotificationHandler(
            webhookServiceMock.Object,
            Options.Create(new WebhookSettings()),
            NullLogger<WebhookNotificationHandler>.Instance,
            storeContext: storeContext,
            multiStoreService: multiStoreMock.Object);

        var order = new Core.Accounting.Models.Order
        {
            Id = Guid.NewGuid(),
            StoreId = storeB.Id,
            InvoiceId = Guid.NewGuid()
        };

        using (storeContext.BeginAllStoresScope())
        {
            await handler.HandleAsync(new OrderCreatedNotification(order), CancellationToken.None);
        }

        observedStoreId.ShouldBe(storeB.Id);
        observedIsAllStores.ShouldBe(false);
    }

    [Fact]
    public async Task S10_06_WebhookService_UpdateSubscription_PreservesMaskedCustomHeadersAndUpdatesChangedOnes()
    {
        var webhookService = _fixture.GetService<IWebhookService>();
        var created = await webhookService.CreateSubscriptionAsync(new CreateWebhookSubscriptionParameters
        {
            Name = "Header Secret Hook",
            Topic = "order.created",
            TargetUrl = "https://headers.example.com/hook",
            Headers = new Dictionary<string, string>
            {
                ["X-Partner-Secret"] = "original-secret-value",
                ["X-Rotate-Me"] = "old-token",
                ["X-Remove-Me"] = "delete-me"
            }
        });
        created.Success.ShouldBeTrue();
        var subId = created.ResultObject!.Id;

        var updated = await webhookService.UpdateSubscriptionAsync(new UpdateWebhookSubscriptionParameters
        {
            Id = subId,
            Headers = new Dictionary<string, string>
            {
                ["X-Partner-Secret"] = WebhookService.MaskedHeaderValuePlaceholder,
                ["X-Rotate-Me"] = "new-rotated-token"
            }
        });
        updated.Success.ShouldBeTrue();

        var reloaded = await webhookService.GetSubscriptionAsync(subId);
        reloaded.ShouldNotBeNull();
        reloaded!.Headers["X-Partner-Secret"].ShouldBe("original-secret-value");
        reloaded.Headers["X-Rotate-Me"].ShouldBe("new-rotated-token");
        reloaded.Headers.ContainsKey("X-Remove-Me").ShouldBeFalse();
    }

    [Fact]
    public async Task S10_03_EmailService_DoesNotReclaimRecentSendingDelivery_ButReclaimsAfter10Minutes()
    {
        var emailSenderMock = new Mock<IEmailSender>();
        emailSenderMock.Setup(x => x.CanSendRequiredEmail()).Returns(true);
        emailSenderMock
            .Setup(s => s.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<TimeSpan?>()))
            .Returns(Task.CompletedTask);

        var config = new EmailConfiguration
        {
            Id = Guid.NewGuid(),
            Name = "Order Created",
            Topic = "order.created",
            Enabled = true,
            TemplatePath = "OrderConfirmation.cshtml",
            ToExpression = "buyer@example.com",
            SubjectExpression = "Order Confirmation"
        };

        var recentSendingId = Guid.NewGuid();
        var staleSendingId = Guid.NewGuid();

        await using (var db = _fixture.CreateDbContext())
        {
            db.EmailConfigurations.Add(config);
            db.OutboundDeliveries.AddRange(
                new OutboundDelivery
                {
                    Id = recentSendingId,
                    DeliveryType = OutboundDeliveryType.Email,
                    ConfigurationId = config.Id,
                    Topic = config.Topic,
                    Status = OutboundDeliveryStatus.Sending,
                    EmailRecipients = "recent@example.com",
                    EmailSubject = "In-flight",
                    EmailFrom = "store@example.com",
                    EmailBody = "<p>Recent</p>",
                    DateCreated = DateTime.UtcNow.AddMinutes(-6),
                    DateSent = DateTime.UtcNow.AddMinutes(-5) // < 10 min: MUST NOT reclaim
                },
                new OutboundDelivery
                {
                    Id = staleSendingId,
                    DeliveryType = OutboundDeliveryType.Email,
                    ConfigurationId = config.Id,
                    Topic = config.Topic,
                    Status = OutboundDeliveryStatus.Sending,
                    EmailRecipients = "stale@example.com",
                    EmailSubject = "Stale",
                    EmailFrom = "store@example.com",
                    EmailBody = "<p>Stale</p>",
                    DateCreated = DateTime.UtcNow.AddMinutes(-15),
                    DateSent = DateTime.UtcNow.AddMinutes(-11) // > 10 min: MUST reclaim
                });
            await db.SaveChangesAsync();
        }
        _fixture.DbContext.ChangeTracker.Clear();

        var emailService = CreateEmailService(emailSender: emailSenderMock.Object);
        await emailService.ProcessPendingRetriesAsync();

        await using var verifyDb = _fixture.CreateDbContext();
        var recent = await verifyDb.OutboundDeliveries.AsNoTracking().FirstAsync(d => d.Id == recentSendingId);
        var stale = await verifyDb.OutboundDeliveries.AsNoTracking().FirstAsync(d => d.Id == staleSendingId);

        recent.Status.ShouldBe(OutboundDeliveryStatus.Sending);
        stale.Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
        emailSenderMock.Verify(
            s => s.SendAsync(It.Is<EmailMessage>(m => m.To.Contains("stale@example.com")), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<TimeSpan?>()),
            Times.Once);
        emailSenderMock.Verify(
            s => s.SendAsync(It.Is<EmailMessage>(m => m.To.Contains("recent@example.com")), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<TimeSpan?>()),
            Times.Never);
    }

    [Fact]
    public async Task S10_04_LocalizedEmailBodyTemplate_HtmlEncodesTokens_AndCompilesMjmlFailClosed()
    {
        var config = new EmailConfiguration
        {
            Id = Guid.NewGuid(),
            Name = "Welcome",
            Topic = "customer.created",
            Enabled = true,
            TemplatePath = "Welcome.cshtml",
            ToExpression = "{{customer.email}}",
            SubjectExpression = "Welcome"
        };

        await using (var db = _fixture.CreateDbContext())
        {
            db.EmailConfigurations.Add(config);
            await db.SaveChangesAsync();
        }

        var localizationMock = new Mock<ICatalogLocalizationService>();
        localizationMock
            .Setup(l => l.GetEmailTranslationAsync(config.Id, "fr-FR", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EmailConfigurationTranslationDto
            {
                EmailConfigurationId = config.Id,
                Culture = "fr-FR",
                BodyTemplate = "<mjml><mj-body><mj-section><mj-column><mj-text>Bonjour {{customer.firstName}}</mj-text></mj-column></mj-section></mj-body></mjml>"
            });

        var emailService = CreateEmailService(
            catalogLocalizationService: localizationMock.Object,
            mjmlCompiler: new MjmlCompiler(NullLogger<MjmlCompiler>.Instance));

        var customer = new Customer
        {
            Id = Guid.NewGuid(),
            Email = "buyer@example.com",
            FirstName = "<script>alert('xss')</script>",
            PreferredCulture = "fr-FR"
        };

        var delivery = await emailService.QueueDeliveryAsync(config, new CustomerCreatedNotification(customer));

        delivery.Status.ShouldBe(OutboundDeliveryStatus.Pending);
        delivery.EmailBody.ShouldNotBeNull();
        delivery.EmailBody!.ShouldNotContain("<mjml>");
        delivery.EmailBody!.ShouldNotContain("<script>");
        delivery.EmailBody!.ShouldContain("&lt;script&gt;");

        // Verify fail-closed when MJML compilation fails
        var failingMjmlMock = new Mock<IMjmlCompiler>();
        failingMjmlMock.Setup(m => m.IsMjml(It.IsAny<string>())).Returns(true);
        failingMjmlMock.Setup(m => m.Compile(It.IsAny<string>()))
            .Returns(new MjmlCompileResult(string.Empty, ["Invalid MJML syntax"], false));

        var failingEmailService = CreateEmailService(
            catalogLocalizationService: localizationMock.Object,
            mjmlCompiler: failingMjmlMock.Object);

        var failedDelivery = await failingEmailService.QueueDeliveryAsync(config, new CustomerCreatedNotification(customer));
        failedDelivery.Status.ShouldBe(OutboundDeliveryStatus.Failed);
        (failedDelivery.ErrorMessage ?? string.Empty).ShouldContain("MJML");
    }

    [Fact]
    public async Task S10_05_QueueDeliveryAsync_ValidatesSubjectCcBccReplyTo_ForUnresolvedTokensCrlfAndInvalidAddresses()
    {
        var emailService = CreateEmailService();
        var customer = new Customer { Id = Guid.NewGuid(), Email = "valid@example.com", FirstName = "Alice" };
        var notification = new CustomerCreatedNotification(customer);

        var badConfigs = new[]
        {
            new EmailConfiguration
            {
                Id = Guid.NewGuid(), Name = "Bad Subject Token", Topic = "customer.created", Enabled = true,
                TemplatePath = "Test.cshtml", ToExpression = "valid@example.com",
                SubjectExpression = "Hello {{customer.nonExistentProp}}"
            },
            new EmailConfiguration
            {
                Id = Guid.NewGuid(), Name = "Bad Subject CRLF", Topic = "customer.created", Enabled = true,
                TemplatePath = "Test.cshtml", ToExpression = "valid@example.com",
                SubjectExpression = "Hello\r\nBcc: attacker@evil.test"
            },
            new EmailConfiguration
            {
                Id = Guid.NewGuid(), Name = "Bad CC Token", Topic = "customer.created", Enabled = true,
                TemplatePath = "Test.cshtml", ToExpression = "valid@example.com",
                SubjectExpression = "Hi", CcExpression = "{{customer.missingCc}}"
            },
            new EmailConfiguration
            {
                Id = Guid.NewGuid(), Name = "Bad BCC Address", Topic = "customer.created", Enabled = true,
                TemplatePath = "Test.cshtml", ToExpression = "valid@example.com",
                SubjectExpression = "Hi", BccExpression = "not-an-email"
            },
            new EmailConfiguration
            {
                Id = Guid.NewGuid(), Name = "Bad ReplyTo Token", Topic = "customer.created", Enabled = true,
                TemplatePath = "Test.cshtml", ToExpression = "valid@example.com",
                SubjectExpression = "Hi", ReplyToExpression = "{{customer.missingReplyTo}}"
            }
        };

        await using (var db = _fixture.CreateDbContext())
        {
            db.EmailConfigurations.AddRange(badConfigs);
            await db.SaveChangesAsync();
        }
        _fixture.DbContext.ChangeTracker.Clear();

        foreach (var cfg in badConfigs)
        {
            var delivery = await emailService.QueueDeliveryAsync(cfg, notification);
            delivery.Status.ShouldBe(OutboundDeliveryStatus.Failed, $"Config '{cfg.Name}' should have failed validation.");
            delivery.ErrorMessage.ShouldNotBeNullOrWhiteSpace();
        }

        await using var verifyDb = _fixture.CreateDbContext();
        foreach (var cfg in badConfigs)
        {
            var reloaded = await verifyDb.EmailConfigurations.AsNoTracking().FirstAsync(c => c.Id == cfg.Id);
            reloaded.TotalFailed.ShouldBe(1);
        }
    }

    [Fact]
    public async Task S10_08_EmailConfigurationPagination_ClampsPageAndPageSizeInServiceAndController()
    {
        await using (var db = _fixture.CreateDbContext())
        {
            for (var i = 0; i < 202; i++)
            {
                db.EmailConfigurations.Add(new EmailConfiguration
                {
                    Id = Guid.NewGuid(),
                    Name = $"Clamp Test {i:D3}",
                    Topic = "order.created",
                    Enabled = true,
                    TemplatePath = "Test.cshtml",
                    ToExpression = "buyer@example.com",
                    SubjectExpression = "Test"
                });
            }

            await db.SaveChangesAsync();
        }
        _fixture.DbContext.ChangeTracker.Clear();

        var configService = _fixture.GetService<IEmailConfigurationService>();
        var pageResult = await configService.QueryAsync(new EmailConfigurationQueryParameters
        {
            Page = 0,
            PageSize = 10_000
        });

        pageResult.PageIndex.ShouldBe(1);
        pageResult.Items.Count().ShouldBe(200);
        pageResult.TotalPages.ShouldBe(2);

        var minPageResult = await configService.QueryAsync(new EmailConfigurationQueryParameters
        {
            Page = -5,
            PageSize = -10
        });
        minPageResult.PageIndex.ShouldBe(1);
        minPageResult.Items.Count().ShouldBe(1);

        var controller = new EmailConfigurationApiController(
            configService,
            _fixture.GetService<IEmailService>(),
            _fixture.GetService<IEmailTopicRegistry>());

        var controllerResult = await controller.GetConfigurations(
            topic: null,
            category: null,
            enabled: null,
            searchTerm: null,
            page: -3,
            pageSize: 99_999);

        controllerResult.PageIndex.ShouldBe(1);
        controllerResult.Items.Count().ShouldBe(200);
        controllerResult.TotalPages.ShouldBe(2);
    }

    private EmailService CreateEmailService(
        IEmailSender? emailSender = null,
        ICatalogLocalizationService? catalogLocalizationService = null,
        IMjmlCompiler? mjmlCompiler = null)
    {
        var templateRendererMock = new Mock<IEmailTemplateRenderer>();
        templateRendererMock
            .Setup(r => r.RenderAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<p>Rendered</p>");

        return new EmailService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IEmailConfigurationService>(),
            _fixture.GetService<IEmailTokenResolver>(),
            _fixture.GetService<IEmailAttachmentResolver>(),
            _fixture.GetService<IEmailAttachmentStorageService>(),
            templateRendererMock.Object,
            emailSender ?? new Mock<IEmailSender>().Object,
            _fixture.GetService<ISampleNotificationFactory>(),
            _fixture.GetService<IOptions<EmailSettings>>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            NullLogger<EmailService>.Instance,
            _fixture.GetService<IMerchelloStoreSettingsService>(),
            catalogLocalizationService: catalogLocalizationService,
            mjmlCompiler: mjmlCompiler);
    }
}
