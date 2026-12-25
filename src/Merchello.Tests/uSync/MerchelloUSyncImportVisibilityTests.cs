using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.HealthChecks;
using Merchello.Core.HealthChecks.Interfaces;
using Merchello.Core.Shared.Reflection;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.uSync.Composing;
using Merchello.uSync.Handlers;
using Merchello.uSync.HealthChecks;
using Merchello.uSync.Models;
using Merchello.uSync.Services;
using Merchello.uSync.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Composing;
using Umbraco.Cms.Core.Notifications;
using uSync.BackOffice;
using uSync.Core;
using Xunit;

namespace Merchello.Tests.uSync;

/// <summary>
/// A failed import must reach a person: in uSync's result list after a click, and in the health check after a start-up.
/// </summary>
public class MerchelloUSyncImportVisibilityTests
{
    private readonly Mock<IMerchelloUSyncService> _service = new();
    private readonly MerchelloStartupState _startupState = new();
    private readonly MerchelloUSyncImportStatus _status = new();

    public MerchelloUSyncImportVisibilityTests() => _status.MarkStarted();

    [Fact]
    public async Task Import_AddsOneRowPerStoreToTheListOfUSync()
    {
        _startupState.MarkMigrationSucceeded();
        _service.Setup(x => x.ImportFromFolderAsync(null, It.IsAny<CancellationToken>())).ThrowsAsync(new MerchelloUSyncException(new MerchelloUSyncRunSummary
        {
            Files =
            [
                new MerchelloUSyncFileResult { FileName = "de.json", Diff = new ConfigSyncDiffResultDto { CreateCount = 1, UpdateCount = 2 } },
                new MerchelloUSyncFileResult { FileName = "fr.json", Diff = new ConfigSyncDiffResultDto { UnchangedCount = 3 } },
                new MerchelloUSyncFileResult { FileName = "uk.json", Error = "'uk.json' was changed." }
            ]
        }));
        // uSync shows the list object that it gave to the notification.
        var actions = new List<uSyncAction> { uSyncAction.SetAction(true, "Home") };

        await CreateHandler().HandleAsync(new uSyncImportCompletedNotification(actions, "All"), CancellationToken.None);

        actions.Select(x => (x.Name, x.Success, x.Change, x.Message)).Skip(1).ShouldBe(
        [
            ("de.json", true, ChangeType.Information, "1 created, 2 updated"),
            ("fr.json", true, ChangeType.NoChange, "No changes"),
            ("uk.json", false, ChangeType.ImportFail, "'uk.json' was changed.")
        ]);
        actions.ContainsErrors().ShouldBeTrue();
        _status.LastFailures.Single().FileName.ShouldBe("uk.json");
    }

    [Fact]
    public async Task Report_ShowsWhatAnImportWouldDo_WithoutImporting()
    {
        _startupState.MarkMigrationSucceeded();
        _service.Setup(x => x.ReportFromFolderAsync(null, It.IsAny<CancellationToken>())).ThrowsAsync(new MerchelloUSyncException(new MerchelloUSyncRunSummary
        {
            Files =
            [
                new MerchelloUSyncFileResult { FileName = "de.json", Diff = new ConfigSyncDiffResultDto { UpdateCount = 2 } },
                new MerchelloUSyncFileResult { FileName = "uk.json", Error = "'uk.json' was changed." }
            ]
        }));
        var actions = new List<uSyncAction>();

        await CreateHandler().HandleAsync(new uSyncReportCompletedNotification(actions, "All"), CancellationToken.None);

        actions.Select(x => (x.Name, x.Success, x.Change)).ShouldBe(
            [("de.json", true, ChangeType.WillChange), ("uk.json", false, ChangeType.ImportFail)]);
        _status.LastFailures.ShouldBeEmpty();
        VerifyImports(Times.Never());
    }

    [Fact]
    public async Task Import_ReplacesAListThatCannotBeChanged()
    {
        _startupState.MarkMigrationSucceeded();
        _service.Setup(x => x.ImportFromFolderAsync(null, It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("C:\\secret"));
        var notification = new uSyncImportCompletedNotification([uSyncAction.SetAction(true, "Home")], "All");

        await CreateHandler().HandleAsync(notification, CancellationToken.None);

        var failure = notification.Actions.Last();
        failure.Success.ShouldBeFalse();
        failure.Message!.ShouldContain("was not imported");
        failure.Message!.ShouldNotContain("secret");
    }

    [Fact]
    public async Task Export_AddsARowWhenItFails()
    {
        _startupState.MarkMigrationSucceeded();
        _service.Setup(x => x.ExportToFolderAsync(null, It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("Disk full"));
        var actions = new List<uSyncAction>();

        await CreateHandler().HandleAsync(new uSyncExportCompletedNotification(actions, "All"), CancellationToken.None);

        actions.Single().Success.ShouldBeFalse();
    }

    [Fact]
    public async Task Import_WithoutDatabaseTables_SaysSo()
    {
        _startupState.MarkMigrationFailed();
        var actions = new List<uSyncAction>();

        await CreateHandler().HandleAsync(new uSyncImportCompletedNotification(actions, "All"), CancellationToken.None);

        actions.Single().Success.ShouldBeFalse();
        actions.Single().Message!.ShouldContain("tables were not ready");
        VerifyImports(Times.Never());
    }

    [Fact]
    public async Task HealthCheck_ShowsEveryProblemOnce_AndIsGreenAfterAGoodImport()
    {
        _startupState.MarkMigrationSucceeded();
        var refused = new MerchelloUSyncException(new MerchelloUSyncRunSummary
        {
            Files = [new MerchelloUSyncFileResult { FileName = "de.json" }, new MerchelloUSyncFileResult { FileName = "uk.json", Error = "'uk.json' was changed." }]
        });
        _service.Setup(x => x.ImportFromFolderAsync(null, It.IsAny<CancellationToken>())).ThrowsAsync(refused);
        _service.Setup(x => x.ReportFromFolderAsync(null, It.IsAny<CancellationToken>())).ThrowsAsync(refused);
        await CreateHandler().HandleAsync(new uSyncImportCompletedNotification(new List<uSyncAction>(), "All"), CancellationToken.None);

        var page = await CreateHealthCheck().GetDetailPageAsync(1, 10);
        page.TotalItems.ShouldBe(1);
        page.Items.Single().Name.ShouldBe("uk.json");
        page.Items.Single().Description.ShouldBe("'uk.json' was changed.");

        _service.Setup(x => x.ImportFromFolderAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(new MerchelloUSyncRunSummary());
        _service.Setup(x => x.ReportFromFolderAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(new MerchelloUSyncRunSummary());
        await CreateHandler().HandleAsync(new uSyncImportCompletedNotification(new List<uSyncAction>(), "All"), CancellationToken.None);

        (await CreateHealthCheck().ExecuteAsync()).Status.ShouldBe(HealthCheckStatus.Success);
    }

    [Fact]
    public async Task Disabled_ImportsAndReportsNothing()
    {
        _startupState.MarkMigrationSucceeded();
        var actions = new List<uSyncAction>();

        await CreateHandler(isEnabled: false).HandleAsync(new uSyncImportCompletedNotification(actions, "All"), CancellationToken.None);
        await CreateHandler(isEnabled: false).HandleAsync(new UmbracoApplicationStartedNotification(false), CancellationToken.None);

        actions.ShouldBeEmpty();
        (await CreateHealthCheck(isEnabled: false).ExecuteAsync()).Status.ShouldBe(HealthCheckStatus.Success);
        _service.VerifyNoOtherCalls();
    }

    [Fact]
    public void HealthCheck_IsFoundByMerchello()
    {
        AssemblyManager.AddAssembly(typeof(MerchelloUSyncHealthCheck).Assembly);

        new ExtensionManager(Mock.Of<IServiceScopeFactory>())
            .GetImplementations<IHealthCheck>(false)
            .ShouldContain(typeof(MerchelloUSyncHealthCheck));
        typeof(MerchelloUSyncComposer).GetCustomAttributes(typeof(ComposeBeforeAttribute), false).ShouldNotBeEmpty();
    }

    private void VerifyImports(Times times) =>
        _service.Verify(x => x.ImportFromFolderAsync(null, It.IsAny<CancellationToken>()), times);

    private MerchelloUSyncLifecycleHandler CreateHandler(bool isEnabled = true) => new(
        new ServiceCollection().AddScoped(_ => _service.Object).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
        Options.Create(new MerchelloUSyncOptions { Enabled = isEnabled }),
        NullLogger<MerchelloUSyncLifecycleHandler>.Instance,
        _startupState,
        _status);

    private MerchelloUSyncHealthCheck CreateHealthCheck(bool isEnabled = true) => new(
        _service.Object,
        _status,
        Options.Create(new MerchelloUSyncOptions { Enabled = isEnabled }),
        NullLogger<MerchelloUSyncHealthCheck>.Instance);
}
