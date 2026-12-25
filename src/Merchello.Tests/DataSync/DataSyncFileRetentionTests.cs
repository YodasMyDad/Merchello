using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// Import and export files hold customers' data, so they are deleted on time, on every server.
/// </summary>
[Collection("Integration Tests")]
public class DataSyncFileRetentionTests
{
    private readonly ServiceTestFixture _fixture;
    private readonly IDataSyncService _sync;
    private readonly IDataSyncArtifactService _files;

    public DataSyncFileRetentionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _sync = _fixture.GetService<IDataSyncService>();
        _files = _fixture.GetService<IDataSyncArtifactService>();
    }

    [Theory]
    [InlineData(29, true)]
    [InlineData(31, false)]
    public async Task ExportFile_IsDeletedAfterTheRetentionPeriod_AndTheRunStaysInTheHistory(int ageInDays, bool isKept)
    {
        var file = await CreateFileAsync();
        var runId = await AddRunAsync(DataSyncRunStatus.Completed, file, ageInDays);

        await _sync.CleanupExpiredAsync();

        File.Exists(file).ShouldBe(isKept);
        await using var db = _fixture.CreateDbContext();
        (await db.DataSyncRuns.SingleAsync(r => r.Id == runId)).OutputFilePath.ShouldBe(isKept ? file : null);
    }

    [Fact]
    public async Task UnusedOldFiles_AreDeleted_AndFilesInUseOrStillBeingWrittenAreKept()
    {
        var unused = await CreateFileAsync(ageInHours: 3);
        var used = await CreateFileAsync(ageInHours: 3);
        var usedOnAServerWithAnotherFolder = await CreateFileAsync(ageInHours: 3);
        var stillWriting = await CreateFileAsync(ageInHours: 1);
        var notOurs = Path.Combine(Path.GetDirectoryName(unused)!, "notes.txt");
        await File.WriteAllTextAsync(notOurs, "x");
        File.SetLastWriteTimeUtc(notOurs, DateTime.UtcNow.AddDays(-90));
        await AddRunAsync(DataSyncRunStatus.Completed, used, ageInDays: 1);
        await AddRunAsync(DataSyncRunStatus.Queued, $"D:\\other\\site\\exports\\{Path.GetFileName(usedOnAServerWithAnotherFolder)}", ageInDays: 1);

        (await _sync.DeleteUnusedLocalFilesAsync()).ShouldBeGreaterThanOrEqualTo(1);

        File.Exists(unused).ShouldBeFalse();
        File.Exists(used).ShouldBeTrue();
        File.Exists(usedOnAServerWithAnotherFolder).ShouldBeTrue();
        File.Exists(stillWriting).ShouldBeTrue();
        File.Exists(notOurs).ShouldBeTrue();
        (await _sync.DeleteUnusedLocalFilesAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task FileThatIsOpen_IsDeletedOnALaterRun()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // Other systems delete an open file.
        }

        var file = await CreateFileAsync(ageInHours: 3);
        await AddRunAsync(DataSyncRunStatus.Completed, file, ageInDays: 31);
        await using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await _sync.CleanupExpiredAsync();
            File.Exists(file).ShouldBeTrue();
            (await _sync.DeleteUnusedLocalFilesAsync()).ShouldBe(0);
        }

        (await _sync.DeleteUnusedLocalFilesAsync()).ShouldBe(1);
        File.Exists(file).ShouldBeFalse();
    }

    [Fact]
    public async Task CommittedUpload_IsReleasedByItsRunToo_SoEveryServerCanDeleteItsCopy()
    {
        var file = await CreateFileAsync(ageInHours: 60);
        await using (var db = _fixture.CreateDbContext())
        {
            db.DataSyncSessions.Add(new DataSyncSession
            {
                EntityType = DataSyncEntityType.Customers,
                Status = DataSyncSessionStatus.Committed,
                ArtifactFilePath = file,
                DateUpdatedUtc = DateTime.UtcNow.AddHours(-60)
            });
            db.DataSyncRuns.Add(new DataSyncRun
            {
                Direction = DataSyncDirection.Import,
                EntityType = DataSyncEntityType.Customers,
                Status = DataSyncRunStatus.Completed,
                InputFilePath = file,
                DateCreatedUtc = DateTime.UtcNow.AddHours(-60)
            });
            await db.SaveChangesAsync();
        }

        await _sync.CleanupExpiredAsync();

        File.Exists(file).ShouldBeFalse();
        await using var verify = _fixture.CreateDbContext();
        (await verify.DataSyncRuns.SingleAsync()).InputFilePath.ShouldBeNull();
    }

    private async Task<string> CreateFileAsync(int ageInHours = 0)
    {
        var (_, path, stream) = await _files.CreateArtifactAsync("exports", "customers.csv");
        await using (stream)
        {
            await stream.WriteAsync("Email\nsomeone@example.com\n"u8.ToArray());
        }

        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-ageInHours));
        return path;
    }

    private async Task<Guid> AddRunAsync(DataSyncRunStatus status, string outputFilePath, int ageInDays)
    {
        await using var db = _fixture.CreateDbContext();
        var run = new DataSyncRun
        {
            Direction = DataSyncDirection.Export,
            EntityType = DataSyncEntityType.Customers,
            Status = status,
            OutputFilePath = outputFilePath,
            DateCreatedUtc = DateTime.UtcNow.AddDays(-ageInDays),
            CompletedAtUtc = DateTime.UtcNow.AddDays(-ageInDays)
        };
        db.DataSyncRuns.Add(run);
        await db.SaveChangesAsync();
        return run.Id;
    }
}
