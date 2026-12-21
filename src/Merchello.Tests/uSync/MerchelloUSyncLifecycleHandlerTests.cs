using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.uSync.Handlers;
using Merchello.uSync.Models;
using Merchello.uSync.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using uSync.BackOffice;
using Xunit;

namespace Merchello.Tests.uSync;

public class MerchelloUSyncLifecycleHandlerTests
{
    [Fact]
    public async Task LifecycleHandler_RegisteredAsSingletonWithValidateScopes_ResolvesFreshScopedServicePerCall()
    {
        var trackerLog = new ScopeResolutionLog();
        var services = new ServiceCollection();
        services.AddSingleton(trackerLog);
        services.AddSingleton<IOptions<MerchelloUSyncOptions>>(Options.Create(new MerchelloUSyncOptions { Enabled = true }));
        services.AddSingleton<ILogger<MerchelloUSyncLifecycleHandler>>(NullLogger<MerchelloUSyncLifecycleHandler>.Instance);
        services.AddScoped<ScopedDependency>();
        services.AddScoped<IMerchelloUSyncService, TrackingUSyncService>();
        services.AddSingleton<MerchelloUSyncLifecycleHandler>();

        // ValidateScopes + ValidateOnBuild would throw InvalidOperationException if the handler constructor-injected scoped IMerchelloUSyncService
        await using var rootProvider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        var handler = rootProvider.GetRequiredService<MerchelloUSyncLifecycleHandler>();

        await handler.HandleAsync(new uSyncExportCompletedNotification(Array.Empty<uSyncAction>(), "All"), CancellationToken.None);
        await handler.HandleAsync(new uSyncImportCompletedNotification(Array.Empty<uSyncAction>(), "All"), CancellationToken.None);

        trackerLog.ExportCount.ShouldBe(1);
        trackerLog.ImportCount.ShouldBe(1);
        trackerLog.ResolvedScopeIds.Count.ShouldBe(2);
        trackerLog.ResolvedScopeIds.Distinct().Count().ShouldBe(2);
        trackerLog.DisposedScopeCount.ShouldBe(2);
    }

    [Fact]
    public async Task LifecycleHandler_WhenMigrationsNotCompleted_SkipsExportAndImportUntilMigrationsSucceed()
    {
        var trackerLog = new ScopeResolutionLog();
        var startupState = new MerchelloStartupState();
        var services = new ServiceCollection();
        services.AddSingleton(trackerLog);
        services.AddSingleton<IMerchelloStartupState>(startupState);
        services.AddSingleton<IOptions<MerchelloUSyncOptions>>(Options.Create(new MerchelloUSyncOptions { Enabled = true }));
        services.AddSingleton<ILogger<MerchelloUSyncLifecycleHandler>>(NullLogger<MerchelloUSyncLifecycleHandler>.Instance);
        services.AddScoped<ScopedDependency>();
        services.AddScoped<IMerchelloUSyncService, TrackingUSyncService>();
        services.AddSingleton<MerchelloUSyncLifecycleHandler>();

        await using var rootProvider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        var handler = rootProvider.GetRequiredService<MerchelloUSyncLifecycleHandler>();

        // Before RunMerchMigration finishes (e.g., uSync ExportOnFirstBoot), both notifications must be skipped cleanly.
        await handler.HandleAsync(new uSyncExportCompletedNotification(Array.Empty<uSyncAction>(), "All"), CancellationToken.None);
        await handler.HandleAsync(new uSyncImportCompletedNotification(Array.Empty<uSyncAction>(), "All"), CancellationToken.None);

        trackerLog.ExportCount.ShouldBe(0);
        trackerLog.ImportCount.ShouldBe(0);

        // Once Merchello migrations complete, uSync lifecycle hooks run normally.
        startupState.MarkMigrationSucceeded();

        await handler.HandleAsync(new uSyncExportCompletedNotification(Array.Empty<uSyncAction>(), "All"), CancellationToken.None);
        await handler.HandleAsync(new uSyncImportCompletedNotification(Array.Empty<uSyncAction>(), "All"), CancellationToken.None);

        trackerLog.ExportCount.ShouldBe(1);
        trackerLog.ImportCount.ShouldBe(1);
    }

    private sealed class ScopeResolutionLog
    {
        public int ExportCount { get; set; }
        public int ImportCount { get; set; }
        public List<Guid> ResolvedScopeIds { get; } = [];
        public int DisposedScopeCount { get; set; }
    }

    private sealed class ScopedDependency(ScopeResolutionLog log) : IDisposable
    {
        public Guid InstanceId { get; } = Guid.NewGuid();

        public void Dispose()
        {
            log.DisposedScopeCount++;
        }
    }

    private sealed class TrackingUSyncService(ScopedDependency scopedDependency, ScopeResolutionLog log) : IMerchelloUSyncService
    {
        public Task<MerchelloUSyncRunSummary> ExportToFolderAsync(string? folderOverride = null, CancellationToken ct = default)
        {
            log.ExportCount++;
            log.ResolvedScopeIds.Add(scopedDependency.InstanceId);
            return Task.FromResult(new MerchelloUSyncRunSummary { FolderPath = "uSync/v18/Merchello", StoresProcessed = 1 });
        }

        public Task<MerchelloUSyncRunSummary> ReportFromFolderAsync(string? folderOverride = null, CancellationToken ct = default) =>
            Task.FromResult(new MerchelloUSyncRunSummary());

        public Task<MerchelloUSyncRunSummary> ImportFromFolderAsync(string? folderOverride = null, CancellationToken ct = default)
        {
            log.ImportCount++;
            log.ResolvedScopeIds.Add(scopedDependency.InstanceId);
            return Task.FromResult(new MerchelloUSyncRunSummary { FolderPath = "uSync/v18/Merchello", StoresProcessed = 1 });
        }
    }
}
