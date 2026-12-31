using System.Diagnostics;
using Merchello.Core;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Email;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.Email;

/// <summary>
/// The first clean-up after an upgrade can find many old emails. Shoppers must not notice it.
/// </summary>
[Collection("Integration Tests")]
public class EmailSecretCleanUpDurationTests
{
    private readonly ServiceTestFixture _fixture;
    private readonly ITestOutputHelper _output;

    public EmailSecretCleanUpDurationTests(ServiceTestFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
        _fixture.ResetDatabase();
    }

    /// <summary>How long does the clean-up take on a big table, and how long does a checkout wait meanwhile?</summary>
    [Fact]
    public async Task CleanUp_OfManyOldRows_DoesNotHoldUpACheckout()
    {
        const int rows = 5_000;
        var body = new string('x', 15_000) + "GIFT-0000";
        for (var chunk = 0; chunk < rows / 1000; chunk++)
        {
            await using var db = _fixture.CreateDbContext();
            db.ChangeTracker.AutoDetectChangesEnabled = false;
            db.OutboundDeliveries.AddRange(Enumerable.Range(0, 1000).Select(i => new OutboundDelivery
            {
                DeliveryType = OutboundDeliveryType.Email, ConfigurationId = Guid.NewGuid(),
                Topic = Constants.EmailTopics.GiftCardExpiring, EntityType = "GiftCard", EntityId = Guid.NewGuid(),
                Status = OutboundDeliveryStatus.Succeeded, EmailSubject = "s", EmailRecipients = "a@example.com", EmailBody = body
            }));
            await db.SaveChangesAsync();
        }

        var job = CreateJob();
        var total = Stopwatch.StartNew();
        var cleaning = Task.Run(() => job.HideStoredEmailSecretsAsync(CancellationToken.None));
        var longest = TimeSpan.Zero;
        while (!cleaning.IsCompleted)
        {
            var one = Stopwatch.StartNew();
            using (var services = _fixture.CreateScope())
            {
                using var scope = services.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope();
                await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    db.OutboundDeliveries.Add(new OutboundDelivery { Topic = "order.created" });
                    await db.SaveChangesAsync();
                    return true;
                });
                scope.Complete();
            }

            longest = one.Elapsed > longest ? one.Elapsed : longest;
            await Task.Delay(20);
        }

        await cleaning;
        _output.WriteLine($"clean-up {total.ElapsedMilliseconds} ms; longest write by a shopper {longest.TotalMilliseconds:0} ms");
        var again = Stopwatch.StartNew();
        await job.HideStoredEmailSecretsAsync(CancellationToken.None);
        _output.WriteLine($"second run (nothing to do) {again.ElapsedMilliseconds} ms");
        longest.ShouldBeLessThan(TimeSpan.FromSeconds(5));
    }

    private OutboundDeliveryJob CreateJob() => new(
        _fixture.GetService<IServiceScopeFactory>(), _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
        Mock.Of<ISeedDataInstallationState>(), Options.Create(new WebhookSettings()), Options.Create(new EmailSettings()),
        Mock.Of<IRuntimeState>(), NullLogger<OutboundDeliveryJob>.Instance);
}
