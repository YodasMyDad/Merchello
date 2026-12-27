using Merchello.Core.BackInStock.Models;
using Merchello.Core.BackInStock.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout.Services;

[Collection("Integration Tests")]
public class FinishedRetentionPurgeTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>, IDisposable
{
    private readonly MerchelloStoreRuntimeSettings _runtime =
        fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettings();

    public void Dispose()
    {
        _runtime.AbandonedCheckout.Enabled = true;
        _runtime.AbandonedCheckout.FinishedRetentionDays = 90;
        _runtime.BackInStock.Enabled = false;
        _runtime.BackInStock.FinishedRetentionDays = 90;
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task PurgeFinishedCheckoutsAsync_HardDeletesOldExpiredAndConverted_PreservesActiveAndRecent()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();

        var now = DateTime.UtcNow;
        var oldDate = now.AddDays(-120);
        var recentDate = now.AddDays(-10);

        await using (var db = fixture.CreateDbContext())
        {
            db.AbandonedCheckouts.AddRange(
                CreateCheckout(AbandonedCheckoutStatus.Expired, oldDate),
                CreateCheckout(AbandonedCheckoutStatus.Converted, oldDate),
                CreateCheckout(AbandonedCheckoutStatus.Expired, recentDate),
                CreateCheckout(AbandonedCheckoutStatus.Converted, recentDate),
                CreateCheckout(AbandonedCheckoutStatus.Active, oldDate),
                CreateCheckout(AbandonedCheckoutStatus.Abandoned, oldDate));
            await db.SaveChangesAsync();
        }

        _runtime.AbandonedCheckout.Enabled = false;
        _runtime.AbandonedCheckout.FinishedRetentionDays = 90;

        var service = fixture.GetService<IAbandonedCheckoutService>();
        var deleted = await service.PurgeFinishedCheckoutsAsync(TimeSpan.FromDays(90));

        deleted.ShouldBe(2);

        await using (var db = fixture.CreateDbContext())
        {
            var remaining = await db.AbandonedCheckouts.AsNoTracking().ToListAsync();
            remaining.Count.ShouldBe(4);
            remaining.Count(c => c.Status == AbandonedCheckoutStatus.Active).ShouldBe(1);
            remaining.Count(c => c.Status == AbandonedCheckoutStatus.Abandoned).ShouldBe(1);
            remaining.Count(c => c.Status == AbandonedCheckoutStatus.Expired).ShouldBe(1);
            remaining.Count(c => c.Status == AbandonedCheckoutStatus.Converted).ShouldBe(1);
        }
    }

    [Fact]
    public async Task PurgeFinishedCheckoutsAsync_WhenRetentionIsZero_DeletesNothing()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();

        await using (var db = fixture.CreateDbContext())
        {
            db.AbandonedCheckouts.Add(CreateCheckout(AbandonedCheckoutStatus.Expired, DateTime.UtcNow.AddDays(-500)));
            await db.SaveChangesAsync();
        }

        var deleted = await fixture.GetService<IAbandonedCheckoutService>()
            .PurgeFinishedCheckoutsAsync(TimeSpan.Zero);
        deleted.ShouldBe(0);

        await using (var db = fixture.CreateDbContext())
        {
            (await db.AbandonedCheckouts.CountAsync()).ShouldBe(1);
        }
    }

    [Fact]
    public async Task BackInStock_PurgeFinishedSubscriptions_DeletesOldFinishedEvenWhenFeatureDisabled()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();

        var data = fixture.CreateDataBuilder();
        var root = data.CreateProductRoot("Boot");
        var product = data.CreateProduct("Boot M", root, 50m);
        await data.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();

        var now = DateTime.UtcNow;
        var oldDate = now.AddDays(-120);
        var recentDate = now.AddDays(-15);

        await using (var db = fixture.CreateDbContext())
        {
            db.BackInStockSubscriptions.AddRange(
                CreateSubscription(root.Id, product.Id, BackInStockSubscriptionStatus.Notified, oldDate),
                CreateSubscription(root.Id, product.Id, BackInStockSubscriptionStatus.Unsubscribed, oldDate),
                CreateSubscription(root.Id, product.Id, BackInStockSubscriptionStatus.Expired, oldDate),
                CreateSubscription(root.Id, product.Id, BackInStockSubscriptionStatus.Notified, recentDate),
                CreateSubscription(root.Id, product.Id, BackInStockSubscriptionStatus.Active, oldDate));
            await db.SaveChangesAsync();
        }

        _runtime.BackInStock.Enabled = false;
        _runtime.BackInStock.FinishedRetentionDays = 90;

        var backInStockService = fixture.GetService<IBackInStockService>();
        // Scheduled processing pass must still purge finished rows when Enabled == false
        await backInStockService.ProcessRestockNotificationsAsync();

        await using (var db = fixture.CreateDbContext())
        {
            var remaining = await db.BackInStockSubscriptions.AsNoTracking().ToListAsync();
            remaining.Count.ShouldBe(2);
            remaining.ShouldContain(s => s.Status == BackInStockSubscriptionStatus.Active);
            remaining.ShouldContain(s => s.Status == BackInStockSubscriptionStatus.Notified && s.NotifiedAtUtc > now.AddDays(-30));
        }
    }

    [Fact]
    public async Task StoreConfiguration_FinishedRetentionDays_RoundTripsThroughConfigSync()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();

        await using (var db = fixture.CreateDbContext())
        {
            db.MerchelloStores.Add(new MerchelloStoreFactory().CreateStore("default", "Shop", "USD", "US", isDefault: true));
            await db.SaveChangesAsync();
        }

        using var scope = fixture.CreateScope();
        var settingsService = ActivatorUtilities.CreateInstance<MerchelloStoreSettingsService>(scope.ServiceProvider);
        var syncService = ActivatorUtilities.CreateInstance<StoreConfigSyncService>(scope.ServiceProvider);

        var config = await settingsService.GetStoreConfigurationAsync();
        config.AbandonedCheckout.FinishedRetentionDays = 45;
        config.BackInStock.FinishedRetentionDays = 180;
        (await settingsService.SaveStoreConfigurationAsync(config)).Success.ShouldBeTrue();

        var exported = await syncService.ExportAsync();
        exported.StoreSettings.ShouldNotBeNull();
        exported.StoreSettings!.AbandonedCheckout!.FinishedRetentionDays.ShouldBe(45);
        exported.StoreSettings.BackInStock!.FinishedRetentionDays.ShouldBe(180);

        // Change live values, then re-import exported snapshot and verify round-trip
        var modified = await settingsService.GetStoreConfigurationAsync();
        modified.AbandonedCheckout.FinishedRetentionDays = 0;
        modified.BackInStock.FinishedRetentionDays = 0;
        (await settingsService.SaveStoreConfigurationAsync(modified)).Success.ShouldBeTrue();

        var importResult = await syncService.ImportAsync(new ConfigSyncImportRequestDto
        {
            Snapshot = exported,
            DryRun = false
        });
        importResult.Success.ShouldBeTrue(string.Join("; ", importResult.Messages.Select(m => m.Message)));

        var afterImport = await settingsService.GetStoreConfigurationAsync();
        afterImport.AbandonedCheckout.FinishedRetentionDays.ShouldBe(45);
        afterImport.BackInStock.FinishedRetentionDays.ShouldBe(180);
    }

    private static AbandonedCheckout CreateCheckout(AbandonedCheckoutStatus status, DateTime timestampUtc) => new()
    {
        Id = Guid.NewGuid(),
        Email = $"{Guid.NewGuid():N}@example.com",
        CustomerName = "Test Buyer",
        Status = status,
        BasketTotal = 50m,
        CurrencyCode = "USD",
        CurrencySymbol = "$",
        ItemCount = 1,
        DateCreated = timestampUtc,
        LastActivityUtc = timestampUtc,
        DateAbandoned = timestampUtc,
        DateExpired = status == AbandonedCheckoutStatus.Expired ? timestampUtc : null,
        DateConverted = status == AbandonedCheckoutStatus.Converted ? timestampUtc : null
    };

    private static BackInStockSubscription CreateSubscription(
        Guid productRootId,
        Guid productId,
        BackInStockSubscriptionStatus status,
        DateTime timestampUtc) => new()
    {
        Id = Guid.NewGuid(),
        ProductRootId = productRootId,
        ProductId = productId,
        Email = $"{Guid.NewGuid():N}@example.com",
        NormalizedEmail = $"{Guid.NewGuid():N}@example.com",
        Status = status,
        DateCreatedUtc = timestampUtc,
        NotifiedAtUtc = status == BackInStockSubscriptionStatus.Notified ? timestampUtc : null,
        UnsubscribedAtUtc = status == BackInStockSubscriptionStatus.Unsubscribed ? timestampUtc : null,
        ExpiredAtUtc = status == BackInStockSubscriptionStatus.Expired ? timestampUtc : null
    };
}
