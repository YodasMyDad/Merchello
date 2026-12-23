using System.Text;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Notifications.CustomerNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Webhooks.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// MG-3: once the erasure transaction has committed, the post-commit cleanup must never be aborted by the request
/// (client abort, lock, unreadable artifact): the linked member is still deleted, CustomerErasedNotification is still
/// published, problems are reported as warnings/checklist entries, and a second call runs a cleanup-only pass.
/// </summary>
[Collection("Integration Tests")]
public class PostAuditErasureCleanupResilienceTests
{
    private const string ArtifactPath = "datasync/customers-archive.csv";

    private readonly ServiceTestFixture _fixture;

    public PostAuditErasureCleanupResilienceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task DataSyncArtifactThatCannotBeReadOrDeleted_IsReported_AndMemberAndNotificationStillHappen()
    {
        var (customer, memberKey) = await SeedMemberLinkedCustomerWithArchivedArtifactAsync("io.fail@example.com");
        var artifacts = new FakeArtifactService(_ => throw new IOException("disk read error"), canDelete: false);
        var (service, publisher, memberPrivacy) = CreateService(artifacts);

        var result = await service.EraseCustomerAsync(EraseParameters(customer.Id));

        result.Success.ShouldBeTrue(Describe(result));
        // The name of the file can have the customer's address in it, so the run is named instead.
        var file = await DescribeArtifactAsync();
        result.ResultObject!.Warnings.ShouldContain(w => w.Contains(file) && w.Contains("could not be read"));
        result.ResultObject.Warnings.ShouldContain(w => w.Contains(file) && w.Contains("could not be deleted"));
        result.ResultObject.Warnings.ShouldNotContain(w => w.Contains(ArtifactPath));
        result.ResultObject.ExternalProcessorChecklist.ShouldContain(c => c.ExternalReference == file);
        result.ResultObject.LinkedMemberDeleted.ShouldBeTrue();
        memberPrivacy.Verify(m => m.DeleteMemberAsync(memberKey, It.IsAny<CancellationToken>()), Times.Once);
        publisher.Published.OfType<CustomerErasedNotification>().ShouldHaveSingleItem().CustomerId.ShouldBe(customer.Id);
    }

    [Fact]
    public async Task DataSyncArtifactThatCannotBeRead_IsDeleted_AndStaffAreTold()
    {
        var (customer, memberKey) = await SeedMemberLinkedCustomerWithArchivedArtifactAsync("scan.cancel@example.com");
        var artifacts = new FakeArtifactService(_ => throw new OperationCanceledException("scan aborted"));
        var (service, publisher, memberPrivacy) = CreateService(artifacts);

        var result = await service.EraseCustomerAsync(EraseParameters(customer.Id));

        result.Success.ShouldBeTrue(Describe(result));
        artifacts.DeletedPaths.ShouldContain(ArtifactPath);
        result.ResultObject!.Warnings.ShouldHaveSingleItem()
            .ShouldBe($"DataSync artifact '{await DescribeArtifactAsync()}' could not be read, so it was deleted without checking whether it holds this customer.");
        memberPrivacy.Verify(m => m.DeleteMemberAsync(memberKey, It.IsAny<CancellationToken>()), Times.Once);
        publisher.Published.OfType<CustomerErasedNotification>().ShouldHaveSingleItem();
    }

    private async Task<string> DescribeArtifactAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return $"file of run {(await db.DataSyncRuns.SingleAsync()).Id}";
    }

    [Fact]
    public async Task ClientAbortAfterCommit_DoesNotSkipCleanupWriteMemberDeletionOrNotification()
    {
        const string email = "abort.after.commit@example.com";
        var (customer, memberKey) = await SeedMemberLinkedCustomerWithArchivedArtifactAsync(email);

        using var requestAborted = new CancellationTokenSource();
        var artifacts = new FakeArtifactService(
            _ => new MemoryStream(Encoding.UTF8.GetBytes($"Email,First Name\n{email},Ann\n")),
            onDelete: () => requestAborted.Cancel()); // the browser goes away while the post-commit cleanup runs
        var (service, publisher, memberPrivacy) = CreateService(artifacts);

        var result = await service.EraseCustomerAsync(EraseParameters(customer.Id), requestAborted.Token);

        result.Success.ShouldBeTrue(Describe(result));
        artifacts.DeletedPaths.ShouldContain(ArtifactPath);
        memberPrivacy.Verify(m => m.DeleteMemberAsync(memberKey, It.IsAny<CancellationToken>()), Times.Once);
        publisher.Published.OfType<CustomerErasedNotification>().ShouldHaveSingleItem();

        await using var db = _fixture.CreateDbContext();
        (await db.DataSyncRuns.AsNoTracking().SingleAsync()).InputFilePath.ShouldBeNull();
    }

    [Fact]
    public async Task SecondEraseCall_OnAnAnonymizedCustomer_RunsCleanupOnly_WithoutReanonymizingOrRepublishing()
    {
        var (customer, _) = await SeedMemberLinkedCustomerWithArchivedArtifactAsync("rerun.cleanup@example.com");
        var deliveryId = Guid.NewGuid();
        await using (var db = _fixture.CreateDbContext())
        {
            db.OutboundDeliveries.Add(new OutboundDelivery
            {
                Id = deliveryId,
                DeliveryType = OutboundDeliveryType.Email,
                ConfigurationId = Guid.NewGuid(),
                Topic = "customer.created",
                EntityType = "Customer",
                EntityId = customer.Id,
                EmailRecipients = customer.Email,
                EmailSubject = "Welcome",
                Status = OutboundDeliveryStatus.Succeeded,
                DateCreated = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var attachments = new Mock<IEmailAttachmentStorageService>();
        var artifacts = new FakeArtifactService(_ => new MemoryStream(Encoding.UTF8.GetBytes("Email\nsomeone.else@example.com\n")));
        var (service, publisher, _) = CreateService(artifacts, attachments.Object);

        var first = await service.EraseCustomerAsync(EraseParameters(customer.Id));
        first.Success.ShouldBeTrue(Describe(first));

        DateTime anonymizedAtUtc;
        string anonymizedEmail;
        await using (var db = _fixture.CreateDbContext())
        {
            var erased = await db.Customers.AsNoTracking().SingleAsync(c => c.Id == customer.Id);
            anonymizedAtUtc = erased.DateAnonymizedUtc!.Value;
            anonymizedEmail = erased.Email;
        }

        var second = await service.EraseCustomerAsync(EraseParameters(customer.Id));

        second.Success.ShouldBeTrue(Describe(second));
        second.ResultObject!.CustomerId.ShouldBe(customer.Id);
        second.ResultObject.AnonymizedAtUtc.ShouldBe(anonymizedAtUtc);
        second.ResultObject.AnonymizedEmail.ShouldBe(anonymizedEmail);
        second.ResultObject.Warnings.ShouldContain(w => w.Contains("already anonymized"));

        // The idempotent, ID-located cleanup ran again; the erasure itself and its notification did not
        attachments.Verify(a => a.DeleteDeliveryAttachments(deliveryId), Times.Exactly(2));
        publisher.Published.OfType<CustomerErasedNotification>().ShouldHaveSingleItem();

        await using (var db = _fixture.CreateDbContext())
        {
            var reloaded = await db.Customers.AsNoTracking().SingleAsync(c => c.Id == customer.Id);
            reloaded.DateAnonymizedUtc.ShouldBe(anonymizedAtUtc);
            (await db.AuditTrailEntries.AsNoTracking().CountAsync(a => a.Source == "GdprErasure" && a.EntityId == customer.Id))
                .ShouldBe(1);
        }
    }

    private static EraseCustomerParameters EraseParameters(Guid customerId) => new()
    {
        CustomerId = customerId,
        Reason = "GDPR Art. 17 request",
        DeleteLinkedMember = true,
        ActorUserName = "DPO"
    };

    private static string Describe<T>(Merchello.Core.Shared.Models.CrudResult<T> result) =>
        string.Join("; ", result.Messages.Select(m => m.Message));

    private async Task<(Customer Customer, Guid MemberKey)> SeedMemberLinkedCustomerWithArchivedArtifactAsync(string email)
    {
        var memberKey = Guid.NewGuid();
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(email, "Ann", "Archive");
        customer.MemberKey = memberKey;
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // An archived customer import that is NOT linked to this customer by ID: only a post-commit scan can find it
        await using var db = _fixture.CreateDbContext();
        db.DataSyncRuns.Add(new DataSyncRun
        {
            Id = Guid.NewGuid(),
            EntityType = DataSyncEntityType.Customers,
            Direction = DataSyncDirection.Import,
            Status = DataSyncRunStatus.Completed,
            InputFileName = "customers-archive.csv",
            InputFilePath = ArtifactPath
        });
        await db.SaveChangesAsync();
        return (customer, memberKey);
    }

    private (CustomerPrivacyService Service, CapturingPublisher Publisher, Mock<ICustomerMemberPrivacyService> MemberPrivacy) CreateService(
        IDataSyncArtifactService artifactService,
        IEmailAttachmentStorageService? attachmentStorage = null)
    {
        var publisher = new CapturingPublisher();
        var memberPrivacy = new Mock<ICustomerMemberPrivacyService>();
        memberPrivacy
            .Setup(m => m.DeleteMemberAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var service = new CustomerPrivacyService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<AddressFactory>(),
            _fixture.GetService<AuditTrailEntryFactory>(),
            publisher,
            _fixture.GetService<ILogger<CustomerPrivacyService>>(),
            emailAttachmentStorageService: attachmentStorage,
            memberPrivacyService: memberPrivacy.Object,
            dataSyncArtifactService: artifactService);
        return (service, publisher, memberPrivacy);
    }

    private sealed class CapturingPublisher : IMerchelloNotificationPublisher
    {
        public List<object> Published { get; } = [];

        public Task PublishAsync<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification
        {
            Published.Add(notification);
            return Task.CompletedTask;
        }

        public Task<bool> PublishCancelableAsync<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : ICancelableNotification => Task.FromResult(false);
    }

    private sealed class FakeArtifactService(
        Func<string, Stream> openRead,
        Action? onDelete = null,
        bool canDelete = true) : IDataSyncArtifactService
    {
        public List<string> DeletedPaths { get; } = [];

        public Task<Stream?> OpenReadAsync(string? filePath, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream?>(openRead(filePath!));

        public async Task<bool> TryDeleteAsync(string? filePath, CancellationToken cancellationToken = default)
        {
            await DeleteIfExistsAsync(filePath, cancellationToken);
            return canDelete;
        }

        public Task DeleteIfExistsAsync(string? filePath, CancellationToken cancellationToken = default)
        {
            DeletedPaths.Add(filePath!);
            onDelete?.Invoke();
            return Task.CompletedTask;
        }

        public Task<(string FileName, string FilePath, long FileSizeBytes)> SaveSessionArtifactAsync(
            string originalFileName, Stream content, int maxBytes, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(string FileName, string FilePath, Stream Stream)> CreateArtifactAsync(
            string subFolder, string suggestedFileName, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
