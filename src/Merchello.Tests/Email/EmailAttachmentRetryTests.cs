using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Email.Attachments;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Email.Services.Parameters;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Mail;
using Umbraco.Cms.Core.Models.Email;
using Xunit;

namespace Merchello.Tests.Email;

/// <summary>
/// A second attempt sends the attachments of the first one, or says that it cannot.
/// </summary>
[Collection("Integration Tests")]
public class EmailAttachmentRetryTests : IDisposable
{
    private readonly ServiceTestFixture _fixture;
    private readonly IEmailService _emailService;
    private readonly IEmailAttachmentStorageService _storage;
    private readonly Mock<IEmailSender> _emailSender;
    private readonly List<string[]> _sentAttachments = [];
    private bool _mailServerIsDown;

    public EmailAttachmentRetryTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _emailService = _fixture.GetService<IEmailService>();
        _storage = _fixture.GetService<IEmailAttachmentStorageService>();
        _emailSender = Mock.Get(_fixture.GetService<IEmailSender>());
        _emailSender
            .Setup(x => x.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<TimeSpan?>()))
            .Returns((EmailMessage message, string _, bool _, TimeSpan? _) =>
            {
                if (_mailServerIsDown)
                {
                    return Task.FromException(new InvalidOperationException("Mail server unavailable"));
                }

                _sentAttachments.Add([.. (message.Attachments ?? []).Select(a =>
                {
                    using var reader = new StreamReader(a.Stream);
                    return $"{a.FileName}={reader.ReadToEnd()}";
                })]);
                return Task.CompletedTask;
            });
    }

    public void Dispose() => _emailSender
        .Setup(x => x.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<TimeSpan?>()))
        .Returns(Task.CompletedTask);

    [Fact]
    public async Task Retry_AfterAllAttemptsFailed_SendsTheSameAttachments()
    {
        var delivery = await QueueAsync(("Invoice-1.pdf", "first"), ("Terms.pdf", "second"));
        await FailAllAttemptsAsync(delivery.Id);

        var result = await _emailService.RetryDeliveryAsync(delivery.Id);

        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        result.ResultObject!.Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
        _sentAttachments.ShouldHaveSingleItem().ShouldBe(["Invoice-1.pdf=first", "Terms.pdf=second"]);
    }

    [Fact]
    public async Task Retry_WhenAnAttachmentIsGone_IsRefusedAndSendsNothing()
    {
        var delivery = await QueueAsync(("Invoice-1.pdf", "first"));
        await FailAllAttemptsAsync(delivery.Id);
        _storage.DeleteDeliveryAttachments(delivery.Id);

        var result = await _emailService.RetryDeliveryAsync(delivery.Id);

        result.Success.ShouldBeFalse();
        result.Messages[0].Message.ShouldNotBeNull().ShouldContain("Invoice-1.pdf");
        _sentAttachments.ShouldBeEmpty();
        (await GetAsync(delivery.Id)).Status.ShouldBe(OutboundDeliveryStatus.Failed);
    }

    [Fact]
    public async Task Retry_OfASentEmailWithAttachments_IsRefused()
    {
        var delivery = await QueueAsync(("Invoice-1.pdf", "first"));
        (await _emailService.DeliverAsync(delivery.Id)).ShouldBeTrue();

        var result = await _emailService.RetryDeliveryAsync(delivery.Id);

        result.Success.ShouldBeFalse();
        _sentAttachments.Count.ShouldBe(1);
        (await GetAsync(delivery.Id)).Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
    }

    [Fact]
    public async Task BackgroundRetry_SendsTheSameAttachments()
    {
        var delivery = await QueueAsync(("Invoice-1.pdf", "first"));
        _mailServerIsDown = true;
        await _emailService.DeliverAsync(delivery.Id);
        _mailServerIsDown = false;
        await MakeDueAsync(delivery.Id);

        await _emailService.ProcessPendingRetriesAsync();

        _sentAttachments.ShouldHaveSingleItem().ShouldBe(["Invoice-1.pdf=first"]);
        (await GetAsync(delivery.Id)).ErrorMessage.ShouldBeNull();
    }

    [Fact]
    public async Task BackgroundRetry_WhenAnAttachmentIsGone_SendsTheEmailAndSaysWhatIsMissing()
    {
        var delivery = await QueueAsync(("Invoice-1.pdf", "first"));
        _storage.DeleteDeliveryAttachments(delivery.Id);

        await _emailService.ProcessPendingRetriesAsync();

        _sentAttachments.ShouldHaveSingleItem().ShouldBeEmpty();
        var stored = await GetAsync(delivery.Id);
        stored.Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
        stored.ErrorMessage.ShouldNotBeNull().ShouldContain("Invoice-1.pdf");
        (await _emailService.GetDeliveryDetailAsync(delivery.Id))!.ErrorMessage.ShouldBe(stored.ErrorMessage);
    }

    [Fact]
    public async Task Attachments_WithTheSameFileName_AreAllSent()
    {
        var delivery = await QueueAsync(("Invoice.pdf", "first"), ("Invoice.pdf", "second"));

        (await _emailService.DeliverAsync(delivery.Id)).ShouldBeTrue();

        _sentAttachments.ShouldHaveSingleItem().ShouldBe(["Invoice.pdf=first", "Invoice.pdf=second"]);
    }

    [Fact]
    public async Task AttachmentThatCannotBeCreated_IsNamedOnTheDelivery()
    {
        var delivery = await QueueAsync(["invoice-saved-pdf"], new Invoice { BillingAddress = null! }, ("Terms.pdf", "second"));
        delivery.ErrorMessage.ShouldBeNull();
        (await _emailService.GetDeliveryDetailAsync(delivery.Id))!.AttachmentNames.ShouldBe(["Terms.pdf"]);

        (await _emailService.DeliverAsync(delivery.Id)).ShouldBeTrue();

        _sentAttachments.ShouldHaveSingleItem().ShouldBe(["Terms.pdf=second"]);
        var stored = await GetAsync(delivery.Id);
        stored.Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
        stored.ErrorMessage.ShouldNotBeNull().ShouldStartWith("Sent without attachment(s): PDF Invoice.");
    }

    [Fact]
    public async Task AttachmentThatCannotBeCreated_DoesNotStopAStaffRetry_WhichNamesItToo()
    {
        var delivery = await QueueAsync(["invoice-saved-pdf"], new Invoice { BillingAddress = null! });
        await FailAllAttemptsAsync(delivery.Id);

        var result = await _emailService.RetryDeliveryAsync(delivery.Id);

        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        (await GetAsync(delivery.Id)).ErrorMessage.ShouldNotBeNull().ShouldContain("PDF Invoice");
    }

    [Fact]
    public async Task AttachmentThatIsTooLarge_IsNamedOnTheDelivery()
    {
        var delivery = await QueueAsync(("Huge.pdf", new string('x', 11 * 1024 * 1024)), ("Terms.pdf", "second"));

        (await _emailService.DeliverAsync(delivery.Id)).ShouldBeTrue();

        _sentAttachments.ShouldHaveSingleItem().ShouldBe(["Terms.pdf=second"]);
        (await GetAsync(delivery.Id)).ErrorMessage.ShouldNotBeNull().ShouldContain("Huge.pdf");
    }

    private Task<OutboundDelivery> QueueAsync(params (string Name, string Content)[] files) => QueueAsync([], new Invoice(), files);

    private async Task<OutboundDelivery> QueueAsync(List<string> aliases, Invoice invoice, params (string Name, string Content)[] files)
    {
        var config = new EmailConfiguration
        {
            Name = "Confirmation",
            Topic = Constants.EmailTopics.InvoiceCreated,
            TemplatePath = "OrderConfirmation.cshtml",
            ToExpression = "buyer@example.com",
            SubjectExpression = "Order",
            AttachmentAliases = aliases,
            Enabled = true
        };
        await using (var db = _fixture.CreateDbContext())
        {
            db.EmailConfigurations.Add(config);
            await db.SaveChangesAsync();
        }

        var delivery = await _emailService.QueueDeliveryAsync(
            config,
            new InvoiceSavedNotification(invoice),
            new QueueEmailDeliveryOptions
            {
                AdditionalAttachments =
                [
                    .. files.Select(f => new EmailAttachmentResult
                    {
                        FileName = f.Name,
                        ContentType = "application/pdf",
                        Content = System.Text.Encoding.UTF8.GetBytes(f.Content)
                    })
                ]
            });
        delivery.Status.ShouldBe(OutboundDeliveryStatus.Pending, delivery.ErrorMessage);
        return delivery;
    }

    private async Task FailAllAttemptsAsync(Guid id)
    {
        _mailServerIsDown = true;
        for (var i = 0; i < 3; i++)
        {
            await _emailService.DeliverAsync(id);
            await MakeDueAsync(id);
        }

        _mailServerIsDown = false;
        (await GetAsync(id)).Status.ShouldBe(OutboundDeliveryStatus.Failed);
    }

    private async Task MakeDueAsync(Guid id)
    {
        await using var db = _fixture.CreateDbContext();
        await db.OutboundDeliveries
            .Where(d => d.Id == id && d.Status == OutboundDeliveryStatus.Retrying)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.NextRetryUtc, DateTime.UtcNow.AddMinutes(-1)));
    }

    private async Task<OutboundDelivery> GetAsync(Guid id)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.OutboundDeliveries.AsNoTracking().SingleAsync(d => d.Id == id);
    }
}
