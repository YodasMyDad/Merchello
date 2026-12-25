using System.Text;
using Merchello.Core.DataSync.Adapters;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Shouldly;

namespace Merchello.Tests.DataSync;

/// <summary>
/// Runs exports and imports the way the backoffice does: upload, options, preview, commit, background worker.
/// </summary>
internal sealed class DataSyncTestRunner(ServiceTestFixture fixture)
{
    public async Task<string> ExportAsync(DataSyncEntityType entityType, string? adapterAlias = null)
    {
        var service = fixture.GetService<IDataSyncService>();
        var start = await service.StartExportAsync(
            new StartDataSyncExportDto { EntityType = entityType, SourceAdapterAlias = adapterAlias ?? DefaultAdapter(entityType) },
            "user", "User");
        start.Success.ShouldBeTrue(string.Join("; ", start.Messages.Select(m => m.Message)));
        (await service.TryProcessNextQueuedRunAsync()).ShouldBeTrue();
        var artifact = await service.OpenRunArtifactAsync(start.ResultObject!.Id, "export");
        artifact.ShouldNotBeNull();
        await using var stream = artifact!.Value.Stream;
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    public async Task<DataSyncRunDto> ImportAsync(
        DataSyncEntityType entityType,
        string csv,
        Action<DataSyncImportOptionsDto>? configure = null,
        Func<Task>? beforeRun = null,
        bool clearBlankValues = false) =>
        await RunAsync(await PreviewAsync(entityType, csv, configure), beforeRun, clearBlankValues);

    /// <summary>
    /// Starts and runs the import of a session that was previewed.
    /// </summary>
    public async Task<DataSyncRunDto> RunAsync(DataSyncSessionDto session, Func<Task>? beforeRun = null, bool clearBlankValues = false)
    {
        var service = fixture.GetService<IDataSyncService>();
        var commit = clearBlankValues
            ? await service.CommitSessionAsync(new CommitDataSyncSessionParameters
            {
                SessionId = session.Id,
                ClearBlankValues = true,
                ClearFingerprint = session.DryRunPreview!.ClearFingerprint
            })
            : await service.CommitSessionAsync(session.Id, "user", "User");
        commit.Success.ShouldBeTrue(string.Join("; ", commit.Messages.Select(m => m.Message)
            .Concat(session.Validation?.Issues.Where(i => i.Severity == DataSyncIssueSeverity.Error).Select(i => i.Message) ?? [])));
        if (beforeRun != null)
        {
            await beforeRun();
        }

        (await service.TryProcessNextQueuedRunAsync()).ShouldBeTrue();
        fixture.DbContext.ChangeTracker.Clear();
        return (await service.GetRunAsync(commit.ResultObject!.Id))!;
    }

    public async Task<DataSyncSessionDto> PreviewAsync(
        DataSyncEntityType entityType,
        string csv,
        Action<DataSyncImportOptionsDto>? configure = null)
    {
        fixture.DbContext.ChangeTracker.Clear();
        var service = fixture.GetService<IDataSyncService>();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var session = await service.CreateSessionFromUploadAsync(new CreateDataSyncUploadSessionParameters
        {
            Content = stream,
            FileName = $"{entityType}.csv"
        });
        session.Success.ShouldBeTrue(string.Join("; ", session.Messages.Select(m => m.Message)));
        session.ResultObject!.EntityType.ShouldBe(entityType);

        var options = session.ResultObject.Options;
        configure?.Invoke(options);
        var updated = await service.UpdateSessionAsync(session.ResultObject.Id, new UpdateDataSyncSessionDto { Options = options });
        updated.Success.ShouldBeTrue(string.Join("; ", updated.Messages.Select(m => m.Message)));
        return updated.ResultObject!;
    }

    /// <summary>
    /// What the preview asks to confirm, such as "Tags (1), Vendor (2)".
    /// </summary>
    public static string ValuesToClear(DataSyncSessionDto session) =>
        string.Join(", ", session.DryRunPreview!.ValuesToClear.OrderBy(v => v.Column, StringComparer.Ordinal).Select(v => $"{v.Column} ({v.Count})"));

    /// <summary>
    /// Everything the preview asks to confirm, such as "1 value(s) (Tags (1)) and 2 variant(s)".
    /// </summary>
    public static string Losses(DataSyncSessionDto session) =>
        new DataSyncLossSummary(session.DryRunPreview!.ValuesToClear, session.DryRunPreview.RecordsToRemove).Describe();

    /// <summary>
    /// Sends what a page that shows this preview sends when the box is ticked, and runs the import when it is accepted.
    /// </summary>
    public async Task<CrudResult<DataSyncRunDto>> ConfirmAsync(DataSyncSessionDto shown)
    {
        fixture.DbContext.ChangeTracker.Clear();
        var service = fixture.GetService<IDataSyncService>();
        var commit = await service.CommitSessionAsync(new CommitDataSyncSessionParameters
        {
            SessionId = shown.Id,
            ClearBlankValues = true,
            ClearFingerprint = shown.DryRunPreview!.ClearFingerprint
        });
        if (commit.Success)
        {
            (await service.TryProcessNextQueuedRunAsync()).ShouldBeTrue();
            fixture.DbContext.ChangeTracker.Clear();
        }

        return commit;
    }

    private static string DefaultAdapter(DataSyncEntityType entityType) =>
        entityType == DataSyncEntityType.Reviews ? ReviewsCsvSourceAdapter.AdapterAlias : ShopifyCsvSourceAdapter.AdapterAlias;
}
