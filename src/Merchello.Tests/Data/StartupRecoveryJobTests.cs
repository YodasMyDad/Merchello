using Merchello.Core.Data.Handlers;
using Merchello.Core.Data.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Upgrade.Services.Interfaces;
using Merchello.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Xunit;

namespace Merchello.Tests.Data;

public class StartupRecoveryJobTests
{
    private readonly MerchelloStartupState _startupState = new();
    private readonly SeedDataInstallationState _seedDataInstallationState = new();
    private readonly List<TimeSpan> _delays = [];
    private int _failuresLeft;
    private readonly List<string> _steps = [];
    private readonly List<string> _criticalMessages = [];
    private readonly List<int> _statusCodesDuringMigration = [];
    private int _migrationAttempts;
    private int _failingHistoryReads;
    private string[] _appliedMigrations = [];
    private Action? _onDelay;

    [Fact]
    public async Task WhenBothStartupPassesFailed_TriesAgainUntilTheTablesExist()
    {
        _failuresLeft = 5;
        await using var services = CreateServices();
        await RunNormalStartAsync(services);
        _startupState.MigrationFailed.ShouldBeTrue();
        _migrationAttempts.ShouldBe(2);

        await RunJobAsync(services);

        _startupState.MigrationCompleted.ShouldBeTrue();
        _startupState.MigrationFailed.ShouldBeFalse();
        _migrationAttempts.ShouldBe(6);
        _delays.Select(x => (int)x.TotalSeconds).ShouldBe([15, 30, 60, 120, 15]);
    }

    [Fact]
    public async Task WhenItKeepsFailing_WaitsNoLongerThanFiveMinutes()
    {
        _failuresLeft = 12;
        await using var services = CreateServices();
        await RunNormalStartAsync(services);

        await RunJobAsync(services);

        _startupState.MigrationCompleted.ShouldBeTrue();
        _delays.Max().ShouldBe(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task WhenItNeverSucceeds_GivesUpAfterAnHourWithOneClearError()
    {
        _failuresLeft = int.MaxValue;
        await using var services = CreateServices();
        await RunNormalStartAsync(services);

        await RunJobAsync(services);

        _startupState.MigrationCompleted.ShouldBeFalse();
        _delays.Sum(x => x.TotalMinutes).ShouldBeInRange(60, 65);
        _migrationAttempts.ShouldBe(2 + _delays.Count);
        var message = _criticalMessages.ShouldHaveSingleItem();
        message.ShouldContain("not tried again");
        message.ShouldContain("restart the site");
    }

    [Fact]
    public async Task WhileAnotherMigrationRunsInThisProcess_Waits()
    {
        _failuresLeft = 2;
        await using var services = CreateServices();
        await RunNormalStartAsync(services);
        var running = _startupState.BeginMigration();
        _startupState.MarkMigrationFailed();
        _onDelay = () =>
        {
            if (_delays.Count < 4)
            {
                return;
            }

            _migrationAttempts.ShouldBe(_delays.Count == 4 ? 2 : 3);
            running.Dispose();
        };

        await RunJobAsync(services);

        _startupState.MigrationCompleted.ShouldBeTrue();
        _migrationAttempts.ShouldBe(3);
    }

    [Fact]
    public async Task WhileSampleDataIsInstalled_Waits()
    {
        _failuresLeft = 2;
        await using var services = CreateServices();
        await RunNormalStartAsync(services);
        _seedDataInstallationState.TryBeginInstallation().ShouldBeTrue();
        _onDelay = () =>
        {
            if (_delays.Count == 3)
            {
                _migrationAttempts.ShouldBe(2);
                _seedDataInstallationState.EndInstallation();
            }
        };

        await RunJobAsync(services);

        _startupState.MigrationCompleted.ShouldBeTrue();
        _migrationAttempts.ShouldBe(3);
    }

    [Fact]
    public async Task WhenTheMigrationHistoryOfAV1SiteCouldNotBeRead_RecordsTheUpgradeBeforeItMigrates()
    {
        _failingHistoryReads = 5;
        _appliedMigrations = ["20260220140323_Initial"];
        await using var services = CreateServices();
        await RunNormalStartAsync(services);
        _migrationAttempts.ShouldBe(0);

        await RunJobAsync(services);

        _startupState.MigrationCompleted.ShouldBeTrue();
        _steps.ShouldBe(["upgrade recorded", "migrated"]);
    }

    [Fact]
    public async Task WhileItTriesAgain_TheSiteAndTheBackofficeStayReachable()
    {
        _failuresLeft = 3;
        await using var services = CreateServices();
        await RunNormalStartAsync(services);
        _statusCodesDuringMigration.ShouldBe([503, 503, 503, 503]);
        _statusCodesDuringMigration.Clear();

        await RunJobAsync(services);

        _startupState.MigrationCompleted.ShouldBeTrue();
        _startupState.MigrationFailed.ShouldBeFalse();
        _statusCodesDuringMigration.ShouldBe([200, 200, 200, 200]);
    }

    [Fact]
    public async Task AfterANormalStart_DoesNothing()
    {
        await using var services = CreateServices();
        await RunNormalStartAsync(services);

        await RunJobAsync(services);

        _migrationAttempts.ShouldBe(1);
        _delays.Count.ShouldBe(1);
    }

    private ServiceProvider CreateServices()
    {
        var provider = new Mock<IMerchelloMigrationProvider>();
        provider.SetupGet(x => x.ProviderName).Returns("Microsoft.Data.Sqlite");
        provider.Setup(x => x.GetAppliedMigrationsAsync(It.IsAny<CancellationToken>())).Returns(() => _failingHistoryReads-- > 0
            ? Task.FromException<IReadOnlyList<string>>(new InvalidOperationException("The history cannot be read yet."))
            : Task.FromResult<IReadOnlyList<string>>(_appliedMigrations));
        provider.Setup(x => x.MigrateAsync(It.IsAny<CancellationToken>())).Returns(async () =>
        {
            _migrationAttempts++;
            await SendRequestAsync("/");
            await SendRequestAsync("/umbraco");
            if (_failuresLeft-- > 0)
            {
                throw new InvalidOperationException("The database cannot be used yet.");
            }

            _steps.Add("migrated");
        });
        var upgradeState = new Mock<IUpgradeStateStore>();
        upgradeState.Setup(x => x.RecordV1UpgradeDetected(It.IsAny<IReadOnlyList<string>>())).Callback(() => _steps.Add("upgrade recorded"));
        var connectionStrings = new Mock<IOptionsMonitor<ConnectionStrings>>();
        connectionStrings.SetupGet(x => x.CurrentValue).Returns(new ConnectionStrings { ProviderName = "Microsoft.Data.Sqlite" });
        var runtimeState = new Mock<IRuntimeState>();
        runtimeState.SetupGet(x => x.Level).Returns(RuntimeLevel.Run);

        return new ServiceCollection()
            .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
            .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
            .AddSingleton(provider.Object)
            .AddSingleton(connectionStrings.Object)
            .AddSingleton(runtimeState.Object)
            .AddSingleton(upgradeState.Object)
            .AddSingleton<IMerchelloStartupState>(_startupState)
            .AddTransient<INotificationAsyncHandler<UmbracoApplicationStartedNotification>, RunMerchMigration>()
            .BuildServiceProvider();
    }

    private async Task SendRequestAsync(string path)
    {
        var middleware = new MerchelloMigrationReadinessMiddleware(
            _ => Task.CompletedTask,
            _startupState,
            NullLogger<MerchelloMigrationReadinessMiddleware>.Instance,
            waitTimeout: TimeSpan.FromMilliseconds(20));
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        await middleware.InvokeAsync(context);
        _statusCodesDuringMigration.Add(context.Response.StatusCode);
    }

    private static async Task RunNormalStartAsync(IServiceProvider services)
    {
        var step = (RunMerchMigration)services.GetRequiredService<INotificationAsyncHandler<UmbracoApplicationStartedNotification>>();
        await step.HandleAsync(new UmbracoApplicationStartingNotification(RuntimeLevel.Run, false), CancellationToken.None);
        await step.HandleAsync(new UmbracoApplicationStartedNotification(false), CancellationToken.None);
    }

    private async Task RunJobAsync(IServiceProvider services)
    {
        var logger = new Mock<ILogger<StartupRecoveryJob>>();
        logger.Setup(x => x.Log(LogLevel.Critical, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()))
            .Callback(new InvocationAction(x => _criticalMessages.Add($"{x.Arguments[2]}")));
        using var job = new StartupRecoveryJob(
            services.GetRequiredService<IServiceScopeFactory>(),
            services.GetRequiredService<IRuntimeState>(),
            _startupState,
            _seedDataInstallationState,
            logger.Object)
        {
            Delay = (delay, _) =>
            {
                _delays.Add(delay);
                _onDelay?.Invoke();
                return Task.CompletedTask;
            }
        };
        await job.StartAsync(CancellationToken.None);
        await job.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));
    }
}
