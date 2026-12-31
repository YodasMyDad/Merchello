using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Email.Attachments;
using Merchello.Core.Email;
using Merchello.Core.Email.Interfaces;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Email.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Mail;
using Umbraco.Cms.Core.Models.Email;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Email.Services;

/// <summary>
/// Integration tests for EmailService using the shared ServiceTestFixture
/// with a real SQLite database and Moq for email-specific dependencies.
/// </summary>
[Collection("Integration Tests")]
public class EmailServiceTests
{
    private readonly ServiceTestFixture _fixture;
    private readonly Mock<IEmailConfigurationService> _configServiceMock;
    private readonly Mock<IEmailTokenResolver> _tokenResolverMock;
    private readonly Mock<IEmailAttachmentResolver> _attachmentResolverMock;
    private readonly Mock<IEmailAttachmentStorageService> _attachmentStorageServiceMock;
    private readonly Mock<IEmailTemplateRenderer> _templateRendererMock;
    private readonly Mock<IEmailSender> _emailSenderMock;
    private readonly Mock<ISampleNotificationFactory> _sampleNotificationFactoryMock;
    private readonly EmailService _service;

    public EmailServiceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();

        _configServiceMock = new Mock<IEmailConfigurationService>();
        _tokenResolverMock = new Mock<IEmailTokenResolver>();
        _attachmentResolverMock = new Mock<IEmailAttachmentResolver>();
        _attachmentStorageServiceMock = new Mock<IEmailAttachmentStorageService>();
        _templateRendererMock = new Mock<IEmailTemplateRenderer>();
        _emailSenderMock = new Mock<IEmailSender>();
        _emailSenderMock.Setup(x => x.CanSendRequiredEmail()).Returns(true);
        _sampleNotificationFactoryMock = new Mock<ISampleNotificationFactory>();

        // Default token resolver behavior (resolves {{customer.email}} to a valid address by default)
        _tokenResolverMock
            .Setup(x => x.ResolveTokens<TestOrderNotification>(It.IsAny<string>(), It.IsAny<EmailModel<TestOrderNotification>>()))
            .Returns((string template, EmailModel<TestOrderNotification> _) =>
                template.Replace("{{customer.email}}", "customer@test.com"));

        // Default template renderer behavior
        _templateRendererMock
            .Setup(x => x.RenderAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<html>Body</html>");

        var emailSettings = Options.Create(new EmailSettings
        {
            DefaultFromAddress = "noreply@store.com",
            MaxRetries = 3,
            RetryDelaysSeconds = [60, 300, 900]
        });

        var merchelloSettings = Options.Create(new MerchelloSettings
        {
            Store = new StoreSettings
            {
                Name = "Test Store",
                Email = "store@example.com"
            }
        });

        _service = new EmailService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _configServiceMock.Object,
            _tokenResolverMock.Object,
            _attachmentResolverMock.Object,
            _attachmentStorageServiceMock.Object,
            _templateRendererMock.Object,
            _emailSenderMock.Object,
            _sampleNotificationFactoryMock.Object,
            emailSettings,
            merchelloSettings,
            NullLogger<EmailService>.Instance);
    }

    #region QueueDeliveryAsync

    [Fact]
    public async Task QueueDelivery_CreatesPendingDelivery()
    {
        _tokenResolverMock
            .Setup(x => x.ResolveTokens<TestOrderNotification>("{{customer.email}}", It.IsAny<EmailModel<TestOrderNotification>>()))
            .Returns("customer@test.com");
        _tokenResolverMock
            .Setup(x => x.ResolveTokens<TestOrderNotification>("Order Confirmation", It.IsAny<EmailModel<TestOrderNotification>>()))
            .Returns("Order Confirmation");

        var config = CreateEmailConfig();
        var notification = new TestOrderNotification { OrderNumber = "ORD-001" };

        var delivery = await _service.QueueDeliveryAsync(config, notification);

        delivery.ShouldNotBeNull();
        delivery.Status.ShouldBe(OutboundDeliveryStatus.Pending);
        delivery.EmailSubject.ShouldBe("Order Confirmation");
        delivery.EmailBody.ShouldBe("<html>Body</html>");
        delivery.DeliveryType.ShouldBe(OutboundDeliveryType.Email);

        // Verify persisted to DB
        _fixture.DbContext.ChangeTracker.Clear();
        var saved = await _fixture.DbContext.OutboundDeliveries.FirstOrDefaultAsync(d => d.Id == delivery.Id);
        saved.ShouldNotBeNull();
    }

    [Fact]
    public async Task QueueDelivery_TemplateRenderError_CreatesFailedDelivery()
    {
        _templateRendererMock
            .Setup(x => x.RenderAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("Template not found"));

        var config = CreateEmailConfig();
        var notification = new TestOrderNotification { OrderNumber = "ORD-001" };

        var delivery = await _service.QueueDeliveryAsync(config, notification);

        delivery.Status.ShouldBe(OutboundDeliveryStatus.Failed);
        delivery.ErrorMessage.ShouldNotBeNull();
        delivery.ErrorMessage.ShouldContain("Template render failed");
    }

    [Fact]
    public async Task QueueDelivery_UsesDefaultFromAddress_WhenNotConfigured()
    {
        var config = CreateEmailConfig();
        config.FromExpression = null; // No from expression

        var notification = new TestOrderNotification { OrderNumber = "ORD-001" };

        var delivery = await _service.QueueDeliveryAsync(config, notification);

        delivery.EmailFrom.ShouldBe("noreply@store.com");
    }

    [Fact]
    public async Task QueueDelivery_UnresolvedTokenInRecipient_FailsAndIncrementsFailedCount()
    {
        var config = CreateEmailConfig();
        config.ToExpression = "{{missing.email}}";
        var notification = new TestOrderNotification { OrderNumber = "ORD-001" };

        var delivery = await _service.QueueDeliveryAsync(config, notification);

        delivery.Status.ShouldBe(OutboundDeliveryStatus.Failed);
        delivery.ErrorMessage.ShouldNotBeNull();
        delivery.ErrorMessage.ShouldContain("Invalid recipient email");
        _configServiceMock.Verify(
            x => x.IncrementFailedCountAsync(config.Id, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task QueueDelivery_ReplyToResolvedAndStoredInExtendedData()
    {
        var config = CreateEmailConfig();
        config.ReplyToExpression = "support@store.com";
        var notification = new TestOrderNotification { OrderNumber = "ORD-001" };

        var delivery = await _service.QueueDeliveryAsync(config, notification);

        delivery.Status.ShouldBe(OutboundDeliveryStatus.Pending);
        delivery.ExtendedData.ShouldContainKey("replyTo");
        delivery.ExtendedData["replyTo"].ShouldNotBeNull().ToString().ShouldBe("support@store.com");
    }

    [Fact]
    public async Task Deliver_SensitiveTopic_RedactsStoredEmailBodyAfterSend()
    {
        var delivery = CreatePendingDelivery();
        delivery.Topic = Constants.EmailTopics.CustomerPasswordReset;
        delivery.EmailBody = "<html>Reset link: https://store.com/reset?token=super-secret</html>";
        _fixture.DbContext.OutboundDeliveries.Add(delivery);
        await _fixture.DbContext.SaveChangesAsync();

        _emailSenderMock
            .Setup(x => x.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), true, null))
            .Returns(Task.CompletedTask);

        var sent = await _service.DeliverAsync(delivery.Id);

        sent.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
        var updated = await _fixture.DbContext.OutboundDeliveries.FirstAsync(d => d.Id == delivery.Id);
        updated.Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
        (updated.EmailBody ?? string.Empty).ShouldNotContain("super-secret");

        // Retrying a redacted delivery must be blocked cleanly
        var retryResult = await _service.RetryDeliveryAsync(delivery.Id);
        retryResult.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task PreviewDraft_ResolvesTokensAndReplyTo()
    {
        var notification = CreateInvoiceSavedNotification("PO-DRAFT-7");
        _sampleNotificationFactoryMock
            .Setup(x => x.CreateSampleNotification(Constants.EmailTopics.InvoiceCreated))
            .Returns(notification);
        SetupInvoiceTokenResolver();

        var preview = await _service.PreviewDraftAsync(new PreviewEmailDraftParameters
        {
            Topic = Constants.EmailTopics.InvoiceCreated,
            TemplatePath = "OrderConfirmation.cshtml",
            ToExpression = "{{invoice.billingAddress.email}}",
            ReplyToExpression = "help@store.com",
            SubjectExpression = "Draft {{invoice.purchaseOrder}}"
        });

        preview.Success.ShouldBeTrue();
        preview.To.ShouldBe("customer@test.com");
        preview.ReplyTo.ShouldBe("help@store.com");
        preview.Subject.ShouldBe("Draft PO-DRAFT-7");
    }

    [Fact]
    public async Task GetDeliveries_GetDetail_AndRetryDelivery_WorkEndToEnd()
    {
        var configId = Guid.NewGuid();
        _fixture.DbContext.EmailConfigurations.Add(new EmailConfiguration
        {
            Id = configId,
            Name = "Order Confirmation",
            Topic = Constants.EmailTopics.OrderCreated,
            TemplatePath = "OrderConfirmation.cshtml",
            ToExpression = "customer@test.com",
            SubjectExpression = "Confirmed",
            Enabled = true
        });
        var failedDelivery = CreatePendingDelivery();
        failedDelivery.ConfigurationId = configId;
        failedDelivery.Status = OutboundDeliveryStatus.Failed;
        failedDelivery.ErrorMessage = "SMTP 550";
        failedDelivery.AttemptNumber = 3;
        _fixture.DbContext.OutboundDeliveries.Add(failedDelivery);
        await _fixture.DbContext.SaveChangesAsync();

        var page = await _service.GetDeliveriesAsync(new EmailDeliveryQueryParameters
        {
            ConfigurationId = configId,
            Page = 1,
            PageSize = 20
        });
        page.TotalItems.ShouldBe(1);
        var firstItem = page.Items.Single();
        firstItem.ConfigurationName.ShouldBe("Order Confirmation");
        firstItem.CanRetry.ShouldBeTrue();

        var detail = await _service.GetDeliveryDetailAsync(failedDelivery.Id);
        detail.ShouldNotBeNull();
        detail!.EmailBody.ShouldBe("<html>Test body</html>");

        _emailSenderMock
            .Setup(x => x.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), true, null))
            .Returns(Task.CompletedTask);

        var retry = await _service.RetryDeliveryAsync(failedDelivery.Id);
        retry.Success.ShouldBeTrue();
        retry.ResultObject!.Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
    }

    [Fact]
    public async Task ProcessPendingRetries_RecoversStaleSendingDelivery()
    {
        var delivery = CreatePendingDelivery();
        delivery.Status = OutboundDeliveryStatus.Sending;
        delivery.DateSent = DateTime.UtcNow.AddMinutes(-20); // Stale (> 10 min)
        _fixture.DbContext.OutboundDeliveries.Add(delivery);
        await _fixture.DbContext.SaveChangesAsync();

        _emailSenderMock
            .Setup(x => x.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), true, null))
            .Returns(Task.CompletedTask);

        await _service.ProcessPendingRetriesAsync();

        _fixture.DbContext.ChangeTracker.Clear();
        var updated = await _fixture.DbContext.OutboundDeliveries.FirstAsync(d => d.Id == delivery.Id);
        updated.Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
    }

    [Fact]
    public void GetSmtpStatus_WhenUnconfigured_ReportsNotConfigured()
    {
        _emailSenderMock.Setup(x => x.CanSendRequiredEmail()).Returns(false);
        var status = _service.GetSmtpStatus();
        status.IsConfigured.ShouldBeFalse();
    }

    #endregion

    #region DeliverAsync

    [Fact]
    public async Task Deliver_SuccessfulSend_UpdatesStatusToSucceeded()
    {
        var delivery = CreatePendingDelivery();
        _fixture.DbContext.OutboundDeliveries.Add(delivery);
        await _fixture.DbContext.SaveChangesAsync();

        _emailSenderMock
            .Setup(x => x.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), true, null))
            .Returns(Task.CompletedTask);

        var result = await _service.DeliverAsync(delivery.Id);

        result.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
        var updated = await _fixture.DbContext.OutboundDeliveries.FirstAsync(d => d.Id == delivery.Id);
        updated.Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
        updated.DateCompleted.ShouldNotBeNull();
    }

    [Fact]
    public async Task Deliver_SendFails_MarksAsRetrying()
    {
        var delivery = CreatePendingDelivery();
        _fixture.DbContext.OutboundDeliveries.Add(delivery);
        await _fixture.DbContext.SaveChangesAsync();

        _emailSenderMock
            .Setup(x => x.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), true, null))
            .ThrowsAsync(new Exception("SMTP timeout"));

        var result = await _service.DeliverAsync(delivery.Id);

        result.ShouldBeFalse();
        _fixture.DbContext.ChangeTracker.Clear();
        var updated = await _fixture.DbContext.OutboundDeliveries.FirstAsync(d => d.Id == delivery.Id);
        updated.Status.ShouldBe(OutboundDeliveryStatus.Retrying);
        updated.AttemptNumber.ShouldBe(1);
        updated.NextRetryUtc.ShouldNotBeNull();
        updated.ErrorMessage.ShouldNotBeNull();
        updated.ErrorMessage.ShouldContain("SMTP timeout");
    }

    [Fact]
    public async Task Deliver_MaxRetriesExhausted_MarksAsFailed()
    {
        var delivery = CreatePendingDelivery();
        delivery.AttemptNumber = 2; // Already tried twice, this will be attempt 3 (max)
        _fixture.DbContext.OutboundDeliveries.Add(delivery);
        await _fixture.DbContext.SaveChangesAsync();

        _emailSenderMock
            .Setup(x => x.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), true, null))
            .ThrowsAsync(new Exception("Permanent failure"));

        var result = await _service.DeliverAsync(delivery.Id);

        result.ShouldBeFalse();
        _fixture.DbContext.ChangeTracker.Clear();
        var updated = await _fixture.DbContext.OutboundDeliveries.FirstAsync(d => d.Id == delivery.Id);
        updated.Status.ShouldBe(OutboundDeliveryStatus.Failed);
        updated.DateCompleted.ShouldNotBeNull();
    }

    [Fact]
    public async Task Deliver_NonExistentId_ReturnsFalse()
    {
        var result = await _service.DeliverAsync(Guid.NewGuid());
        result.ShouldBeFalse();
    }

    [Fact]
    public async Task Deliver_MissingRecipients_FailsImmediately()
    {
        var delivery = CreatePendingDelivery();
        delivery.EmailRecipients = "";
        _fixture.DbContext.OutboundDeliveries.Add(delivery);
        await _fixture.DbContext.SaveChangesAsync();

        var result = await _service.DeliverAsync(delivery.Id);

        result.ShouldBeFalse();
    }

    [Fact]
    public async Task QueueAndDeliver_EmptyPlainTextBodyWithCsvAttachment_SendsPlainTextMessageWithoutThrowing()
    {
        var csvBytes = System.Text.Encoding.UTF8.GetBytes("\"SKU\",\"Qty\"\r\n\"BELT-1\",\"2\"\r\n");
        _attachmentStorageServiceMock
            .Setup(x => x.SaveAttachmentAsync(It.IsAny<Guid>(), It.IsAny<EmailAttachmentResult>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, EmailAttachmentResult r, CancellationToken _) => new StoredAttachmentReference
            {
                StoragePath = $"{id}/{r.FileName}",
                FileName = r.FileName,
                ContentType = r.ContentType,
                FileSizeBytes = r.Content.Length,
                CreatedUtc = DateTime.UtcNow
            });
        _attachmentStorageServiceMock
            .Setup(x => x.LoadAttachmentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(csvBytes);

        EmailMessage? capturedMessage = null;
        string? capturedAttachmentName = null;
        _emailSenderMock
            .Setup(x => x.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), true, null))
            .Callback<EmailMessage, string, bool, TimeSpan?>((msg, _, _, _) =>
            {
                capturedMessage = msg;
                capturedAttachmentName = msg.Attachments?.SingleOrDefault()?.FileName;
            })
            .Returns(Task.CompletedTask);

        var config = CreateEmailConfig();
        var notification = new TestOrderNotification { OrderNumber = "ORD-555" };

        var delivery = await _service.QueueDeliveryAsync(
            config,
            notification,
            new QueueEmailDeliveryOptions
            {
                EntityId = Guid.NewGuid(),
                EntityType = "Order",
                UseEmptyPlainTextBody = true,
                FailOnAttachmentError = true,
                AdditionalAttachments =
                [
                    new EmailAttachmentResult
                    {
                        Content = csvBytes,
                        FileName = "Belts_ORD-555.csv",
                        ContentType = "text/csv"
                    }
                ]
            });

        delivery.Status.ShouldBe(OutboundDeliveryStatus.Pending);
        delivery.EmailBody.ShouldBe(string.Empty);
        _templateRendererMock.Verify(
            x => x.RenderAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()),
            Times.Never);

        var delivered = await _service.DeliverAsync(delivery.Id);

        delivered.ShouldBeTrue();
        capturedMessage.ShouldNotBeNull();
        capturedMessage!.IsBodyHtml.ShouldBeFalse();
        capturedMessage.Body.ShouldBe(" ");
        capturedAttachmentName.ShouldBe("Belts_ORD-555.csv");
    }

    [Fact]
    public async Task QueueDelivery_FailOnAttachmentError_WhenStorageThrows_MarksDeliveryFailedAndCleansUp()
    {
        _attachmentStorageServiceMock
            .Setup(x => x.SaveAttachmentAsync(It.IsAny<Guid>(), It.IsAny<EmailAttachmentResult>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("Storage unavailable"));

        var config = CreateEmailConfig();
        var notification = new TestOrderNotification { OrderNumber = "ORD-556" };

        var delivery = await _service.QueueDeliveryAsync(
            config,
            notification,
            new QueueEmailDeliveryOptions
            {
                UseEmptyPlainTextBody = true,
                FailOnAttachmentError = true,
                AdditionalAttachments =
                [
                    new EmailAttachmentResult
                    {
                        Content = "a,b\n1,2"u8.ToArray(),
                        FileName = "order.csv",
                        ContentType = "text/csv"
                    }
                ]
            });

        delivery.Status.ShouldBe(OutboundDeliveryStatus.Failed);
        delivery.ErrorMessage.ShouldNotBeNull();
        delivery.ErrorMessage.ShouldContain("Storage unavailable");
        _attachmentStorageServiceMock.Verify(
            x => x.DeleteDeliveryAttachments(delivery.Id),
            Times.Once);
    }

    [Fact]
    public async Task RetryDelivery_WithAllowEmptyBody_RetriesAndSendsCleanly()
    {
        var delivery = CreatePendingDelivery();
        delivery.Status = OutboundDeliveryStatus.Failed;
        delivery.EmailBody = string.Empty;
        delivery.ExtendedData["allowEmptyBody"] = true;
        delivery.ExtendedData["isPlainText"] = true;
        _fixture.DbContext.OutboundDeliveries.Add(delivery);
        await _fixture.DbContext.SaveChangesAsync();

        _emailSenderMock
            .Setup(x => x.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), true, null))
            .Returns(Task.CompletedTask);

        var retry = await _service.RetryDeliveryAsync(delivery.Id);

        retry.Success.ShouldBeTrue();
        retry.ResultObject.ShouldNotBeNull();
        retry.ResultObject!.Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
    }

    [Fact]
    public async Task Deliver_MissingBody_FailsImmediately()
    {
        var delivery = CreatePendingDelivery();
        delivery.EmailBody = null;
        _fixture.DbContext.OutboundDeliveries.Add(delivery);
        await _fixture.DbContext.SaveChangesAsync();

        var result = await _service.DeliverAsync(delivery.Id);

        result.ShouldBeFalse();
    }

    [Fact]
    public async Task Deliver_WithRequireAttachments_WhenAttachmentMissing_DoesNotSendEmail()
    {
        var delivery = CreatePendingDelivery();
        delivery.EmailBody = string.Empty;
        delivery.ExtendedData["allowEmptyBody"] = true;
        delivery.ExtendedData["isPlainText"] = true;
        delivery.ExtendedData["requireAttachments"] = true;
        delivery.ExtendedData["attachments"] = System.Text.Json.JsonSerializer.Serialize(new List<StoredAttachmentReference>
        {
            new()
            {
                StoragePath = $"{delivery.Id}/Belts_ORD-1.csv",
                FileName = "Belts_ORD-1.csv",
                ContentType = "text/csv",
                FileSizeBytes = 10,
                CreatedUtc = DateTime.UtcNow
            }
        });
        _fixture.DbContext.OutboundDeliveries.Add(delivery);
        await _fixture.DbContext.SaveChangesAsync();

        _attachmentStorageServiceMock
            .Setup(x => x.LoadAttachmentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((byte[]?)null);

        var sent = await _service.DeliverAsync(delivery.Id);

        sent.ShouldBeFalse();
        _emailSenderMock.Verify(
            x => x.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<TimeSpan?>()),
            Times.Never);
    }

    #endregion

    #region ProcessPendingRetriesAsync

    [Fact]
    public async Task ProcessPendingRetries_RetriesEligibleDeliveries()
    {
        var delivery = CreatePendingDelivery();
        delivery.Status = OutboundDeliveryStatus.Retrying;
        delivery.NextRetryUtc = DateTime.UtcNow.AddMinutes(-5); // Past due
        delivery.AttemptNumber = 1;
        _fixture.DbContext.OutboundDeliveries.Add(delivery);
        await _fixture.DbContext.SaveChangesAsync();

        _emailSenderMock
            .Setup(x => x.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), true, null))
            .Returns(Task.CompletedTask);

        await _service.ProcessPendingRetriesAsync();

        _fixture.DbContext.ChangeTracker.Clear();
        var updated = await _fixture.DbContext.OutboundDeliveries.FirstAsync(d => d.Id == delivery.Id);
        updated.Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
    }

    [Fact]
    public async Task ProcessPendingRetries_SkipsFutureRetries()
    {
        var delivery = CreatePendingDelivery();
        delivery.Status = OutboundDeliveryStatus.Retrying;
        delivery.NextRetryUtc = DateTime.UtcNow.AddMinutes(30); // Future
        delivery.AttemptNumber = 1;
        _fixture.DbContext.OutboundDeliveries.Add(delivery);
        await _fixture.DbContext.SaveChangesAsync();

        await _service.ProcessPendingRetriesAsync();

        _fixture.DbContext.ChangeTracker.Clear();
        var updated = await _fixture.DbContext.OutboundDeliveries.FirstAsync(d => d.Id == delivery.Id);
        updated.Status.ShouldBe(OutboundDeliveryStatus.Retrying); // Unchanged
    }

    #endregion

    #region SendImmediateAsync

    [Fact]
    public async Task SendImmediate_Success_ReturnsTrue()
    {
        _emailSenderMock
            .Setup(x => x.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), true, null))
            .Returns(Task.CompletedTask);
        _configServiceMock
            .Setup(x => x.IncrementSentCountAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var config = CreateEmailConfig();
        var notification = new TestOrderNotification { OrderNumber = "ORD-001" };

        var result = await _service.SendImmediateAsync(config, notification);

        result.ShouldBeTrue();
        _emailSenderMock.Verify(x => x.SendAsync(It.IsAny<EmailMessage>(), "MerchelloEmail", true, null), Times.Once);
    }

    [Fact]
    public async Task SendImmediate_SendFailure_ReturnsFalse()
    {
        _emailSenderMock
            .Setup(x => x.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), true, null))
            .ThrowsAsync(new Exception("SMTP error"));
        _configServiceMock
            .Setup(x => x.IncrementFailedCountAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var config = CreateEmailConfig();
        var notification = new TestOrderNotification { OrderNumber = "ORD-001" };

        var result = await _service.SendImmediateAsync(config, notification);

        result.ShouldBeFalse();
    }

    [Fact]
    public async Task SendImmediate_WithAttachments_SendsGeneratedAttachments()
    {
        _emailSenderMock
            .Setup(x => x.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), true, null))
            .Returns(Task.CompletedTask);
        _configServiceMock
            .Setup(x => x.IncrementSentCountAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _attachmentResolverMock
            .Setup(x => x.GenerateAttachmentsAsync<TestOrderNotification>(
                It.IsAny<EmailModel<TestOrderNotification>>(),
                It.IsAny<IEnumerable<string>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new EmailAttachmentResult
                {
                    Content = [1, 2, 3],
                    FileName = "invoice.pdf",
                    ContentType = "application/pdf"
                }
            ]);

        var config = CreateEmailConfig();
        config.AttachmentAliases = ["test-attachment"];
        var notification = new TestOrderNotification { OrderNumber = "ORD-001" };

        var result = await _service.SendImmediateAsync(config, notification);

        result.ShouldBeTrue();
        _attachmentResolverMock.Verify(x => x.GenerateAttachmentsAsync<TestOrderNotification>(
            It.IsAny<EmailModel<TestOrderNotification>>(),
            It.IsAny<IEnumerable<string>>(),
            It.IsAny<CancellationToken>()), Times.Once);
        _emailSenderMock.Verify(
            x => x.SendAsync(
                It.Is<EmailMessage>(m => GetAttachmentCount(m) == 1),
                "MerchelloEmail",
                true,
                null),
            Times.Once);
    }

    [Fact]
    public async Task SendImmediate_AttachmentFailure_StillSendsWithoutAttachments()
    {
        _emailSenderMock
            .Setup(x => x.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), true, null))
            .Returns(Task.CompletedTask);
        _configServiceMock
            .Setup(x => x.IncrementSentCountAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _attachmentResolverMock
            .Setup(x => x.GenerateAttachmentsAsync<TestOrderNotification>(
                It.IsAny<EmailModel<TestOrderNotification>>(),
                It.IsAny<IEnumerable<string>>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("Attachment generation failed"));

        var config = CreateEmailConfig();
        config.AttachmentAliases = ["test-attachment"];
        var notification = new TestOrderNotification { OrderNumber = "ORD-001" };

        var result = await _service.SendImmediateAsync(config, notification);

        result.ShouldBeTrue();
        _emailSenderMock.Verify(
            x => x.SendAsync(
                It.Is<EmailMessage>(m => GetAttachmentCount(m) == 0),
                "MerchelloEmail",
                true,
                null),
            Times.Once);
    }

    #endregion

    #region PreviewAndTestEmail

    [Fact]
    public async Task Preview_UsesTokenResolver_ForSubjectAndRecipients()
    {
        var configId = Guid.NewGuid();
        var config = CreateInvoiceEmailConfig(configId);
        var notification = CreateInvoiceSavedNotification("PO-12345");

        _configServiceMock
            .Setup(x => x.GetByIdAsync(configId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(config);
        _sampleNotificationFactoryMock
            .Setup(x => x.CreateSampleNotification(Constants.EmailTopics.InvoiceCreated))
            .Returns(notification);
        SetupInvoiceTokenResolver();

        var preview = await _service.PreviewAsync(configId);

        preview.Success.ShouldBeTrue();
        preview.Subject.ShouldBe("Order PO-12345");
        preview.To.ShouldBe("customer@test.com");
        _tokenResolverMock.Verify(
            x => x.ResolveTokens<InvoiceSavedNotification>(
                "Order {{invoice.purchaseOrder}}",
                It.IsAny<EmailModel<InvoiceSavedNotification>>()),
            Times.Once);
    }

    [Fact]
    public async Task SendTestEmail_UsesTokenResolver_ForSubject()
    {
        var configId = Guid.NewGuid();
        var config = CreateInvoiceEmailConfig(configId);
        var notification = CreateInvoiceSavedNotification("PO-999");

        _configServiceMock
            .Setup(x => x.GetByIdAsync(configId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(config);
        _sampleNotificationFactoryMock
            .Setup(x => x.CreateSampleNotification(Constants.EmailTopics.InvoiceCreated))
            .Returns(notification);
        SetupInvoiceTokenResolver();

        var sendResult = await _service.SendTestEmailAsync(configId, "qa@test.com");

        sendResult.Success.ShouldBeTrue();
        _emailSenderMock.Verify(
            x => x.SendAsync(
                It.Is<EmailMessage>(m => GetStringProperty(m, "Subject") == "[TEST] Order PO-999"),
                "MerchelloEmailTest",
                true,
                null),
            Times.Once);
        _tokenResolverMock.Verify(
            x => x.ResolveTokens<InvoiceSavedNotification>(
                "Order {{invoice.purchaseOrder}}",
                It.IsAny<EmailModel<InvoiceSavedNotification>>()),
            Times.Once);
    }

    #endregion

    #region GetStoreContext

    [Fact]
    public void GetStoreContext_ReturnsConfiguredSettings()
    {
        var context = _service.GetStoreContext();

        context.Name.ShouldBe("Test Store");
        context.Email.ShouldBe("store@example.com");
    }

    #endregion

    #region Helpers

    private EmailConfiguration CreateEmailConfig()
    {
        var id = Guid.NewGuid();
        SeedWebhookSubscription(id);
        return new EmailConfiguration
        {
            Id = id,
            Topic = "order.created",
            ToExpression = "{{customer.email}}",
            SubjectExpression = "Order Confirmation",
            TemplatePath = "/Views/Emails/OrderConfirmation.cshtml",
            Enabled = true,
            AttachmentAliases = []
        };
    }

    private OutboundDelivery CreatePendingDelivery()
    {
        var configId = Guid.NewGuid();
        SeedWebhookSubscription(configId);
        return new OutboundDelivery
        {
            Id = Guid.NewGuid(),
            DeliveryType = OutboundDeliveryType.Email,
            ConfigurationId = configId,
            Topic = "order.created",
            Status = OutboundDeliveryStatus.Pending,
            EmailRecipients = "customer@test.com",
            EmailSubject = "Test Subject",
            EmailFrom = "noreply@store.com",
            EmailBody = "<html>Test body</html>",
            DateCreated = DateTime.UtcNow,
            AttemptNumber = 0,
            ExtendedData = new Dictionary<string, object>()
        };
    }

    private EmailConfiguration CreateInvoiceEmailConfig(Guid id)
    {
        return new EmailConfiguration
        {
            Id = id,
            Topic = Constants.EmailTopics.InvoiceCreated,
            ToExpression = "{{invoice.billingAddress.email}}",
            SubjectExpression = "Order {{invoice.purchaseOrder}}",
            TemplatePath = "/Views/Emails/Invoice.cshtml",
            Enabled = true,
            AttachmentAliases = []
        };
    }

    private static InvoiceSavedNotification CreateInvoiceSavedNotification(string purchaseOrder)
    {
        var invoice = new Invoice
        {
            Id = Guid.NewGuid(),
            CustomerId = Guid.NewGuid(),
            InvoiceNumber = "INV-1000",
            PurchaseOrder = purchaseOrder,
            BillingAddress = new Address { Name = "Customer", Email = "customer@test.com" },
            ShippingAddress = new Address { Name = "Customer", Email = "customer@test.com" },
            CurrencyCode = "USD",
            CurrencySymbol = "$",
            Total = 100m
        };

        return new InvoiceSavedNotification(invoice);
    }

    private void SetupInvoiceTokenResolver()
    {
        _tokenResolverMock
            .Setup(x => x.ResolveTokens<InvoiceSavedNotification>(
                It.IsAny<string>(),
                It.IsAny<EmailModel<InvoiceSavedNotification>>()))
            .Returns((string template, EmailModel<InvoiceSavedNotification> model) => template
                .Replace("{{invoice.purchaseOrder}}", model.Notification.Invoice.PurchaseOrder ?? string.Empty)
                .Replace("{{invoice.billingAddress.email}}", model.Notification.Invoice.BillingAddress.Email));
    }

    private static string? GetStringProperty(object instance, string propertyName)
    {
        return instance.GetType().GetProperty(propertyName)?.GetValue(instance)?.ToString();
    }

    private static int GetAttachmentCount(object instance)
    {
        var attachments = instance.GetType().GetProperty("Attachments")?.GetValue(instance);
        if (attachments is not System.Collections.IEnumerable enumerable)
        {
            return 0;
        }

        var count = 0;
        foreach (var _ in enumerable)
        {
            count++;
        }

        return count;
    }

    private void SeedWebhookSubscription(Guid id)
    {
        _fixture.DbContext.WebhookSubscriptions.Add(new WebhookSubscription
        {
            Id = id,
            Name = "Test Subscription",
            Topic = "order.created",
            TargetUrl = "https://example.com/webhook",
            Secret = "test-secret",
            IsActive = true
        });
        _fixture.DbContext.SaveChanges();
    }

    #endregion
}
