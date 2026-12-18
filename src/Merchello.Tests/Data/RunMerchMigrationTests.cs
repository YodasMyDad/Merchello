using Merchello.Core.Data.Handlers;
using Merchello.Core.Data.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Upgrade.Services.Interfaces;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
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

    [Fact]
    public async Task HandleAsync_OnStartingNotification_RunsMigrationsBeforeStartedAndMarksCompleted()
    {
        var migrationProvider = CreateMigrationProvider("Microsoft.Data.Sqlite", []);
        var logger = new Mock<ILogger<RunMerchMigration>>();
        var startupState = new MerchelloStartupState();
        var sut = CreateSut(
            [migrationProvider.Object],
            providerName: "Microsoft.Data.Sqlite",
            runtimeLevel: RuntimeLevel.Run,
            logger,
            startupState: startupState);

        await sut.HandleAsync(new UmbracoApplicationStartingNotification(RuntimeLevel.Run, false), CancellationToken.None);

        startupState.MigrationCompleted.ShouldBeTrue();
        startupState.MigrationFailed.ShouldBeFalse();
        startupState.IsMigrating.ShouldBeFalse();
        startupState.IsStepCompleted(RunMerchMigration.StepName).ShouldBeTrue();
        migrationProvider.Verify(x => x.MigrateAsync(It.IsAny<CancellationToken>()), Times.Once);

        // Subsequent UmbracoApplicationStartedNotification is a no-op once Starting succeeded.
        await sut.HandleAsync(new UmbracoApplicationStartedNotification(false), CancellationToken.None);
        migrationProvider.Verify(x => x.MigrateAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task HandleAsync_OnStartingNotification_WhenNotificationLevelIsInstall_DoesNotRunMigrations()
    {
        var migrationProvider = CreateMigrationProvider("Microsoft.Data.Sqlite", []);
        var logger = new Mock<ILogger<RunMerchMigration>>();
        var startupState = new MerchelloStartupState();
        var sut = CreateSut(
            [migrationProvider.Object],
            providerName: "Microsoft.Data.Sqlite",
            runtimeLevel: RuntimeLevel.Run,
            logger,
            startupState: startupState);

        await sut.HandleAsync(new UmbracoApplicationStartingNotification(RuntimeLevel.Install, false), CancellationToken.None);

        migrationProvider.Verify(x => x.MigrateAsync(It.IsAny<CancellationToken>()), Times.Never);
        startupState.IsStepCompleted(RunMerchMigration.StepName).ShouldBeFalse();
    }

    [Fact]
    public async Task HandleAsync_WhenMigrateAsyncThrows_DoesNotThrow_LogsError_AndAllowsRetryOnStarted()
    {
        var attempts = 0;
        var migrationProvider = new Mock<IMerchelloMigrationProvider>();
        migrationProvider.SetupGet(x => x.ProviderName).Returns("Microsoft.Data.Sqlite");
        migrationProvider.Setup(x => x.GetAppliedMigrationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        migrationProvider.Setup(x => x.MigrateAsync(It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                attempts++;
                if (attempts == 1)
                {
                    return Task.FromException(new InvalidOperationException("Simulated migration failure"));
                }

                return Task.CompletedTask;
            });

        var logger = new Mock<ILogger<RunMerchMigration>>();
        var startupState = new MerchelloStartupState();
        var sut = CreateSut(
            [migrationProvider.Object],
            providerName: "Microsoft.Data.Sqlite",
            runtimeLevel: RuntimeLevel.Run,
            logger,
            startupState: startupState);

        // Starting pass fails without throwing so subsequent startup steps are never skipped.
        await Should.NotThrowAsync(() =>
            sut.HandleAsync(new UmbracoApplicationStartingNotification(RuntimeLevel.Run, false), CancellationToken.None));

        startupState.MigrationFailed.ShouldBeTrue();
        startupState.MigrationCompleted.ShouldBeFalse();
        startupState.IsMigrating.ShouldBeFalse();
        startupState.IsStepCompleted(RunMerchMigration.StepName).ShouldBeFalse();

        // Retry pass on UmbracoApplicationStartedNotification recovers cleanly.
        await sut.HandleAsync(new UmbracoApplicationStartedNotification(false), CancellationToken.None);

        startupState.MigrationFailed.ShouldBeFalse();
        startupState.MigrationCompleted.ShouldBeTrue();
        startupState.IsStepCompleted(RunMerchMigration.StepName).ShouldBeTrue();
        attempts.ShouldBe(2);
    }

    [Fact]
    public async Task HandleAsync_WhenMigrateAsyncHangsPastTimeout_TimesOutWithoutThrowingAndMarksFailed()
    {
        var migrationProvider = new Mock<IMerchelloMigrationProvider>();
        migrationProvider.SetupGet(x => x.ProviderName).Returns("Microsoft.Data.Sqlite");
        migrationProvider.Setup(x => x.GetAppliedMigrationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        migrationProvider.Setup(x => x.MigrateAsync(It.IsAny<CancellationToken>()))
            .Returns(async () => await Task.Delay(TimeSpan.FromSeconds(10)));

        var logger = new Mock<ILogger<RunMerchMigration>>();
        var startupState = new MerchelloStartupState();
        var sut = CreateSut(
            [migrationProvider.Object],
            providerName: "Microsoft.Data.Sqlite",
            runtimeLevel: RuntimeLevel.Run,
            logger,
            startupState: startupState,
            migrationTimeout: TimeSpan.FromMilliseconds(100));

        await Should.NotThrowAsync(() =>
            sut.HandleAsync(new UmbracoApplicationStartingNotification(RuntimeLevel.Run, false), CancellationToken.None));

        startupState.MigrationFailed.ShouldBeTrue();
        startupState.IsMigrating.ShouldBeFalse();
        startupState.IsStepCompleted(RunMerchMigration.StepName).ShouldBeFalse();
    }

    [Fact]
    public async Task HandleAsync_WhenTransientSqliteLockOccurs_RetriesAndSucceeds()
    {
        var attempts = 0;
        var migrationProvider = new Mock<IMerchelloMigrationProvider>();
        migrationProvider.SetupGet(x => x.ProviderName).Returns("Microsoft.Data.Sqlite");
        migrationProvider.Setup(x => x.GetAppliedMigrationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        migrationProvider.Setup(x => x.MigrateAsync(It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                attempts++;
                if (attempts == 1)
                {
                    return Task.FromException(new SqliteException("SQLite Error 5: 'database is locked'.", 5));
                }

                return Task.CompletedTask;
            });

        var logger = new Mock<ILogger<RunMerchMigration>>();
        var startupState = new MerchelloStartupState();
        var sut = CreateSut(
            [migrationProvider.Object],
            providerName: "Microsoft.Data.Sqlite",
            runtimeLevel: RuntimeLevel.Run,
            logger,
            startupState: startupState);

        await sut.HandleAsync(new UmbracoApplicationStartingNotification(RuntimeLevel.Run, false), CancellationToken.None);

        attempts.ShouldBe(2);
        startupState.MigrationCompleted.ShouldBeTrue();
        startupState.MigrationFailed.ShouldBeFalse();
    }

    private static RunMerchMigration CreateSut(
        IEnumerable<IMerchelloMigrationProvider> migrationProviders,
        string? providerName,
        RuntimeLevel runtimeLevel,
        Mock<ILogger<RunMerchMigration>> logger,
        IUpgradeStateStore? upgradeStateStore = null,
        IMerchelloStartupState? startupState = null,
        TimeSpan? migrationTimeout = null)
    {
        var connectionStrings = new Mock<IOptionsMonitor<ConnectionStrings>>();
        connectionStrings.SetupGet(x => x.CurrentValue).Returns(new ConnectionStrings
        {
            ProviderName = providerName
        });

        var runtimeState = new Mock<IRuntimeState>();
        runtimeState.SetupGet(x => x.Level).Returns(runtimeLevel);

        return migrationTimeout.HasValue
            ? new RunMerchMigration(
                migrationProviders,
                connectionStrings.Object,
                runtimeState.Object,
                logger.Object,
                upgradeStateStore,
                startupState,
                migrationTimeout.Value)
            : new RunMerchMigration(
                migrationProviders,
                connectionStrings.Object,
                runtimeState.Object,
                logger.Object,
                upgradeStateStore,
                startupState);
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
