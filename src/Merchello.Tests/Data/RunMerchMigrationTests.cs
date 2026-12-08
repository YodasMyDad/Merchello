using Merchello.Core.Data.Handlers;
using Merchello.Core.Data.Interfaces;
using Merchello.Core.Upgrade.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Xunit;

namespace Merchello.Tests.Data;

public class RunMerchMigrationTests
{
    [Fact]
    public async Task HandleAsync_WhenRuntimeLevelIsNotRun_DoesNotRunMigrations()
    {
        var migrationProvider = CreateMigrationProvider("Microsoft.Data.SqlClient");
        var logger = new Mock<ILogger<RunMerchMigration>>();
        var sut = CreateSut(
            [migrationProvider.Object],
            providerName: "Microsoft.Data.SqlClient",
            runtimeLevel: RuntimeLevel.Install,
            logger);

        await sut.HandleAsync(new UmbracoApplicationStartedNotification(false), CancellationToken.None);

        migrationProvider.Verify(x => x.MigrateAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task HandleAsync_WhenRuntimeLevelIsRun_AndProviderMatches_RunsMigrations()
    {
        var migrationProvider = CreateMigrationProvider("Microsoft.Data.SqlClient");
        var logger = new Mock<ILogger<RunMerchMigration>>();
        var sut = CreateSut(
            [migrationProvider.Object],
            providerName: "Microsoft.Data.SqlClient",
            runtimeLevel: RuntimeLevel.Run,
            logger);

        await sut.HandleAsync(new UmbracoApplicationStartedNotification(false), CancellationToken.None);

        migrationProvider.Verify(x => x.MigrateAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task HandleAsync_WhenRuntimeLevelIsRun_AndSqliteProviderNameVaries_RunsMigrations()
    {
        var migrationProvider = CreateMigrationProvider("Microsoft.Data.Sqlite");
        var logger = new Mock<ILogger<RunMerchMigration>>();
        var sut = CreateSut(
            [migrationProvider.Object],
            providerName: "Microsoft.Data.SQLite",
            runtimeLevel: RuntimeLevel.Run,
            logger);

        await sut.HandleAsync(new UmbracoApplicationStartedNotification(false), CancellationToken.None);

        migrationProvider.Verify(x => x.MigrateAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task HandleAsync_WhenRuntimeLevelIsRun_AndProviderDoesNotMatch_DoesNotRunMigrations()
    {
        var migrationProvider = CreateMigrationProvider("Microsoft.Data.Sqlite");
        var logger = new Mock<ILogger<RunMerchMigration>>();
        var sut = CreateSut(
            [migrationProvider.Object],
            providerName: "Some.Other.Provider",
            runtimeLevel: RuntimeLevel.Run,
            logger);

        await sut.HandleAsync(new UmbracoApplicationStartedNotification(false), CancellationToken.None);

        migrationProvider.Verify(x => x.MigrateAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task HandleAsync_WhenV1MigrationsPresentBeforeMigrate_RecordsV1UpgradeDetected()
    {
        var migrationProvider = CreateMigrationProvider(
            "Microsoft.Data.Sqlite",
            ["20260220140323_Initial", "20260310073228_AddAutoDiscountConfigToProductFeed"]);
        var upgradeStateStore = new Mock<IUpgradeStateStore>();
        var logger = new Mock<ILogger<RunMerchMigration>>();
        var sut = CreateSut(
            [migrationProvider.Object],
            providerName: "Microsoft.Data.Sqlite",
            runtimeLevel: RuntimeLevel.Run,
            logger,
            upgradeStateStore.Object);

        await sut.HandleAsync(new UmbracoApplicationStartedNotification(false), CancellationToken.None);

        upgradeStateStore.Verify(
            x => x.RecordV1UpgradeDetected(It.Is<IReadOnlyList<string>>(m => m.Count == 2)),
            Times.Once);
        migrationProvider.Verify(x => x.MigrateAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task HandleAsync_WhenFreshInstallHasNoAppliedMigrations_DoesNotRecordV1Upgrade()
    {
        var migrationProvider = CreateMigrationProvider("Microsoft.Data.Sqlite", []);
        var upgradeStateStore = new Mock<IUpgradeStateStore>();
        var logger = new Mock<ILogger<RunMerchMigration>>();
        var sut = CreateSut(
            [migrationProvider.Object],
            providerName: "Microsoft.Data.Sqlite",
            runtimeLevel: RuntimeLevel.Run,
            logger,
            upgradeStateStore.Object);

        await sut.HandleAsync(new UmbracoApplicationStartedNotification(false), CancellationToken.None);

        upgradeStateStore.Verify(
            x => x.RecordV1UpgradeDetected(It.IsAny<IReadOnlyList<string>>()),
            Times.Never);
        upgradeStateStore.Verify(x => x.RecordFreshV2Install(), Times.Once);
        migrationProvider.Verify(x => x.MigrateAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    private static RunMerchMigration CreateSut(
        IEnumerable<IMerchelloMigrationProvider> migrationProviders,
        string? providerName,
        RuntimeLevel runtimeLevel,
        Mock<ILogger<RunMerchMigration>> logger,
        IUpgradeStateStore? upgradeStateStore = null)
    {
        var connectionStrings = new Mock<IOptionsMonitor<ConnectionStrings>>();
        connectionStrings.SetupGet(x => x.CurrentValue).Returns(new ConnectionStrings
        {
            ProviderName = providerName
        });

        var runtimeState = new Mock<IRuntimeState>();
        runtimeState.SetupGet(x => x.Level).Returns(runtimeLevel);

        return new RunMerchMigration(
            migrationProviders,
            connectionStrings.Object,
            runtimeState.Object,
            logger.Object,
            upgradeStateStore);
    }

    private static Mock<IMerchelloMigrationProvider> CreateMigrationProvider(
        string providerName,
        IReadOnlyList<string>? appliedMigrations = null)
    {
        var provider = new Mock<IMerchelloMigrationProvider>();
        provider.SetupGet(x => x.ProviderName).Returns(providerName);
        provider.Setup(x => x.GetAppliedMigrationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(appliedMigrations ?? []);
        provider.Setup(x => x.MigrateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        return provider;
    }
}
