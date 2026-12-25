using System.Text.Json;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Controllers;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Tests.DataSync;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// An erasure and a hard delete both remove the customer from everything DataSync stored, on disk too.
/// </summary>
[Collection("Integration Tests")]
public class CustomerDataSyncErasureTests
{
    // "+" is written as + in JSON, and "_" is a wildcard in LIKE.
    private const string Email = "erase_me+shop@example.com";
    private const string LookAlikeEmail = "eraseXme+shop@example.com";
    private const string Csv = "Email,First Name,Last Name,Phone\n" + Email + ",Erasable,Personname,+44 20 7946 0999\n";

    private readonly ServiceTestFixture _fixture;
    private readonly IDataSyncService _sync;
    private readonly IDataSyncArtifactService _files;

    public CustomerDataSyncErasureTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _sync = _fixture.GetService<IDataSyncService>();
        _files = _fixture.GetService<IDataSyncArtifactService>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenSession_AndValuesAnOlderVersionStored_AreRemoved(bool isHardDelete)
    {
        var customer = await CreateCustomerAsync();
        var session = await DataSyncTestServices.UploadCustomersAsync(_sync, Csv);
        var mappings = JsonSerializer.Serialize(session.ColumnMappings, JsonSerializerOptions.Web);
        mappings.ShouldContain("Personname");
        await using (var db = _fixture.CreateDbContext())
        {
            db.DataSyncMappingPresets.Add(new DataSyncMappingPreset
            {
                Name = "From an older version",
                EntityType = DataSyncEntityType.Customers,
                ColumnMappingsJson = mappings
            });
            db.DataSyncRuns.Add(new DataSyncRun
            {
                Direction = DataSyncDirection.Import,
                EntityType = DataSyncEntityType.Customers,
                Status = DataSyncRunStatus.Completed,
                OptionsJson = $"{{\"isSnapshot\":true,\"columnMappings\":{mappings},\"cellOverrides\":[]}}"
            });
            await db.SaveChangesAsync();
        }

        await RemoveAsync(customer, isHardDelete);

        await using var verify = _fixture.CreateDbContext();
        var storedSession = await verify.DataSyncSessions.SingleAsync();
        storedSession.ArtifactFilePath.ShouldBeNull();
        var texts = new[]
        {
            storedSession.ColumnMappingsJson, storedSession.DryRunPreviewJson, storedSession.LastValidationJson,
            (await verify.DataSyncRuns.SingleAsync()).OptionsJson,
            (await verify.DataSyncMappingPresets.SingleAsync()).ColumnMappingsJson
        };
        foreach (var text in texts.OfType<string>())
        {
            text.ShouldNotContain("erase_me", Case.Insensitive);
            text.ShouldNotContain("Personname");
            text.ShouldNotContain("7946");
        }

        (await _sync.GetMappingPresetsAsync(null)).ShouldHaveSingleItem().ColumnMappings
            .Select(m => m.TargetField).ShouldBe(session.ColumnMappings.Select(m => m.TargetField));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExportThatHoldsTheCustomer_IsDeleted_AndAnotherExportIsKept(bool isHardDelete)
    {
        var customer = await CreateCustomerAsync();
        var file = await ExportCustomersAsync();
        (await File.ReadAllTextAsync(file)).ShouldContain(Email);
        var otherFile = await CreateFileAsync($"Email\n{LookAlikeEmail}\n");
        var otherRun = await AddRunAsync(DataSyncRunStatus.Completed, otherFile);

        await RemoveAsync(customer, isHardDelete);

        File.Exists(file).ShouldBeFalse();
        File.Exists(otherFile).ShouldBeTrue();
        await using var db = _fixture.CreateDbContext();
        (await db.DataSyncRuns.SingleAsync(r => r.Id != otherRun)).OutputFilePath.ShouldBeNull();
        (await db.DataSyncRuns.SingleAsync(r => r.Id == otherRun)).OutputFilePath.ShouldBe(otherFile);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task FileOnAnotherServer_CanNoLongerBeDownloaded_AndThatServerDeletesIt(bool isHardDelete, bool isFirstUseADownload)
    {
        var customer = await CreateCustomerAsync();
        var file = await ExportCustomersAsync();
        var moved = file + ".elsewhere";
        File.Move(file, moved);

        var warnings = await RemoveAsync(customer, isHardDelete);

        warnings.ShouldHaveSingleItem().ShouldStartWith("1 import or export file(s) are not on this server");
        await using var db = _fixture.CreateDbContext();
        var runId = (await db.DataSyncRuns.SingleAsync()).Id;
        (await _sync.OpenRunArtifactAsync(runId, "export")).ShouldBeNull();

        // The other server
        File.Move(moved, file);
        if (isFirstUseADownload)
        {
            (await _sync.OpenRunArtifactAsync(runId, "export")).ShouldBeNull();
        }
        else
        {
            await _sync.DeleteUnusedLocalFilesAsync();
        }

        File.Exists(file).ShouldBeFalse();
        (await _sync.GetRunAsync(runId))!.HasExportArtifact.ShouldBeFalse();
    }

    [Fact]
    public async Task FileOnAnotherServerWithoutTheCustomer_CanBeDownloadedThere()
    {
        var customer = await CreateCustomerAsync();
        var file = await CreateFileAsync($"Email\nmy{Email}\n{LookAlikeEmail}\n");
        var runId = await AddRunAsync(DataSyncRunStatus.Completed, file);
        File.Move(file, file + ".elsewhere");
        await RemoveAsync(customer, isHardDelete: false);
        File.Move(file + ".elsewhere", file);

        await using (var opened = (await _sync.OpenRunArtifactAsync(runId, "export"))!.Value.Stream)
        {
            opened.Length.ShouldBeGreaterThan(0);
        }

        await using var db = _fixture.CreateDbContext();
        (await db.DataSyncRuns.SingleAsync()).OptionsJson.ShouldBeNull("the mark goes after the check");
    }

    /// <summary>
    /// Servers that do not share their data protection keys. Nobody knows whether the file holds the customer.
    /// </summary>
    [Fact]
    public async Task FileWithAMarkThatCannotBeRead_IsNotDownloadable_AndStaffSeeWhy()
    {
        await CreateCustomerAsync();
        var runId = await AddRunAsync(DataSyncRunStatus.Completed, await CreateFileAsync($"Email\n{LookAlikeEmail}\n"));
        await SetMarksAsync(runId, new EphemeralDataProtectionProvider());

        (await _sync.OpenRunArtifactAsync(runId, "export")).ShouldBeNull();
        (await _sync.OpenRunArtifactAsync(runId, "export")).ShouldBeNull();

        var run = (await _sync.GetRunAsync(runId))!;
        run.HasExportArtifact.ShouldBeTrue();
        run.StageMessage!.ShouldStartWith("Done A file of this run cannot be downloaded now");
        run.StageMessage!.Split("cannot be downloaded").Length.ShouldBe(2, "told once");

        // A server with the right keys finds that the file is clean.
        await SetMarksAsync(runId, _fixture.GetService<IDataProtectionProvider>());
        await using (var opened = (await _sync.OpenRunArtifactAsync(runId, "export"))!.Value.Stream)
        {
            opened.Length.ShouldBeGreaterThan(0);
        }

        (await _sync.GetRunAsync(runId))!.StageMessage.ShouldBe("Done");
    }

    [Fact]
    public async Task RefusedDownload_SaysWhy()
    {
        await CreateCustomerAsync();
        var uncheckedRun = await AddRunAsync(DataSyncRunStatus.Completed, await CreateFileAsync($"Email\n{LookAlikeEmail}\n"));
        await SetMarksAsync(uncheckedRun, new EphemeralDataProtectionProvider());
        var file = await CreateFileAsync("Email\nsomeone@example.com\n");
        var deleted = await AddRunAsync(DataSyncRunStatus.Completed, file);
        File.Delete(file);
        var permissions = new Mock<IMerchelloCurrentUserPermissionService>();
        permissions.Setup(x => x.HasPermission(It.IsAny<string>())).Returns(true);
        var controller = new DataSyncApiController(_sync, Mock.Of<IBackOfficeSecurityAccessor>(), permissions.Object);

        (await DownloadAsync(uncheckedRun)).ShouldStartWith("A file of this run cannot be downloaded now, because this server could not check it");
        (await DownloadAsync(deleted)).ShouldStartWith("This file is not available.");
        (await DownloadAsync(Guid.NewGuid())).ShouldBe("Run not found.");

        async Task<string> DownloadAsync(Guid runId) =>
            (await controller.DownloadRunArtifact(runId, "export")).ShouldBeOfType<NotFoundObjectResult>().Value.ShouldBeOfType<string>();
    }

    private async Task SetMarksAsync(Guid runId, IDataProtectionProvider keys)
    {
        await using var db = _fixture.CreateDbContext();
        var run = await db.DataSyncRuns.SingleAsync(r => r.Id == runId);
        run.StageMessage ??= "Done";
        run.OptionsJson = DataSyncErasureMarks.Add(null, [DataSyncErasureMarks.Create(keys, [Email])!]);
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task FileThatIsOpen_IsReported_AndDeletedLater()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // Other systems delete an open file.
        }

        var customer = await CreateCustomerAsync();
        var file = await CreateFileAsync($"Email\n{Email}\n", $"{Email}.csv");
        await AddRunAsync(DataSyncRunStatus.Completed, file);
        CustomerErasureResultView result;
        await using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            result = await EraseAsync(customer);
            File.Exists(file).ShouldBeTrue();
        }

        // The uploaded name is part of the path, and has the address in it.
        var warning = result.Warnings.ShouldHaveSingleItem();
        warning.ShouldContain("could not be deleted");
        warning.ShouldContain(Path.GetFileName(file)[..47]);
        warning.ShouldNotContain(Email.Split('@')[0]);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-3));
        await _sync.DeleteUnusedLocalFilesAsync();
        File.Exists(file).ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportThatWroteTheCustomer_LosesItsFilesAndTheValuesOfItsIssues(bool isHardDelete)
    {
        var customer = await CreateCustomerAsync();
        var input = await CreateFileAsync("Name\nno address in this file\n");
        await using (var db = _fixture.CreateDbContext())
        {
            db.DataSyncRuns.Add(new DataSyncRun
            {
                Direction = DataSyncDirection.Import,
                EntityType = DataSyncEntityType.Orders,
                Status = DataSyncRunStatus.CompletedWithErrors,
                InputFilePath = input,
                InputFileName = $"{Email}.csv",
                ErrorMessage = $"Could not save {Email}",
                Records = [new DataSyncRunRecord { EntityKind = "Customer", EntityId = customer.Id, ExternalKey = Email }],
                Issues = [new DataSyncIssue { Code = "phone", Field = "Phone", EntityKey = "#1001", Message = "Check +44 20 7946 0999", RawValue = "+44 20 7946 0999" }]
            });
            await db.SaveChangesAsync();
        }

        await RemoveAsync(customer, isHardDelete);

        File.Exists(input).ShouldBeFalse();
        await using var verify = _fixture.CreateDbContext();
        var run = await verify.DataSyncRuns.Include(r => r.Records).Include(r => r.Issues).SingleAsync();
        run.InputFilePath.ShouldBeNull();
        run.InputFileName!.ShouldNotContain("erase_me");
        run.ErrorMessage!.ShouldNotContain("erase_me");
        run.Records.ShouldAllBe(r => r.ExternalKey == null || !r.ExternalKey.Contains("erase_me"));
        var issue = run.Issues.ShouldHaveSingleItem();
        issue.RawValue.ShouldBeNull();
        issue.Message.ShouldNotContain("7946");
        issue.EntityKey.ShouldBe("#1001");
    }

    /// <summary>
    /// The run hears that it has to stop from its sign of life, or else finds out when it saves its result. Each case tests
    /// one of the two, so the sign of life stays away when the save must find out. With both at once, a run on SQL Server
    /// sometimes ended as failed: SqlClient reports a query that is cancelled halfway as a <c>SqlException</c>, and
    /// <see cref="DataSyncService"/> does not see that as a cancellation yet.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ExportThatIsRunning_EndsWithoutAFile(bool isHardDelete, bool isCancelledBeforeTheResultIsSaved)
    {
        var customer = await CreateCustomerAsync();
        var server = DataSyncTestServices.CreateServer(_fixture, new FakeDataSyncProcessor(export: async ct =>
        {
            await RemoveAsync(customer, isHardDelete);
            if (isCancelledBeforeTheResultIsSaved)
            {
                await Should.ThrowAsync<OperationCanceledException>(Task.Delay(TimeSpan.FromMinutes(2), ct));
            }
        }), heartbeatInterval: isCancelledBeforeTheResultIsSaved ? TimeSpan.FromSeconds(1) : TimeSpan.FromHours(1));
        var before = _files.GetLocalFiles().Select(f => f.FilePath).ToList();
        var run = await server.StartExportAsync(new StartDataSyncExportDto { EntityType = DataSyncEntityType.Customers }, null, null);

        await server.TryProcessNextQueuedRunAsync();

        var ended = (await _sync.GetRunAsync(run.ResultObject!.Id))!;
        ended.Status.ShouldBe(DataSyncRunStatus.Cancelled, ended.ErrorMessage);
        ended.StageMessage.ShouldBe("Stopped because a customer's data was erased or deleted during this export. Start the export again.");
        ended.HasExportArtifact.ShouldBeFalse();
        _files.GetLocalFiles().Select(f => f.FilePath).Except(before).ShouldBeEmpty();
    }

    private sealed record CustomerErasureResultView(List<string> Warnings);

    private async Task<List<string>> RemoveAsync(Customer customer, bool isHardDelete)
    {
        if (!isHardDelete)
        {
            return (await EraseAsync(customer)).Warnings;
        }

        var deleted = await _fixture.GetService<ICustomerService>().DeleteAsync(customer.Id);
        deleted.Success.ShouldBeTrue(string.Join("; ", deleted.Messages.Select(m => m.Message)));
        return [.. deleted.Messages.Where(m => m.ResultMessageType == ResultMessageType.Warning).Select(m => m.Message!)];
    }

    private async Task<CustomerErasureResultView> EraseAsync(Customer customer)
    {
        var erased = await _fixture.GetService<ICustomerPrivacyService>().EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customer.Id,
            Reason = "GDPR",
            ConfirmationEmail = Email
        });
        erased.Success.ShouldBeTrue(string.Join("; ", erased.Messages.Select(m => m.Message)));
        return new CustomerErasureResultView([.. erased.ResultObject!.Warnings]);
    }

    private async Task<Customer> CreateCustomerAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(Email, "Erasable", "Personname");
        customer.Phone = "+44 20 7946 0999";
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return customer;
    }

    private async Task<string> ExportCustomersAsync()
    {
        (await _sync.StartExportAsync(new StartDataSyncExportDto { EntityType = DataSyncEntityType.Customers }, null, null)).Success.ShouldBeTrue();
        (await _sync.TryProcessNextQueuedRunAsync()).ShouldBeTrue();
        await using var db = _fixture.CreateDbContext();
        return (await db.DataSyncRuns.SingleAsync()).OutputFilePath!;
    }

    private async Task<string> CreateFileAsync(string content, string fileName = "customers.csv")
    {
        var (_, path, stream) = await _files.CreateArtifactAsync("exports", fileName);
        await using (stream)
        {
            await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(content));
        }

        return path;
    }

    private async Task<Guid> AddRunAsync(DataSyncRunStatus status, string outputFilePath)
    {
        await using var db = _fixture.CreateDbContext();
        var run = new DataSyncRun
        {
            Direction = DataSyncDirection.Export,
            EntityType = DataSyncEntityType.Customers,
            Status = status,
            OutputFilePath = outputFilePath
        };
        db.DataSyncRuns.Add(run);
        await db.SaveChangesAsync();
        return run.Id;
    }
}
