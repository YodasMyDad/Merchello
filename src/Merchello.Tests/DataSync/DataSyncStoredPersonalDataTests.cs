using System.Text.Json;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// Values from a customer's file are kept only while staff are still preparing the import.
/// </summary>
[Collection("Integration Tests")]
public class DataSyncStoredPersonalDataTests
{
    private const string Csv = "Email,First Name,Last Name,Phone\njane.sample@example.com,Janesample,Personname,+44 20 7946 0999\n";

    private readonly ServiceTestFixture _fixture;
    private readonly IDataSyncService _sync;

    public DataSyncStoredPersonalDataTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _sync = _fixture.GetService<IDataSyncService>();
    }

    [Fact]
    public async Task SavedPreset_HoldsTheColumnsOnly_AndStillMapsAnotherFile()
    {
        var session = await DataSyncTestServices.UploadCustomersAsync(_sync, Csv);
        session.ColumnMappings.ShouldContain(m => m.SampleValues.Contains("jane.sample@example.com"), "staff still see samples while mapping");

        var saved = await SavePresetAsync(session);

        saved.ColumnMappings.ShouldAllBe(m => m.SampleValues.Count == 0);
        await using (var db = _fixture.CreateDbContext())
        {
            ShouldHoldNoValue((await db.DataSyncMappingPresets.SingleAsync()).ColumnMappingsJson);
        }

        var loaded = (await _sync.GetMappingPresetsAsync(DataSyncEntityType.Customers)).ShouldHaveSingleItem();
        await ShouldMapAnotherFileAsync(loaded, session);
    }

    [Fact]
    public async Task CommittedSessionAndRun_KeepOnlyWhatTheImportNeeds_AndTheFinishedRunKeepsNoValues()
    {
        var session = await DataSyncTestServices.UploadCustomersAsync(_sync, Csv);
        (await _sync.PatchSessionCellsAsync(session.Id, new PatchDataSyncCellsDto
        {
            Overrides = [new DataSyncCellOverrideDto { RowNumber = 2, ColumnName = "Phone", Value = "+44 20 7946 0123" }]
        })).Success.ShouldBeTrue();

        var run = (await _sync.CommitSessionAsync(session.Id, null, null)).ResultObject!;

        await using (var db = _fixture.CreateDbContext())
        {
            var stored = await db.DataSyncSessions.SingleAsync();
            ShouldHoldNoValue(stored.ColumnMappingsJson, stored.CellOverridesJson, stored.LastValidationJson, stored.DryRunPreviewJson);
            var options = (await db.DataSyncRuns.SingleAsync()).OptionsJson!;
            options.ShouldNotContain("jane.sample");
            options.ShouldContain("7946 0123", customMessage: "the import still needs the edited cell");
        }

        (await _sync.TryProcessNextQueuedRunAsync()).ShouldBeTrue();

        (await _sync.GetRunAsync(run.Id))!.Status.ShouldBe(DataSyncRunStatus.Completed);
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Customers.SingleAsync(c => c.Email == "jane.sample@example.com")).Phone.ShouldBe("+44 20 7946 0123");
            ShouldHoldNoValue((await db.DataSyncRuns.SingleAsync()).OptionsJson);
        }
    }

    [Fact]
    public async Task Cleanup_RemovesValuesThatAnOlderVersionStored_AndRunningItAgainChangesNothing()
    {
        var session = await DataSyncTestServices.UploadCustomersAsync(_sync, Csv);
        var preset = await SavePresetAsync(session);
        var mappingsWithSamples = JsonSerializer.Serialize(session.ColumnMappings, JsonSerializerOptions.Web);
        mappingsWithSamples.ShouldContain("jane.sample@example.com");
        var overrides = "[{\"rowNumber\":2,\"columnName\":\"Phone\",\"value\":\"+44 20 7946 0999\"}]";
        var snapshot = $"{{\"isSnapshot\":true,\"options\":{{}},\"columnMappings\":{mappingsWithSamples},\"cellOverrides\":{overrides}}}";
        var openSessionId = session.Id;
        await using (var db = _fixture.CreateDbContext())
        {
            // The rows as the released version writes them
            (await db.DataSyncMappingPresets.SingleAsync()).ColumnMappingsJson = mappingsWithSamples;
            db.DataSyncSessions.Add(new DataSyncSession
            {
                EntityType = DataSyncEntityType.Customers,
                Status = DataSyncSessionStatus.Committed,
                ColumnMappingsJson = mappingsWithSamples,
                CellOverridesJson = overrides,
                LastValidationJson = "{\"issues\":[{\"message\":\"jane.sample@example.com\"}]}",
                DryRunPreviewJson = "{\"rows\":[\"jane.sample@example.com\"]}"
            });
            db.DataSyncRuns.Add(CreateRun(DataSyncRunStatus.Completed, snapshot));
            db.DataSyncRuns.Add(CreateRun(DataSyncRunStatus.Queued, snapshot));
            await db.SaveChangesAsync();
        }

        await _sync.CleanupExpiredAsync();

        var first = await ReadStoredJsonAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            ShouldHoldNoValue((await db.DataSyncMappingPresets.SingleAsync()).ColumnMappingsJson);
            var committed = await db.DataSyncSessions.SingleAsync(s => s.Status == DataSyncSessionStatus.Committed);
            ShouldHoldNoValue(committed.ColumnMappingsJson, committed.CellOverridesJson, committed.LastValidationJson, committed.DryRunPreviewJson);
            ShouldHoldNoValue((await db.DataSyncRuns.SingleAsync(r => r.Status == DataSyncRunStatus.Completed)).OptionsJson);

            (await db.DataSyncRuns.SingleAsync(r => r.Status == DataSyncRunStatus.Queued)).OptionsJson
                .ShouldBe(snapshot, "a queued import still has to use this");
            (await db.DataSyncSessions.SingleAsync(s => s.Id == openSessionId)).ColumnMappingsJson!
                .ShouldContain("jane.sample", customMessage: "staff are still working on this one");
        }

        await _sync.CleanupExpiredAsync();
        (await ReadStoredJsonAsync()).ShouldBe(first);

        var loaded = (await _sync.GetMappingPresetsAsync(DataSyncEntityType.Customers)).ShouldHaveSingleItem();
        loaded.Id.ShouldBe(preset.Id);
        await ShouldMapAnotherFileAsync(loaded, session);

        await using (var db = _fixture.CreateDbContext())
        {
            await db.DataSyncRuns.ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, DataSyncRunStatus.Failed));
        }

        await _sync.CleanupExpiredAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            ShouldHoldNoValue([.. await db.DataSyncRuns.Select(r => r.OptionsJson).ToListAsync()]);
        }
    }

    [Theory]
    [InlineData(DataSyncRunStatus.Queued, true)]
    [InlineData(DataSyncRunStatus.Running, true)]
    [InlineData(DataSyncRunStatus.Completed, false)]
    public async Task EditedCellsThatOnlyTheSessionHolds_AreKeptWhileTheRunStillNeedsThem(DataSyncRunStatus status, bool isKept)
    {
        // Versions 2.2 to 2.11 saved no snapshot with the run.
        await DataSyncTestServices.QueueImportAsync(_sync, Csv);
        const string cells = "[{\"rowNumber\":2,\"columnName\":\"First Name\",\"value\":\"Right\"}]";
        await using (var db = _fixture.CreateDbContext())
        {
            var run = await db.DataSyncRuns.SingleAsync();
            run.OptionsJson = null;
            run.Status = status;
            (await db.DataSyncSessions.SingleAsync()).CellOverridesJson = cells;
            await db.SaveChangesAsync();
        }

        await _sync.CleanupExpiredAsync();

        await using var verify = _fixture.CreateDbContext();
        (await verify.DataSyncSessions.SingleAsync()).CellOverridesJson.ShouldBe(isKept ? cells : null);
    }

    private async Task ShouldMapAnotherFileAsync(DataSyncMappingPresetDto preset, DataSyncSessionDto original)
    {
        preset.ColumnMappings.Select(m => (m.SourceHeader, m.TargetField, m.Confidence))
            .ShouldBe(original.ColumnMappings.Select(m => (m.SourceHeader, m.TargetField, m.Confidence)));

        var other = await DataSyncTestServices.UploadCustomersAsync(_sync, Csv.Replace("jane.sample", "other.person"));
        var updated = await _sync.UpdateSessionAsync(other.Id, new UpdateDataSyncSessionDto { ColumnMappings = preset.ColumnMappings });
        updated.ResultObject!.Validation!.ErrorCount.ShouldBe(0);
        (await _sync.CommitSessionAsync(other.Id, null, null)).Success.ShouldBeTrue();
    }

    private async Task<DataSyncMappingPresetDto> SavePresetAsync(DataSyncSessionDto session)
    {
        var saved = await _sync.SaveMappingPresetAsync(new SaveDataSyncMappingPresetDto
        {
            Name = "Our supplier",
            EntityType = DataSyncEntityType.Customers,
            SourceAdapterAlias = session.SourceAdapterAlias,
            ColumnMappings = session.ColumnMappings
        });
        saved.Success.ShouldBeTrue();
        return saved.ResultObject!;
    }

    private async Task<List<string?>> ReadStoredJsonAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return
        [
            .. await db.DataSyncMappingPresets.OrderBy(p => p.Id).Select(p => p.ColumnMappingsJson).ToListAsync(),
            .. await db.DataSyncSessions.OrderBy(s => s.Id).Select(s => s.ColumnMappingsJson).ToListAsync(),
            .. await db.DataSyncRuns.OrderBy(r => r.Id).Select(r => r.OptionsJson).ToListAsync()
        ];
    }

    private static DataSyncRun CreateRun(DataSyncRunStatus status, string optionsJson) => new()
    {
        Direction = DataSyncDirection.Import,
        EntityType = DataSyncEntityType.Customers,
        Status = status,
        OptionsJson = optionsJson
    };

    private static void ShouldHoldNoValue(params string?[] texts)
    {
        foreach (var text in texts.OfType<string>())
        {
            text.ShouldNotContain("jane.sample", Case.Insensitive);
            text.ShouldNotContain("Janesample", Case.Insensitive);
            text.ShouldNotContain("Personname", Case.Insensitive);
            text.Replace(" ", "").ShouldNotContain("207946"); // Shorter, it could be part of an ID
        }
    }
}
