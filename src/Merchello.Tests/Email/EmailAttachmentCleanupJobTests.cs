using Merchello.Core.Data;
using Merchello.Core.Email;
using Merchello.Core.Email.Services;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Webhooks.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Email;

[Collection("Integration Tests")]
public class EmailAttachmentCleanupJobTests
{
    private readonly ServiceTestFixture _fixture;

    public EmailAttachmentCleanupJobTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task Cleanup_KeepsTheFilesOfEmailsThatAreStillWaiting()
    {
        var waiting = Create(OutboundDeliveryStatus.Retrying);
        var failed = Create(OutboundDeliveryStatus.Failed);
        var withoutRow = Guid.NewGuid();
        await using (var db = _fixture.CreateDbContext())
        {
            db.OutboundDeliveries.AddRange(waiting, failed);
            await db.SaveChangesAsync();
        }

        var storage = new Mock<IEmailAttachmentStorageService>();
        storage.Setup(x => x.GetExpiredDeliveryFolders(It.IsAny<int>()))
            .Returns([waiting.Id.ToString(), failed.Id.ToString(), withoutRow.ToString(), "not-an-id"]);
        await using var services = new ServiceCollection()
            .AddSingleton(storage.Object)
            .AddSingleton(_fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>())
            .BuildServiceProvider();
        var job = new EmailAttachmentCleanupJob(
            services.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<ISeedDataInstallationState>(),
            Options.Create(new EmailSettings()),
            Mock.Of<IRuntimeState>(),
            NullLogger<EmailAttachmentCleanupJob>.Instance);

        await job.CleanupOrphanedAttachmentsAsync(CancellationToken.None);

        storage.Verify(x => x.DeleteDeliveryAttachments(waiting.Id), Times.Never);
        storage.Verify(x => x.DeleteDeliveryAttachments(failed.Id), Times.Once);
        storage.Verify(x => x.DeleteDeliveryAttachments(withoutRow), Times.Once);
    }

    private static OutboundDelivery Create(OutboundDeliveryStatus status) => new()
    {
        DeliveryType = OutboundDeliveryType.Email,
        ConfigurationId = Guid.NewGuid(),
        Topic = "order.created",
        Status = status
    };
}
