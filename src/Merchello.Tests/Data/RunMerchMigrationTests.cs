using Merchello.Core.Data;
using Merchello.Core.Data.Handlers;
using Merchello.Core.Data.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Sqlite;
using Merchello.Core.Upgrade.Services;
using Merchello.Core.Upgrade.Services.Interfaces;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Scoping;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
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

    [Fact]
    public async Task HandleAsync_WhenTheHistoryCannotBeRead_ChangesNothingUntilItCan()
    {
        var migrationProvider = CreateMigrationProvider("Microsoft.Data.Sqlite", V1Migrations);
        migrationProvider.SetupSequence(x => x.GetAppliedMigrationsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("history"))
            .ReturnsAsync(V1Migrations);
        var upgradeStateStore = new Mock<IUpgradeStateStore>();
        var startupState = new MerchelloStartupState();
        var sut = CreateSut(
            [migrationProvider.Object],
            providerName: "Microsoft.Data.Sqlite",
            runtimeLevel: RuntimeLevel.Run,
            new Mock<ILogger<RunMerchMigration>>(),
            upgradeStateStore.Object,
            startupState);

        await sut.HandleAsync(new UmbracoApplicationStartingNotification(RuntimeLevel.Run, false), CancellationToken.None);

        migrationProvider.Verify(x => x.MigrateAsync(It.IsAny<CancellationToken>()), Times.Never);
        startupState.MigrationFailed.ShouldBeTrue();

        await sut.HandleAsync(new UmbracoApplicationStartedNotification(false), CancellationToken.None);

        upgradeStateStore.Verify(x => x.RecordV1UpgradeDetected(V1Migrations), Times.Once);
        migrationProvider.Verify(x => x.MigrateAsync(It.IsAny<CancellationToken>()), Times.Once);
        startupState.MigrationCompleted.ShouldBeTrue();
    }

    [Fact]
    public async Task HandleAsync_WhenTheDetectedUpgradeCannotBeSaved_ChangesNothingUntilItCan()
    {
        var values = new Dictionary<string, string>();
        var isBroken = true;
        var keyValueService = new Mock<IKeyValueService>();
        keyValueService.Setup(x => x.GetValue(It.IsAny<string>())).Returns((string key) => values.GetValueOrDefault(key));
        keyValueService.Setup(x => x.SetValue(It.IsAny<string>(), It.IsAny<string>())).Callback((string key, string value) =>
        {
            if (isBroken)
            {
                throw new TimeoutException("umbracoKeyValue");
            }

            values[key] = value;
        });
        var upgradeStateStore = new UpgradeStateStore(keyValueService.Object, NullLogger<UpgradeStateStore>.Instance);
        var migrationProvider = CreateMigrationProvider("Microsoft.Data.Sqlite", V1Migrations);
        var startupState = new MerchelloStartupState();
        var sut = CreateSut(
            [migrationProvider.Object],
            providerName: "Microsoft.Data.Sqlite",
            runtimeLevel: RuntimeLevel.Run,
            new Mock<ILogger<RunMerchMigration>>(),
            upgradeStateStore,
            startupState);

        await sut.HandleAsync(new UmbracoApplicationStartingNotification(RuntimeLevel.Run, false), CancellationToken.None);

        migrationProvider.Verify(x => x.MigrateAsync(It.IsAny<CancellationToken>()), Times.Never);
        startupState.MigrationFailed.ShouldBeTrue();

        isBroken = false;
        await sut.HandleAsync(new UmbracoApplicationStartedNotification(false), CancellationToken.None);

        migrationProvider.Verify(x => x.MigrateAsync(It.IsAny<CancellationToken>()), Times.Once);
        upgradeStateStore.IsLegacyUnpaidInvoiceExpirationPaused().ShouldBeTrue();
        upgradeStateStore.GetState().SourceMigrations.ShouldBe(V1Migrations);
    }

    /// <summary>
    /// The migrations of an earlier start stopped halfway and the flag is not there. The rows tell an upgrade from a new site.
    /// After only the v1 migrations a v1 site and a new site have the same history, so there too the rows decide.
    /// </summary>
    [Theory]
    [InlineData(LastV1Migration, 2, null)]
    [InlineData(LastV1Migration, 2, "merchelloStores")]
    [InlineData(LastV1Migration, 2, "merchelloProductRoots")]
    [InlineData(LastV1Migration, 2, "merchelloWarehouses")]
    [InlineData(LastV1Migration, 2, "merchelloSuppliers")]
    [InlineData(LastV1Migration, 2, "merchelloInvoices")]
    [InlineData(LastV1Migration, 2, "merchelloCustomers")]
    [InlineData(LastV1Migration, 2, "merchelloTaxGroups")]
    [InlineData(LastV1Migration, 2, "merchelloProviderConfigurations")]
    [InlineData(LastV1Migration, 2, "merchelloEmailConfigurations")]
    [InlineData(LastV1Migration, 2, "merchelloDiscounts")]
    [InlineData("AddStoreModeAndSetupSettings", 4, null)]
    [InlineData("AddStoreModeAndSetupSettings", 4, "merchelloWarehouses")]
    public async Task HandleAsync_WhenAnEarlierStartStoppedHalfway_TheDataShowsWhetherItIsAnUpgrade(
        string lastMigration,
        int migrationCount,
        string? tableWithData)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new MerchelloDbContext(new DbContextOptionsBuilder<MerchelloDbContext>()
            .UseSqlite(connection, x => x.MigrationsAssembly(typeof(SqliteMigrationProvider).Assembly.FullName))
            .Options);
        await db.GetService<IMigrator>().MigrateAsync(lastMigration);
        await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
        if (tableWithData is not null)
        {
            await db.Database.ExecuteSqlRawAsync(await CreateInsertAsync(connection, tableWithData));
        }

        var applied = (await db.Database.GetAppliedMigrationsAsync()).ToList();
        applied.Count.ShouldBe(migrationCount);
        var scope = new Mock<IEFCoreScope<MerchelloDbContext>>();
        scope.Setup(x => x.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<bool>>>()))
            .Returns((Func<MerchelloDbContext, Task<bool>> read) => read(db));
        var scopeProvider = new Mock<IEFCoreScopeProvider<MerchelloDbContext>>();
        scopeProvider.Setup(x => x.CreateScope(It.IsAny<RepositoryCacheMode>(), It.IsAny<bool?>())).Returns(scope.Object);
        var upgradeStateStore = new Mock<IUpgradeStateStore>();
        var migrationProvider = CreateMigrationProvider("Microsoft.Data.Sqlite", applied);
        var sut = CreateSut(
            [migrationProvider.Object],
            providerName: "Microsoft.Data.Sqlite",
            runtimeLevel: RuntimeLevel.Run,
            new Mock<ILogger<RunMerchMigration>>(),
            upgradeStateStore.Object,
            scopeProvider: scopeProvider.Object);

        await sut.HandleAsync(new UmbracoApplicationStartingNotification(RuntimeLevel.Run, false), CancellationToken.None);

        migrationProvider.Verify(x => x.MigrateAsync(It.IsAny<CancellationToken>()), Times.Once);
        upgradeStateStore.Verify(
            x => x.RecordV1UpgradeDetected(It.IsAny<IReadOnlyList<string>>()),
            tableWithData is null ? Times.Never : Times.Once);
        upgradeStateStore.Verify(x => x.RecordFreshV2Install(), tableWithData is null ? Times.Once : Times.Never);
    }

    [Theory]
    [InlineData("20261206141950_AddUcpProtocolSessionsAndIdempotency")]
    [InlineData("20261206141954_AddUcpProtocolSessionsAndIdempotency")]
    public async Task HandleAsync_WhenTheSiteAlreadyRanOnV2_IsNotPausedAgain(string lastMigrationOfV200)
    {
        // Merchello 2.0.0 kept no flags, so a site that upgraded long ago looks like this. It has a store: no data check.
        var migrationProvider = CreateMigrationProvider(
            "Microsoft.Data.Sqlite",
            [.. V1Migrations, "20261205092420_AuditSchemaHardening", lastMigrationOfV200]);
        var upgradeStateStore = new Mock<IUpgradeStateStore>();
        var sut = CreateSut(
            [migrationProvider.Object],
            providerName: "Microsoft.Data.Sqlite",
            runtimeLevel: RuntimeLevel.Run,
            new Mock<ILogger<RunMerchMigration>>(),
            upgradeStateStore.Object);

        await sut.HandleAsync(new UmbracoApplicationStartingNotification(RuntimeLevel.Run, false), CancellationToken.None);

        migrationProvider.Verify(x => x.MigrateAsync(It.IsAny<CancellationToken>()), Times.Once);
        upgradeStateStore.VerifyNoOtherCalls();
    }

    private const string LastV1Migration = "AddAutoDiscountConfigToProductFeed";

    private static readonly string[] V1Migrations =
        ["20260220140323_Initial", "20260310073228_AddAutoDiscountConfigToProductFeed"];

    /// <summary>An INSERT with an empty value for every column that must have one. The model is ahead of this schema.</summary>
    private static async Task<string> CreateInsertAsync(SqliteConnection connection, string table)
    {
        var columns = new List<string>();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT name FROM pragma_table_info('{table}') WHERE \"notnull\" = 1 AND dflt_value IS NULL;";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            columns.Add(reader.GetString(0));
        }

        return $"INSERT INTO {table} ({string.Join(", ", columns)}) VALUES ({string.Join(", ", columns.Select(_ => "''"))});";
    }

    private static RunMerchMigration CreateSut(
        IEnumerable<IMerchelloMigrationProvider> migrationProviders,
        string? providerName,
        RuntimeLevel runtimeLevel,
        Mock<ILogger<RunMerchMigration>> logger,
        IUpgradeStateStore? upgradeStateStore = null,
        IMerchelloStartupState? startupState = null,
        TimeSpan? migrationTimeout = null,
        IEFCoreScopeProvider<MerchelloDbContext>? scopeProvider = null)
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
                startupState,
                scopeProvider);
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
