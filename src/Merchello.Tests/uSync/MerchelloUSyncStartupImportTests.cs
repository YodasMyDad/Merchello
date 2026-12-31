using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.Data;
using Merchello.Core.Data.Handlers;
using Merchello.Core.Data.Interfaces;
using Merchello.Core.HealthChecks;
using Merchello.Core.Returns.Factories;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Upgrade.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Testing.Builders;
using Merchello.Tests.ConfigSync;
using Merchello.Tests.TestInfrastructure;
using Merchello.uSync.Handlers;
using Merchello.uSync.HealthChecks;
using Merchello.uSync.Models;
using Merchello.uSync.Services;
using Merchello.uSync.Services.Interfaces;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using uSync.BackOffice;
using uSync.BackOffice.Configuration;
using Xunit;
using File = System.IO.File;

namespace Merchello.Tests.uSync;

/// <summary>
/// An import at start-up must never overwrite store settings by itself, for example after an upgrade. The files are real
/// ones of release 2.14.2.
/// </summary>
public sealed class MerchelloUSyncStartupImportTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private const string ChangedInBackoffice = "Changed in the Backoffice";
    private const string SettingName = "Merchello:uSync:ImportAtStartup";

    private readonly ServiceTestFixture _fixture;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"merchello-usync-{Guid.NewGuid():N}");
    private readonly MerchelloUSyncOptions _options = new() { FolderPath = "config" };
    private readonly uSyncSettings _uSyncSettings = new();
    private readonly MerchelloStartupState _startupState = new();
    private readonly Mock<IKeyValueService> _keyValueService = new();
    private readonly Mock<ILongRunningOperationService> _operations = new();
    private readonly Mock<ILogger<MerchelloUSyncLifecycleHandler>> _logger = new();
    private readonly ServiceProvider _services;

    public MerchelloUSyncStartupImportTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        Directory.CreateDirectory(Folder);
        foreach (var file in Directory.GetFiles(ReleasedConfigFiles.GetFolder("windows"), "uk.*"))
        {
            File.Copy(file, Path.Combine(Folder, Path.GetFileName(file)));
        }

        var environment = new Mock<IWebHostEnvironment>();
        environment.SetupGet(x => x.ContentRootPath).Returns(_root);
        var uSyncConfig = new Mock<ISyncConfigService>();
        uSyncConfig.SetupGet(x => x.Settings).Returns(_uSyncSettings);
        SetFirstBoot(false);
        SetStartupOperation(isRunning: false);

        _services = new ServiceCollection()
            .AddSingleton(_keyValueService.Object)
            .AddSingleton(_operations.Object)
            .AddSingleton(uSyncConfig.Object)
            .AddSingleton(Options.Create(_options))
            .AddSingleton<IMerchelloStartupState>(_startupState)
            .AddSingleton(_logger.Object)
            .AddSingleton<ILogger<MerchelloUSyncHealthCheck>>(NullLogger<MerchelloUSyncHealthCheck>.Instance)
            .AddSingleton<MerchelloUSyncImportStatus>()
            .AddTransient<MerchelloUSyncLifecycleHandler>()
            .AddScoped<MerchelloUSyncHealthCheck>()
            .AddScoped(_ => new MerchelloUSyncSetupDetector(_fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>()))
            .AddScoped<IMerchelloUSyncService>(_ => new MerchelloUSyncService(
                new StoreConfigSyncService(
                    _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                    _fixture.GetService<IStoreContext>(),
                    _fixture.GetService<ICacheService>()),
                _fixture.GetService<IMerchelloMultiStoreService>(),
                _fixture.GetService<IStoreContext>(),
                environment.Object,
                Options.Create(_options)))
            .BuildServiceProvider();
    }

    private string Folder => Path.Combine(_root, "config");

    public void Dispose()
    {
        _services.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task EveryStart_AfterAnUpgrade_LeavesChangedSettingsAlone_AndSaysSo()
    {
        await AddChangedStoreAsync();

        await StartSiteAsync();

        (await GetStoreAsync())!.DisplayName.ShouldBe(ChangedInBackoffice);
        VerifyLogged(LogLevel.Warning, "were not imported at start-up", SettingName, "Settings > uSync", "uk.json");
        VerifyNoErrorLogged();
        var health = await RunHealthCheckAsync();
        health.Status.ShouldBe(HealthCheckStatus.Warning);
        health.AffectedCount.ShouldBe(1);
        health.Summary.ShouldContain("were not imported at start-up");
        health.Summary.ShouldContain(SettingName);

        // The Import button still works, and then there is nothing left to say.
        var actions = await ImportAsync();

        actions.Single().Success.ShouldBeTrue();
        (await GetStoreAsync())!.DisplayName.ShouldNotBe(ChangedInBackoffice);
        (await RunHealthCheckAsync()).Status.ShouldBe(HealthCheckStatus.Success);
    }

    [Fact]
    public async Task EveryStart_WithTheSettingOn_Imports()
    {
        await AddChangedStoreAsync();
        _options.ImportAtStartup = true;

        await StartSiteAsync();

        (await GetStoreAsync())!.DisplayName.ShouldNotBe(ChangedInBackoffice);
        VerifyLogged(LogLevel.Warning, times: 0);
        (await RunHealthCheckAsync()).Status.ShouldBe(HealthCheckStatus.Success);
    }

    [Fact]
    public async Task EveryStart_WithoutAStoreButWithTwoWarehouses_ImportsSimpleMode_AndLogsAWarning()
    {
        await AddAsync(db => db.Warehouses.AddRange(new Warehouse { Name = "A" }, new Warehouse { Name = "B" }));
        _options.ImportAtStartup = true;

        await StartSiteAsync();

        (await GetStoreAsync())!.StoreMode.ShouldBe(StoreMode.Simple);
        (await RunHealthCheckAsync()).Status.ShouldBe(HealthCheckStatus.Success);
        VerifyLogged(LogLevel.Warning, "uk.json", "2 warehouses", "Advanced Mode");
        VerifyNoErrorLogged();
    }

    [Fact]
    public async Task EveryStart_SaysNothingWhenTheFilesAreTheSameAsTheDatabase()
    {
        await AddChangedStoreAsync();
        _services.GetRequiredService<MerchelloUSyncImportStatus>().MarkStarted();
        _startupState.MarkMigrationSucceeded();
        await ImportAsync();

        await StartSiteAsync();

        VerifyLogged(LogLevel.Warning, times: 0);
        (await RunHealthCheckAsync()).Status.ShouldBe(HealthCheckStatus.Success);
    }

    [Fact]
    public async Task EveryStart_WithADamagedFile_LeavesTheSettingsAlone_AndTheHealthCheckShowsTheFile()
    {
        await AddChangedStoreAsync();
        await File.AppendAllTextAsync(Path.Combine(Folder, "uk.json"), "x");

        await StartSiteAsync();

        (await GetStoreAsync())!.DisplayName.ShouldBe(ChangedInBackoffice);
        VerifyLogged(LogLevel.Warning, "uk.json");
        VerifyNoErrorLogged();
        var health = await RunHealthCheckAsync();
        health.Status.ShouldBe(HealthCheckStatus.Error);
        health.Summary.ShouldContain("uk.json");
    }

    [Fact]
    public async Task FirstBoot_OfANewSite_Imports()
    {
        // Merchello adds these to a new site before the files are imported.
        await AddAsync(db => db.ReturnReasons.AddRange(new ReturnFactory().CreateDefaultReturnReasons()));
        SetFirstBoot(true);

        await StartSiteAsync();

        (await GetStoreAsync())!.StoreKey.ShouldBe("uk");
        VerifyLogged(LogLevel.Warning, times: 0);
        (await RunHealthCheckAsync()).Status.ShouldBe(HealthCheckStatus.Success);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstBoot_WhenUSyncIsAddedToAnExistingShop_LeavesTheSettingsAlone_AndSaysSo(bool isSettingOn)
    {
        await AddChangedStoreAsync();
        SetFirstBoot(true);
        _options.ImportAtStartup = isSettingOn;

        await StartSiteAsync();

        (await GetStoreAsync())!.DisplayName.ShouldBe(ChangedInBackoffice);
        VerifyLogged(LogLevel.Warning, "first boot did not import them", "already in use", "Settings > uSync", "uk.json");
        VerifyNoErrorLogged();
        var health = await RunHealthCheckAsync();
        health.Status.ShouldBe(HealthCheckStatus.Warning);
        health.Summary.ShouldContain("first boot did not import them");
    }

    [Theory]
    [InlineData("tax group")]
    [InlineData("warehouse")]
    [InlineData("changed return reason")]
    public async Task FirstBoot_WithoutStoreSettingsButInUse_ImportsNothing(string inUseBy)
    {
        var reasons = new ReturnFactory().CreateDefaultReturnReasons();
        if (inUseBy == "changed return reason")
        {
            reasons[0].Description = "Our own text";
        }

        await AddAsync(db =>
        {
            db.ReturnReasons.AddRange(reasons);
            if (inUseBy == "tax group")
            {
                db.TaxGroups.Add(new Merchello.Core.Accounting.Models.TaxGroup { Name = "Standard", TaxPercentage = 20m });
            }
        });
        if (inUseBy == "warehouse")
        {
            var data = _fixture.CreateDataBuilder();
            data.CreateWarehouse();
            await data.SaveChangesAsync();
        }

        SetFirstBoot(true);

        await StartSiteAsync();

        (await GetStoreAsync()).ShouldBeNull();
        VerifyLogged(LogLevel.Warning, "first boot did not import them");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task BackgroundStart_ThatEndsAfterTheSiteHasStarted_IsStillAStartupImport(bool isBackgroundStartup, bool isBackgroundMode)
    {
        await AddChangedStoreAsync();
        await StartSiteAsync(importDuringStart: false);
        _uSyncSettings.BackgroundStartup = isBackgroundStartup;
        _uSyncSettings.ProcessingMode = isBackgroundMode ? SyncProcessingMode.Background : SyncProcessingMode.Normal;
        SetStartupOperation(isRunning: true);

        await ImportAsync();

        (await GetStoreAsync())!.DisplayName.ShouldBe(ChangedInBackoffice);
        VerifyLogged(LogLevel.Warning, "were not imported at start-up");

        SetStartupOperation(isRunning: false);
        await ImportAsync();

        (await GetStoreAsync())!.DisplayName.ShouldNotBe(ChangedInBackoffice);
    }

    [Fact]
    public async Task BackgroundStart_ThatCannotBeRecognised_OverwritesNothing()
    {
        await AddChangedStoreAsync();
        await StartSiteAsync(importDuringStart: false);
        _uSyncSettings.BackgroundStartup = true;
        _operations
            .Setup(x => x.GetByTypeAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<LongRunningOperationStatus[]>()))
            .ThrowsAsync(new InvalidOperationException());

        await ImportAsync();

        (await GetStoreAsync())!.DisplayName.ShouldBe(ChangedInBackoffice);
    }

    [Fact]
    public async Task Start_IsHandledOnce_AlsoAfterARestartInTheSameProcess()
    {
        await AddChangedStoreAsync();
        await StartSiteAsync();
        await CreateHandler().HandleAsync(new UmbracoApplicationStartedNotification(false), CancellationToken.None);
        VerifyLogged(LogLevel.Warning, times: 1);

        await StartSiteAsync();

        VerifyLogged(LogLevel.Warning, times: 2);
        (await GetStoreAsync())!.DisplayName.ShouldBe(ChangedInBackoffice);
    }

    [Fact]
    public async Task Start_WithoutAnImportOfUSync_DoesNothing()
    {
        await AddChangedStoreAsync();
        _options.ImportAtStartup = true;

        await StartSiteAsync(importDuringStart: false);

        (await GetStoreAsync())!.DisplayName.ShouldBe(ChangedInBackoffice);
        VerifyLogged(LogLevel.Warning, times: 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Start_WithoutDatabaseTables_IsAnErrorOnlyWhenTheFilesWereWanted(bool isSettingOn)
    {
        _options.ImportAtStartup = isSettingOn;

        await StartSiteAsync(isMigrated: false);

        VerifyLogged(LogLevel.Error, times: isSettingOn ? 1 : 0);
        _services.GetRequiredService<MerchelloUSyncImportStatus>().LastFailures.Count.ShouldBe(isSettingOn ? 1 : 0);
    }

    /// <summary>
    /// The migration fails in both start-up passes, and <see cref="StartupRecoveryJob"/> makes the tables later. The files
    /// must be imported then, and once: a second import would overwrite what somebody changed in the meantime.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Start_WithoutDatabaseTables_ImportsWhenARepeatedMigrationSucceeds(bool isFirstBoot, bool isSettingOn)
    {
        SetFirstBoot(isFirstBoot);
        _options.ImportAtStartup = isSettingOn;
        await StartSiteAsync(isMigrated: false);
        (await GetStoreAsync()).ShouldBeNull();
        (await RunHealthCheckAsync()).Summary.ShouldContain("tries the migration again");

        await RunRecoveryJobAsync(failures: 2);

        (await GetStoreAsync())!.StoreKey.ShouldBe("uk");
        (await RunHealthCheckAsync()).Status.ShouldBe(HealthCheckStatus.Success);

        await AddChangeInBackofficeAsync();
        await CreateHandler().HandleAsync(new UmbracoApplicationStartedNotification(false), CancellationToken.None);

        (await GetStoreAsync())!.DisplayName.ShouldBe(ChangedInBackoffice);
    }

    [Fact]
    public async Task Start_WithoutDatabaseTables_StillLeavesTheSettingsOfAShopAlone_WhenARepeatedMigrationSucceeds()
    {
        await AddChangedStoreAsync();
        await StartSiteAsync(isMigrated: false);

        await RunRecoveryJobAsync(failures: 1);

        (await GetStoreAsync())!.DisplayName.ShouldBe(ChangedInBackoffice);
        VerifyLogged(LogLevel.Warning, "were not imported at start-up");
        VerifyNoErrorLogged();
    }

    /// <summary>Runs the real job, with a migration step that fails first.</summary>
    private async Task RunRecoveryJobAsync(int failures)
    {
        var migration = new Mock<IMerchelloMigrationProvider>();
        migration.SetupGet(x => x.ProviderName).Returns("Microsoft.Data.Sqlite");
        migration.Setup(x => x.GetAppliedMigrationsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        migration.Setup(x => x.MigrateAsync(It.IsAny<CancellationToken>())).Returns(() => failures-- > 0
            ? Task.FromException(new InvalidOperationException("The database cannot be used yet."))
            : Task.CompletedTask);
        var connectionStrings = new Mock<IOptionsMonitor<ConnectionStrings>>();
        connectionStrings.SetupGet(x => x.CurrentValue).Returns(new ConnectionStrings { ProviderName = "Microsoft.Data.Sqlite" });
        var runtimeState = new Mock<IRuntimeState>();
        runtimeState.SetupGet(x => x.Level).Returns(global::Umbraco.Cms.Core.RuntimeLevel.Run);
        await using var services = new ServiceCollection()
            .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
            .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
            .AddSingleton(migration.Object)
            .AddSingleton(connectionStrings.Object)
            .AddSingleton(runtimeState.Object)
            .AddSingleton(new Mock<IUpgradeStateStore>().Object)
            .AddSingleton<IMerchelloStartupState>(_startupState)
            .AddTransient<INotificationAsyncHandler<UmbracoApplicationStartedNotification>, RunMerchMigration>()
            .AddTransient<INotificationAsyncHandler<UmbracoApplicationStartedNotification>>(_ => CreateHandler())
            .BuildServiceProvider();
        using var job = new StartupRecoveryJob(
            services.GetRequiredService<IServiceScopeFactory>(),
            runtimeState.Object,
            _startupState,
            new SeedDataInstallationState(),
            NullLogger<StartupRecoveryJob>.Instance)
        {
            Delay = (_, _) => Task.CompletedTask
        };
        await job.StartAsync(CancellationToken.None);
        await job.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));
        _startupState.MigrationCompleted.ShouldBeTrue();
    }

    private async Task AddChangeInBackofficeAsync()
    {
        await using var db = _fixture.CreateDbContext();
        (await db.MerchelloStores.SingleAsync()).DisplayName = ChangedInBackoffice;
        await db.SaveChangesAsync();
    }

    /// <summary>Sends the notifications of a start in the order of Umbraco and uSync, each to a new handler as Umbraco does.</summary>
    private async Task StartSiteAsync(bool importDuringStart = true, bool isMigrated = true)
    {
        await CreateHandler().HandleAsync(
            new UmbracoApplicationStartingNotification(global::Umbraco.Cms.Core.RuntimeLevel.Run, false),
            CancellationToken.None);
        if (importDuringStart)
        {
            var before = (await GetStoreAsync())?.DisplayName;
            (await ImportAsync()).ShouldBeEmpty();
            ((await GetStoreAsync())?.DisplayName).ShouldBe(before);
        }

        if (isMigrated)
        {
            _startupState.MarkMigrationSucceeded();
        }
        else
        {
            _startupState.MarkMigrationFailed();
        }

        await CreateHandler().HandleAsync(new UmbracoApplicationStartedNotification(false), CancellationToken.None);
    }

    private async Task<List<uSyncAction>> ImportAsync()
    {
        var actions = new List<uSyncAction>();
        await CreateHandler().HandleAsync(new uSyncImportCompletedNotification(actions, "All"), CancellationToken.None);
        return actions;
    }

    private MerchelloUSyncLifecycleHandler CreateHandler() => _services.GetRequiredService<MerchelloUSyncLifecycleHandler>();

    private async Task<HealthCheckResult> RunHealthCheckAsync()
    {
        await using var scope = _services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<MerchelloUSyncHealthCheck>().ExecuteAsync();
    }

    /// <summary>uSync saves the state of its first-boot migration in Umbraco's key-value table when it is done.</summary>
    private void SetFirstBoot(bool isFirstBoot) => _keyValueService
        .Setup(x => x.GetValue("Umbraco.Core.Upgrader.State+uSync_FirstBoot"))
        .Returns(isFirstBoot ? null : "LogViewer-Migration");

    private void SetStartupOperation(bool isRunning) => _operations
        .Setup(x => x.GetByTypeAsync("uSync:Startup", It.IsAny<int>(), It.IsAny<int>(), It.IsAny<LongRunningOperationStatus[]>()))
        .ReturnsAsync(new PagedModel<LongRunningOperation> { Total = isRunning ? 1 : 0 });

    private Task AddChangedStoreAsync() => AddAsync(db => db.MerchelloStores.Add(new StoreBuilder()
        .WithId(ReleasedConfigFiles.UkStoreId)
        .WithStoreKey("uk")
        .WithDisplayName(ChangedInBackoffice)
        .WithCurrency("GBP")
        .WithDefaultCountry("GB")
        .AsDefault(true)
        .Build()));

    private async Task AddAsync(Action<MerchelloDbContext> add)
    {
        await using var db = _fixture.CreateDbContext();
        add(db);
        await db.SaveChangesAsync();
    }

    private async Task<MerchelloStore?> GetStoreAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.MerchelloStores.AsNoTracking().SingleOrDefaultAsync();
    }

    private void VerifyLogged(LogLevel level, params string[] texts) => VerifyLogged(level, 1, texts);

    private void VerifyLogged(LogLevel level, int times, params string[] texts) => _logger.Verify(
        x => x.Log(
            level,
            It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => ContainsAll($"{state}", texts)),
            It.IsAny<Exception?>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
        Times.Exactly(times));

    private static bool ContainsAll(string message, string[] texts) => texts.All(message.Contains);

    private void VerifyNoErrorLogged() => VerifyLogged(LogLevel.Error, times: 0);
}
