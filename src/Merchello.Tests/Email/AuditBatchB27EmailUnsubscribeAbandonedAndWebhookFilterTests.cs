using System.Diagnostics;
using System.Net.Mail;
using System.Text;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Handlers;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Email;
using Merchello.Core.Email.Attachments;
using Merchello.Core.Email.Handlers;
using Merchello.Core.Email.Interfaces;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Email.Services.Parameters;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Base;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Notifications.DraftOrder;
using Merchello.Core.Notifications.GiftCard;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Webhooks.Handlers;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Services;
using Merchello.Core.Webhooks.Services.Interfaces;
using Merchello.Core.Webhooks.Services.Parameters;
using Merchello.Email.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Mail;
using Umbraco.Cms.Core.Models.Email;
using Umbraco.Cms.Infrastructure.Mail;
using Umbraco.Cms.Infrastructure.Mail.Interfaces;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Email;

[Collection("Integration Tests")]
public class AuditBatchB27EmailUnsubscribeAbandonedAndWebhookFilterTests
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB27EmailUnsubscribeAbandonedAndWebhookFilterTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    #region S10-03: Sensitive Email Body Redaction & Protection

    [Theory]
    [InlineData(Constants.EmailTopics.GiftCardDelivered)]
    [InlineData(Constants.EmailTopics.DraftOrderPaymentLink)]
    [InlineData(Constants.EmailTopics.CustomerPasswordReset)]
    [InlineData(Constants.EmailTopics.CustomerMarketingConfirmation)]
    public async Task S10_03_SensitiveTopics_EncryptAtRest_MaskWhilePending_AndRedactAfterDeliveryAndDelete(string topic)
    {
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var configService = _fixture.GetService<IEmailConfigurationService>();
        var tokenResolver = _fixture.GetService<IEmailTokenResolver>();
        var attachmentResolver = _fixture.GetService<IEmailAttachmentResolver>();
        var attachmentStorage = _fixture.GetService<IEmailAttachmentStorageService>();
        var sampleFactory = _fixture.GetService<ISampleNotificationFactory>();
        var dataProtectionProvider = new EphemeralDataProtectionProvider();

        const string secretToken = "GC-SUPER-SECRET-9999-LIVE";
        var rendererMock = new Mock<IEmailTemplateRenderer>();
        rendererMock
            .Setup(x => x.RenderAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync($"<html>Your secret code: {secretToken}</html>");

        EmailMessage? sentMessage = null;
        var senderMock = new Mock<IEmailSender>();
        senderMock.Setup(x => x.CanSendRequiredEmail()).Returns(true);
        senderMock
            .Setup(x => x.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), true, null))
            .Callback<EmailMessage, string, bool, TimeSpan?>((msg, _, _, _) => sentMessage = msg)
            .Returns(Task.CompletedTask);

        var emailService = new EmailService(
            scopeProvider,
            configService,
            tokenResolver,
            attachmentResolver,
            attachmentStorage,
            rendererMock.Object,
            senderMock.Object,
            sampleFactory,
            Options.Create(new EmailSettings { DefaultFromAddress = "noreply@store.com", MaxRetries = 3 }),
            Options.Create(new MerchelloSettings { Store = new StoreSettings { Name = "Store", Email = "store@example.com" } }),
            NullLogger<EmailService>.Instance,
            dataProtectionProvider: dataProtectionProvider);

        var createdConfig = await configService.CreateAsync(new CreateEmailConfigurationParameters
        {
            Name = $"Config-{topic}",
            Topic = topic,
            TemplatePath = "OrderConfirmation.cshtml",
            ToExpression = "customer@example.com",
            SubjectExpression = "Sensitive delivery",
            Enabled = true
        });
        createdConfig.Success.ShouldBeTrue();
        var config = createdConfig.ResultObject!;

        // Queue first delivery: encrypted at rest, masked via backoffice detail API while Pending, decrypted for SMTP, redacted after Succeeded
        var delivery1 = await emailService.QueueDeliveryAsync(config, new SimpleB27Notification());
        delivery1.Status.ShouldBe(OutboundDeliveryStatus.Pending);

        _fixture.DbContext.ChangeTracker.Clear();
        var rawPending = await _fixture.DbContext.OutboundDeliveries.AsNoTracking().FirstAsync(d => d.Id == delivery1.Id);
        (rawPending.EmailBody ?? string.Empty).ShouldNotContain(secretToken);

        var detailWhilePending = await emailService.GetDeliveryDetailAsync(delivery1.Id);
        detailWhilePending.ShouldNotBeNull();
        detailWhilePending!.IsBodyRedacted.ShouldBeTrue();
        detailWhilePending.EmailBody.ShouldBe(EmailService.RedactedBodyPlaceholder);

        var sent = await emailService.DeliverAsync(delivery1.Id);
        sent.ShouldBeTrue();
        sentMessage.ShouldNotBeNull();
        (sentMessage!.Body ?? string.Empty).ShouldContain(secretToken);

        _fixture.DbContext.ChangeTracker.Clear();
        var afterSend = await _fixture.DbContext.OutboundDeliveries.AsNoTracking().FirstAsync(d => d.Id == delivery1.Id);
        afterSend.Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
        afterSend.EmailBody.ShouldBe(EmailService.RedactedBodyPlaceholder);

        // Queue second delivery and delete configuration before send: abandoned row must have EmailBody redacted
        var delivery2 = await emailService.QueueDeliveryAsync(config, new SimpleB27Notification());
        var deleted = await configService.DeleteAsync(config.Id);
        deleted.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var abandoned = await _fixture.DbContext.OutboundDeliveries.AsNoTracking().FirstAsync(d => d.Id == delivery2.Id);
        abandoned.Status.ShouldBe(OutboundDeliveryStatus.Abandoned);
        abandoned.EmailBody.ShouldBe(EmailService.RedactedBodyPlaceholder);
    }

    #endregion

    #region S10-13: From Header Injection & Unresolved Token Validation

    [Theory]
    [InlineData("sender@store.com\r\nBcc: attacker@evil.com")]
    [InlineData("sender@store.com\nCc: attacker@evil.com")]
    [InlineData("{{missing.fromAddress}}")]
    [InlineData("a@store.com, b@store.com")]
    [InlineData("not-an-email")]
    public async Task S10_13_QueueDelivery_RejectsMalformedOrInjectedFromExpression(string badFrom)
    {
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var configServiceMock = new Mock<IEmailConfigurationService>();
        var tokenResolver = _fixture.GetService<IEmailTokenResolver>();
        var attachmentResolver = _fixture.GetService<IEmailAttachmentResolver>();
        var attachmentStorage = _fixture.GetService<IEmailAttachmentStorageService>();
        var sampleFactory = _fixture.GetService<ISampleNotificationFactory>();
        var rendererMock = new Mock<IEmailTemplateRenderer>();
        var senderMock = new Mock<IEmailSender>();
        senderMock.Setup(x => x.CanSendRequiredEmail()).Returns(true);

        var emailService = new EmailService(
            scopeProvider,
            configServiceMock.Object,
            tokenResolver,
            attachmentResolver,
            attachmentStorage,
            rendererMock.Object,
            senderMock.Object,
            sampleFactory,
            Options.Create(new EmailSettings { DefaultFromAddress = "noreply@store.com" }),
            Options.Create(new MerchelloSettings { Store = new StoreSettings { Name = "Store", Email = "store@example.com" } }),
            NullLogger<EmailService>.Instance);

        var config = new EmailConfiguration
        {
            Id = Guid.NewGuid(),
            Name = "Bad From",
            Topic = Constants.EmailTopics.OrderCreated,
            TemplatePath = "OrderConfirmation.cshtml",
            ToExpression = "customer@example.com",
            FromExpression = badFrom,
            SubjectExpression = "Test",
            Enabled = true
        };

        var delivery = await emailService.QueueDeliveryAsync(config, new SimpleB27Notification());

        delivery.Status.ShouldBe(OutboundDeliveryStatus.Failed);
        delivery.ErrorMessage.ShouldNotBeNullOrWhiteSpace();
        delivery.ErrorMessage!.ShouldContain("From");
        rendererMock.Verify(x => x.RenderAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    #endregion

    #region S10-15: RFC 8058 List-Unsubscribe Headers

    [Fact]
    public async Task S10_15_AbandonedCheckoutEmail_EmitsRfc8058ListUnsubscribeHeadersInMimeMessage()
    {
        var pickupDir = Path.Combine(Path.GetTempPath(), $"merchello-b27-eml-{Guid.NewGuid():N}");
        Directory.CreateDirectory(pickupDir);

        try
        {
            var globalSettings = new GlobalSettings
            {
                Smtp = new SmtpSettings
                {
                    From = "noreply@store.com",
                    DeliveryMethod = SmtpDeliveryMethod.SpecifiedPickupDirectory,
                    PickupDirectoryLocation = pickupDir
                }
            };

            var globalMonitor = new Mock<IOptionsMonitor<GlobalSettings>>();
            globalMonitor.Setup(x => x.CurrentValue).Returns(globalSettings);

            var innerClient = new BasicSmtpEmailSenderClient(globalMonitor.Object);
            var eventAggregator = new Mock<IEventAggregator>();
            var realUmbracoEmailSender = new EmailSender(
                NullLogger<EmailSender>.Instance,
                globalMonitor.Object,
                eventAggregator.Object,
                innerClient,
                null,
                null);
            var headerAwareEmailSender = new MerchelloHeaderAwareEmailSender(
                realUmbracoEmailSender,
                globalMonitor.Object,
                NullLogger<MerchelloHeaderAwareEmailSender>.Instance);

            var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
            var configServiceMock = new Mock<IEmailConfigurationService>();
            var tokenResolver = _fixture.GetService<IEmailTokenResolver>();
            var attachmentResolver = _fixture.GetService<IEmailAttachmentResolver>();
            var attachmentStorage = _fixture.GetService<IEmailAttachmentStorageService>();
            var sampleFactory = _fixture.GetService<ISampleNotificationFactory>();
            var rendererMock = new Mock<IEmailTemplateRenderer>();
            rendererMock
                .Setup(x => x.RenderAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync("<html>Come back to your cart!</html>");

            var emailService = new EmailService(
                scopeProvider,
                configServiceMock.Object,
                tokenResolver,
                attachmentResolver,
                attachmentStorage,
                rendererMock.Object,
                headerAwareEmailSender,
                sampleFactory,
                Options.Create(new EmailSettings { DefaultFromAddress = "noreply@store.com", MaxRetries = 3 }),
                Options.Create(new MerchelloSettings { Store = new StoreSettings { Name = "Store", Email = "store@example.com" } }),
                NullLogger<EmailService>.Instance);

            var unsubscribeUrl = "https://shop.example.com/checkout/unsubscribe?token=signed-abc-123";
            var notification = new CheckoutAbandonedFirstNotification
            {
                AbandonedCheckoutId = Guid.NewGuid(),
                CustomerEmail = "buyer@example.com",
                UnsubscribeLink = unsubscribeUrl
            };

            var config = new EmailConfiguration
            {
                Id = Guid.NewGuid(),
                Name = "Abandoned First",
                Topic = Constants.EmailTopics.CheckoutAbandonedFirst,
                TemplatePath = "AbandonedCartFirst.cshtml",
                ToExpression = "buyer@example.com",
                SubjectExpression = "You left something behind",
                Enabled = true
            };

            var delivery = await emailService.QueueDeliveryAsync(config, notification);
            delivery.Status.ShouldBe(OutboundDeliveryStatus.Pending);

            var delivered = await emailService.DeliverAsync(delivery.Id);
            delivered.ShouldBeTrue();

            var emlFiles = Directory.GetFiles(pickupDir, "*.eml");
            emlFiles.Length.ShouldBe(1);
            var parsedMime = await MimeKit.MimeMessage.LoadAsync(emlFiles[0]);
            parsedMime.Headers["List-Unsubscribe"].ShouldBe($"<{unsubscribeUrl}>");
            parsedMime.Headers["List-Unsubscribe-Post"].ShouldBe("List-Unsubscribe=One-Click");
        }
        finally
        {
            if (Directory.Exists(pickupDir))
            {
                Directory.Delete(pickupDir, recursive: true);
            }
        }
    }

    #endregion

    #region S10-16: Inline SMTP Timeout, Stale Sending MaxRetries Cap, and CSV Whitespace Formula Escape

    [Fact]
    public async Task S10_16_TryDeliverInlineAsync_ReturnsWithinTimeoutWhenSmtpHangs()
    {
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var configServiceMock = new Mock<IEmailConfigurationService>();
        var tokenResolver = _fixture.GetService<IEmailTokenResolver>();
        var attachmentResolver = _fixture.GetService<IEmailAttachmentResolver>();
        var attachmentStorage = _fixture.GetService<IEmailAttachmentStorageService>();
        var sampleFactory = _fixture.GetService<ISampleNotificationFactory>();
        var rendererMock = new Mock<IEmailTemplateRenderer>();

        var hangTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var senderMock = new Mock<IEmailSender>();
        senderMock.Setup(x => x.CanSendRequiredEmail()).Returns(true);
        senderMock
            .Setup(x => x.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), true, null))
            .Returns(hangTcs.Task);

        var emailService = new EmailService(
            scopeProvider,
            configServiceMock.Object,
            tokenResolver,
            attachmentResolver,
            attachmentStorage,
            rendererMock.Object,
            senderMock.Object,
            sampleFactory,
            Options.Create(new EmailSettings { DefaultFromAddress = "noreply@store.com", MaxRetries = 3 }),
            Options.Create(new MerchelloSettings { Store = new StoreSettings { Name = "Store", Email = "store@example.com" } }),
            NullLogger<EmailService>.Instance)
        {
            InlineDeliveryTimeout = TimeSpan.FromMilliseconds(150)
        };

        var delivery = new OutboundDelivery
        {
            Id = Guid.NewGuid(),
            DeliveryType = OutboundDeliveryType.Email,
            ConfigurationId = Guid.NewGuid(),
            Topic = Constants.EmailTopics.OrderCreated,
            Status = OutboundDeliveryStatus.Pending,
            EmailRecipients = "customer@example.com",
            EmailFrom = "noreply@store.com",
            EmailSubject = "Slow SMTP test",
            EmailBody = "<p>Hello</p>",
            DateCreated = DateTime.UtcNow
        };
        _fixture.DbContext.OutboundDeliveries.Add(delivery);
        await _fixture.DbContext.SaveChangesAsync();

        var sw = Stopwatch.StartNew();
        var deliveredInline = await emailService.TryDeliverInlineAsync(delivery.Id);
        sw.Stop();

        deliveredInline.ShouldBeFalse();
        sw.ElapsedMilliseconds.ShouldBeLessThan(2000);

        // Release hung task cleanly so background worker finalizes before test teardown
        hangTcs.TrySetResult();
        await Task.Delay(100);
    }

    [Fact]
    public async Task S10_16_ProcessPendingRetries_PermanentlyFailsExhaustedStaleSendingDeliveries()
    {
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var configServiceMock = new Mock<IEmailConfigurationService>();
        var tokenResolver = _fixture.GetService<IEmailTokenResolver>();
        var attachmentResolver = _fixture.GetService<IEmailAttachmentResolver>();
        var attachmentStorageMock = new Mock<IEmailAttachmentStorageService>();
        var sampleFactory = _fixture.GetService<ISampleNotificationFactory>();
        var rendererMock = new Mock<IEmailTemplateRenderer>();
        var senderMock = new Mock<IEmailSender>();
        senderMock.Setup(x => x.CanSendRequiredEmail()).Returns(true);

        var emailService = new EmailService(
            scopeProvider,
            configServiceMock.Object,
            tokenResolver,
            attachmentResolver,
            attachmentStorageMock.Object,
            rendererMock.Object,
            senderMock.Object,
            sampleFactory,
            Options.Create(new EmailSettings { DefaultFromAddress = "noreply@store.com", MaxRetries = 3 }),
            Options.Create(new MerchelloSettings { Store = new StoreSettings { Name = "Store", Email = "store@example.com" } }),
            NullLogger<EmailService>.Instance);

        var configId = Guid.NewGuid();
        var exhaustedDelivery = new OutboundDelivery
        {
            Id = Guid.NewGuid(),
            DeliveryType = OutboundDeliveryType.Email,
            ConfigurationId = configId,
            Topic = Constants.EmailTopics.GiftCardDelivered,
            Status = OutboundDeliveryStatus.Sending,
            AttemptNumber = 3, // already reached MaxRetries
            DateSent = DateTime.UtcNow.AddMinutes(-20),
            DateCreated = DateTime.UtcNow.AddMinutes(-30),
            EmailRecipients = "customer@example.com",
            EmailFrom = "noreply@store.com",
            EmailSubject = "Gift Card",
            EmailBody = "<p>GC-EXHAUSTED-SECRET</p>"
        };
        _fixture.DbContext.OutboundDeliveries.Add(exhaustedDelivery);
        await _fixture.DbContext.SaveChangesAsync();

        await emailService.ProcessPendingRetriesAsync();

        _fixture.DbContext.ChangeTracker.Clear();
        var updated = await _fixture.DbContext.OutboundDeliveries.AsNoTracking().FirstAsync(d => d.Id == exhaustedDelivery.Id);
        updated.Status.ShouldBe(OutboundDeliveryStatus.Failed);
        updated.DateCompleted.ShouldNotBeNull();
        updated.EmailBody.ShouldBe(EmailService.RedactedBodyPlaceholder);
        senderMock.Verify(x => x.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<TimeSpan?>()), Times.Never);
        attachmentStorageMock.Verify(x => x.DeleteDeliveryAttachments(exhaustedDelivery.Id), Times.Once);
        configServiceMock.Verify(x => x.IncrementFailedCountAsync(configId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(" =1+1")]
    [InlineData("   +cmd|' /C calc'!A0")]
    [InlineData("  -2+3")]
    [InlineData(" @SUM(1+1)")]
    [InlineData("\t=HYPERLINK(\"http://evil\")")]
    public void S10_16_CsvAttachmentHelper_NeutralizesLeadingWhitespaceFormulas(string payload)
    {
        var csvBytes = CsvAttachmentHelper.GenerateCsv(["Cell"], [[payload]]);
        var csvText = Encoding.UTF8.GetString(csvBytes).TrimStart('\uFEFF');
        var dataLine = csvText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)[1];

        // Leading apostrophe must precede payload (quoted or unquoted)
        var unquoted = dataLine.StartsWith('"') && dataLine.EndsWith('"')
            ? dataLine[1..^1].Replace("\"\"", "\"")
            : dataLine;
        unquoted.ShouldStartWith("'");
    }

    #endregion

    #region S10-11: Multi-Store Abandoned Checkout Conversion & Handler Scoping

    [Fact]
    public async Task S10_11_AbandonedCheckoutConversionAndNotificationHandlers_ResolveStoreBFromDifferentAmbientScope()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var abandonedService = _fixture.GetService<IAbandonedCheckoutService>();
        var invoiceService = _fixture.GetService<IInvoiceService>();

        var storeAResult = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-a-b27",
            DisplayName = "Store A B27"
        });
        var storeBResult = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-b-b27",
            DisplayName = "Store B B27"
        });
        storeAResult.Success.ShouldBeTrue();
        storeBResult.Success.ShouldBeTrue();
        var storeA = storeAResult.ResultObject!;
        var storeB = storeBResult.ResultObject!;

        // Create an abandoned checkout belonging to Store B (with backing Basket and Customer for FK integrity)
        var basket = new Basket { Id = Guid.NewGuid(), StoreId = storeB.Id, Currency = "USD", CurrencySymbol = "$" };
        var customer = new Core.Customers.Models.Customer
        {
            Id = Guid.NewGuid(),
            Email = "storeb-buyer@example.com",
            FirstName = "StoreB",
            LastName = "Buyer"
        };
        _fixture.DbContext.Baskets.Add(basket);
        _fixture.DbContext.Customers.Add(customer);
        await _fixture.DbContext.SaveChangesAsync();

        var basketId = basket.Id;
        var customerId = customer.Id;
        var abandoned = new AbandonedCheckout
        {
            Id = Guid.NewGuid(),
            StoreId = storeB.Id,
            BasketId = basketId,
            CustomerId = customerId,
            Email = "storeb-buyer@example.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateCreated = DateTime.UtcNow.AddHours(-3),
            LastActivityUtc = DateTime.UtcNow.AddHours(-2),
            DateAbandoned = DateTime.UtcNow.AddHours(-2),
            BasketTotal = 75m,
            CurrencyCode = "USD",
            CurrencySymbol = "$"
        };
        _fixture.DbContext.AbandonedCheckouts.Add(abandoned);
        await _fixture.DbContext.SaveChangesAsync();

        // 1. Verify AbandonedCheckoutConversionHandler converts Store B checkout even when ambient scope is Store A
        var conversionHandler = new AbandonedCheckoutConversionHandler(
            abandonedService,
            invoiceService,
            NullLogger<AbandonedCheckoutConversionHandler>.Instance,
            storeContext,
            multiStoreService);

        var invoice = new Invoice
        {
            Id = Guid.NewGuid(),
            StoreId = storeB.Id,
            BasketId = basketId,
            CustomerId = customerId,
            PurchaseOrder = "PO-STORE-B",
            Total = 75m,
            BillingAddress = new Address { Email = "storeb-buyer@example.com" }
        };

        using (storeContext.BeginScope(storeA.Id, storeA.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            await conversionHandler.HandleAsync(new InvoiceSavedNotification(invoice), CancellationToken.None);
        }

        _fixture.DbContext.ChangeTracker.Clear();
        var converted = await _fixture.DbContext.AbandonedCheckouts.AsNoTracking().FirstAsync(a => a.Id == abandoned.Id);
        converted.Status.ShouldBe(AbandonedCheckoutStatus.Converted);
        converted.RecoveredInvoiceId.ShouldBe(invoice.Id);

        // 2. Verify EmailNotificationHandler and WebhookNotificationHandler resolve Store B via TryGetStoreIdAsync when ambient scope is Store A
        Guid? emailObservedStoreId = null;
        var emailConfigServiceMock = new Mock<IEmailConfigurationService>();
        emailConfigServiceMock
            .Setup(x => x.GetEnabledByTopicAsync(Constants.EmailTopics.CheckoutAbandonedFirst, It.IsAny<CancellationToken>()))
            .Callback(() => emailObservedStoreId = storeContext.CurrentStoreId)
            .ReturnsAsync([]);

        var emailHandler = new EmailNotificationHandler(
            emailConfigServiceMock.Object,
            Mock.Of<IEmailService>(),
            Options.Create(new EmailSettings()),
            NullLogger<EmailNotificationHandler>.Instance,
            storeContext: storeContext,
            multiStoreService: multiStoreService,
            abandonedCheckoutService: abandonedService);

        Guid? webhookObservedStoreId = null;
        var webhookServiceMock = new Mock<IWebhookService>();
        webhookServiceMock
            .Setup(x => x.QueueDeliveryAsync(
                Constants.WebhookTopics.CheckoutAbandoned,
                It.IsAny<object>(),
                abandoned.Id,
                "AbandonedCheckout",
                It.IsAny<CancellationToken>()))
            .Callback(() => webhookObservedStoreId = storeContext.CurrentStoreId)
            .ReturnsAsync(Guid.Empty);

        var webhookHandler = new WebhookNotificationHandler(
            webhookServiceMock.Object,
            Options.Create(new Core.Webhooks.Models.WebhookSettings()),
            NullLogger<WebhookNotificationHandler>.Instance,
            storeContext: storeContext,
            multiStoreService: multiStoreService,
            abandonedCheckoutService: abandonedService);

        using (storeContext.BeginScope(storeA.Id, storeA.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            await emailHandler.HandleAsync(
                new CheckoutAbandonedFirstNotification { AbandonedCheckoutId = abandoned.Id },
                CancellationToken.None);
            await webhookHandler.HandleAsync(
                new CheckoutAbandonedNotification(abandoned.Id, basketId, "storeb-buyer@example.com", null, 75m, "USD", "$", null),
                CancellationToken.None);
        }

        emailObservedStoreId.ShouldBe(storeB.Id);
        webhookObservedStoreId.ShouldBe(storeB.Id);
    }

    #endregion

    #region S04-06: GET Recovery Link Must Never Mutate DB or Rotate Tokens

    [Fact]
    public async Task S04_06_GetEndpoints_NeverGenerateOrRotateExpiredOrMissingRecoveryTokens()
    {
        var abandonedService = _fixture.GetService<IAbandonedCheckoutService>();
        var notificationPublisher = _fixture.GetService<IMerchelloNotificationPublisher>();
        var currencyService = _fixture.GetService<ICurrencyService>();

        var basket1 = new Basket { Id = Guid.NewGuid(), Currency = "USD", CurrencySymbol = "$" };
        var basket2 = new Basket { Id = Guid.NewGuid(), Currency = "USD", CurrencySymbol = "$" };
        _fixture.DbContext.Baskets.AddRange(basket1, basket2);

        var missingTokenCheckout = new AbandonedCheckout
        {
            Id = Guid.NewGuid(),
            BasketId = basket1.Id,
            Email = "no-token@example.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateCreated = DateTime.UtcNow.AddHours(-4),
            LastActivityUtc = DateTime.UtcNow.AddHours(-3),
            DateAbandoned = DateTime.UtcNow.AddHours(-3),
            RecoveryToken = null,
            RecoveryTokenExpiresUtc = null,
            BasketTotal = 42m,
            CurrencyCode = "USD",
            CurrencySymbol = "$"
        };

        var expiredTokenCheckout = new AbandonedCheckout
        {
            Id = Guid.NewGuid(),
            BasketId = basket2.Id,
            Email = "expired-token@example.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateCreated = DateTime.UtcNow.AddDays(-10),
            LastActivityUtc = DateTime.UtcNow.AddDays(-9),
            DateAbandoned = DateTime.UtcNow.AddDays(-9),
            RecoveryToken = "expired-original-token",
            RecoveryTokenExpiresUtc = DateTime.UtcNow.AddDays(-1),
            BasketTotal = 42m,
            CurrencyCode = "USD",
            CurrencySymbol = "$"
        };

        _fixture.DbContext.AbandonedCheckouts.AddRange(missingTokenCheckout, expiredTokenCheckout);
        await _fixture.DbContext.SaveChangesAsync();

        var controller = new AbandonedCheckoutApiController(
            abandonedService,
            notificationPublisher,
            currencyService);

        // GET detail on missing token: returns 200 with null RecoveryLink and leaves DB token null
        var detailMissing = await controller.GetAbandonedCheckout(missingTokenCheckout.Id, CancellationToken.None);
        var okMissing = detailMissing.ShouldBeOfType<OkObjectResult>();
        var missingDto = okMissing.Value.ShouldBeOfType<AbandonedCheckoutDetailDto>();
        missingDto.RecoveryLink.ShouldBeNull();

        // GET /recovery-link on missing token: returns 404 without minting a token
        var linkMissing = await controller.GetRecoveryLink(missingTokenCheckout.Id, CancellationToken.None);
        linkMissing.ShouldBeOfType<NotFoundObjectResult>();

        // GET /recovery-link on expired token: returns 404 without rotating the expired token
        var linkExpired = await controller.GetRecoveryLink(expiredTokenCheckout.Id, CancellationToken.None);
        linkExpired.ShouldBeOfType<NotFoundObjectResult>();

        _fixture.DbContext.ChangeTracker.Clear();
        var reloadedMissing = await _fixture.DbContext.AbandonedCheckouts.AsNoTracking().FirstAsync(a => a.Id == missingTokenCheckout.Id);
        reloadedMissing.RecoveryToken.ShouldBeNull();
        reloadedMissing.RecoveryTokenExpiresUtc.ShouldBeNull();

        var reloadedExpired = await _fixture.DbContext.AbandonedCheckouts.AsNoTracking().FirstAsync(a => a.Id == expiredTokenCheckout.Id);
        reloadedExpired.RecoveryToken.ShouldBe("expired-original-token");
    }

    #endregion

    #region S10-17: Webhook FilterExpression Validation & Runtime Evaluation

    [Fact]
    public async Task S10_17_WebhookFilterExpression_ValidatesOnWrite_AndFiltersDeliveriesAtRuntime()
    {
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var topicRegistry = _fixture.GetService<IWebhookTopicRegistry>();
        var dispatcherMock = new Mock<IWebhookDispatcher>();
        dispatcherMock
            .Setup(x => x.SendAsync(It.IsAny<OutboundDelivery>(), It.IsAny<WebhookSubscription>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OutboundDeliveryResult { Success = true, StatusCode = 200, DurationMs = 10 });

        var webhookService = new WebhookService(
            scopeProvider,
            topicRegistry,
            dispatcherMock.Object,
            Options.Create(new Core.Webhooks.Models.WebhookSettings()),
            NullLogger<WebhookService>.Instance);

        // Invalid syntax must be rejected on create
        var invalidCreate = await webhookService.CreateSubscriptionAsync(new CreateWebhookSubscriptionParameters
        {
            Name = "Invalid Filter",
            Topic = Constants.WebhookTopics.OrderCreated,
            TargetUrl = "https://hooks.example.com/orders",
            FilterExpression = "currencyCode LIKE '%GBP%'"
        });
        invalidCreate.Success.ShouldBeFalse();

        // Create two subscriptions with different filters
        var gbpSub = await webhookService.CreateSubscriptionAsync(new CreateWebhookSubscriptionParameters
        {
            Name = "High Value GBP Orders",
            Topic = Constants.WebhookTopics.OrderCreated,
            TargetUrl = "https://hooks.example.com/gbp",
            FilterExpression = "$.data.currencyCode == 'GBP' && total >= 100"
        });
        gbpSub.Success.ShouldBeTrue();

        var usdSub = await webhookService.CreateSubscriptionAsync(new CreateWebhookSubscriptionParameters
        {
            Name = "USD Orders",
            Topic = Constants.WebhookTopics.OrderCreated,
            TargetUrl = "https://hooks.example.com/usd",
            FilterExpression = "currencyCode == 'USD'"
        });
        usdSub.Success.ShouldBeTrue();

        // Invalid syntax must also be rejected on update
        var invalidUpdate = await webhookService.UpdateSubscriptionAsync(new UpdateWebhookSubscriptionParameters
        {
            Id = gbpSub.ResultObject!.Id,
            FilterExpression = "total >= 'not-a-number'"
        });
        invalidUpdate.Success.ShouldBeFalse();

        // Dispatch GBP order >= 100 -> only gbpSub matches
        var firstDeliveryId = await webhookService.QueueDeliveryAsync(
            Constants.WebhookTopics.OrderCreated,
            new { currencyCode = "GBP", total = 150.00m });
        firstDeliveryId.ShouldNotBe(Guid.Empty);

        // Dispatch GBP order < 100 -> neither matches
        var skippedDeliveryId = await webhookService.QueueDeliveryAsync(
            Constants.WebhookTopics.OrderCreated,
            new { currencyCode = "GBP", total = 40.00m });
        skippedDeliveryId.ShouldBe(Guid.Empty);

        _fixture.DbContext.ChangeTracker.Clear();
        var deliveries = await _fixture.DbContext.OutboundDeliveries
            .AsNoTracking()
            .Where(d => d.DeliveryType == OutboundDeliveryType.Webhook)
            .ToListAsync();

        deliveries.Count.ShouldBe(1);
        deliveries[0].ConfigurationId.ShouldBe(gbpSub.ResultObject.Id);

        var usdSubReloaded = await _fixture.DbContext.WebhookSubscriptions.AsNoTracking().FirstAsync(s => s.Id == usdSub.ResultObject!.Id);
        usdSubReloaded.LastTriggeredUtc.ShouldBeNull();
    }

    #endregion

    private sealed class SimpleB27Notification : MerchelloNotification
    {
    }
}
