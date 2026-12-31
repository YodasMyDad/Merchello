using System.Text;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Tests.DataSync;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// A customer is erased or deleted while an import waits for confirmation, waits in the queue or runs. An import without
/// the customer goes on as if nothing happened. One with the customer leaves nothing behind, and staff are told.
/// </summary>
[Collection("Integration Tests")]
public class CustomerErasureDuringImportTests
{
    private const string Email = "jo@example.com";
    private const string Csv = $"Email,First Name,Phone\n{Email},Jo,+44 20 7946 0999\n";
    private const string OtherCsv = "Email,First Name,Phone\nmaryjo@example.com,Mary,+44 20 7946 0111\n";

    // The customer is not among the samples that a session stores, so only the file tells.
    private static readonly string LongCsv =
        "Email,First Name,Phone\n" +
        string.Concat(Enumerable.Range(1, 60).Select(i => $"person{i}@example.org,Someone,\n")) +
        $"{Email},Jo,+44 20 7946 0999\n";

    private readonly ServiceTestFixture _fixture;
    private readonly IDataSyncService _sync;

    public CustomerErasureDuringImportTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _sync = _fixture.GetService<IDataSyncService>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportsOfACustomerWithALongerAddress_StillRun(bool isHardDelete)
    {
        var customer = await CreateCustomerAsync();
        var runId = await DataSyncTestServices.QueueImportAsync(_sync, OtherCsv);
        var waiting = await DataSyncTestServices.UploadCustomersAsync(_sync, OtherCsv);

        (await RemoveAsync(customer, isHardDelete)).ShouldBeEmpty();

        await _sync.TryProcessNextQueuedRunAsync();
        var run = (await _sync.GetRunAsync(runId))!;
        run.Status.ShouldBe(DataSyncRunStatus.Completed, run.ErrorMessage);
        await ShouldCommitAsync(waiting.Id);
    }

    // Control: this worked before marks existed too, and must keep working.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitingImportsThatHoldTheCustomer_AreCleared_AndStaffAreTold(bool isHardDelete)
    {
        var customer = await CreateCustomerAsync();
        var waiting = await DataSyncTestServices.UploadCustomersAsync(_sync, Csv);
        var queued = await DataSyncTestServices.QueueImportAsync(_sync, Csv);

        var warnings = await RemoveAsync(customer, isHardDelete);

        warnings.Count.ShouldBe(2);
        warnings.ShouldContain(w => w.StartsWith("An upload of customers from ") && w.Contains("was waiting for confirmation"));
        warnings.ShouldContain(w => w.Contains("was waiting in the queue") && w.Contains(queued.ToString()));
        await ShouldNotCommitAsync(waiting.Id);
        await _sync.TryProcessNextQueuedRunAsync();
        var run = (await _sync.GetRunAsync(queued))!;
        run.Status.ShouldBe(DataSyncRunStatus.Failed);
        run.ErrorMessage!.ShouldContain("Upload the file again without that customer.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductUploadOnAnotherServer_WaitsForConfirmation_AndCanStillBeImported(bool isHardDelete)
    {
        var customer = await CreateCustomerAsync();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("Handle,Title,Variant Price\nmug,Mug,5\n"));
        var session = (await _sync.CreateSessionFromUploadAsync(new CreateDataSyncUploadSessionParameters
        {
            Content = stream, FileName = "products.csv", EntityType = DataSyncEntityType.Products
        })).ResultObject!;

        List<string> warnings = [];
        await OnAnotherServerAsync(async () => warnings = await RemoveAsync(customer, isHardDelete));

        warnings.ShouldHaveSingleItem().ShouldContain("not on this server");
        (await GetSessionAsync(session.Id)).ColumnMappingsJson.ShouldNotBeNull();
        await ShouldCommitAsync(session.Id);
        (await GetRunAsync()).OptionsJson!.ShouldNotContain("erasureMarks", customMessage: "the file was checked and is clean");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UploadOnAnotherServerThatHoldsTheCustomer_IsClearedThere(bool isFirstUseTheCommit)
    {
        var customer = await CreateCustomerAsync();
        var session = await DataSyncTestServices.UploadCustomersAsync(_sync, LongCsv);
        var path = (await GetSessionAsync(session.Id)).ArtifactFilePath!;
        await OnAnotherServerAsync(() => RemoveAsync(customer, isHardDelete: false));

        var marked = await GetSessionAsync(session.Id);
        marked.ArtifactFilePath.ShouldBe(path);
        marked.TransformsJson!.ShouldNotContain("example", Case.Insensitive, "a mark must not hold the address");
        if (!isFirstUseTheCommit)
        {
            await _sync.DeleteUnusedLocalFilesAsync();
            File.Exists(path).ShouldBeFalse();
        }

        await ShouldNotCommitAsync(session.Id);
        File.Exists(path).ShouldBeFalse();
        var cleared = await GetSessionAsync(session.Id);
        $"{cleared.ColumnMappingsJson}{cleared.LastValidationJson}{cleared.DryRunPreviewJson}{cleared.TransformsJson}".ShouldBeEmpty();
    }

    // Control: this worked before marks existed too, and must keep working.
    [Fact]
    public async Task QueuedImportOnAnotherServerThatHoldsTheCustomer_NeverRuns()
    {
        var customer = await CreateCustomerAsync();
        var runId = await DataSyncTestServices.QueueImportAsync(_sync, LongCsv);
        await OnAnotherServerAsync(() => RemoveAsync(customer, isHardDelete: true));

        await _sync.TryProcessNextQueuedRunAsync();

        (await _sync.GetRunAsync(runId))!.Status.ShouldBe(DataSyncRunStatus.Failed);
        await using var db = _fixture.CreateDbContext();
        (await db.Customers.CountAsync()).ShouldBe(0, "the import must not create the customer again");
        (await db.DataSyncRuns.SingleAsync()).InputFilePath.ShouldBeNull();
    }

    [Fact]
    public async Task MarkOfAnUploadOnAnotherServer_MovesToTheRun_WhenItIsConfirmedWithoutTheFile()
    {
        var customer = await CreateCustomerAsync();
        var session = await DataSyncTestServices.UploadCustomersAsync(_sync, OtherCsv);
        await OnAnotherServerAsync(async () =>
        {
            await RemoveAsync(customer, isHardDelete: false);
            await ShouldNotCommitAsync(session.Id);
        });

        // Nothing was lost by the failed attempt.
        await ShouldCommitAsync(session.Id);
        await _sync.TryProcessNextQueuedRunAsync();
        (await GetRunAsync()).Status.ShouldBe(DataSyncRunStatus.Completed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunningImportThatHoldsTheCustomer_SavesNoValues_AndStaffAreTold(bool isHardDelete)
    {
        var customer = await CreateCustomerAsync();
        var runId = Guid.Empty;
        List<string> warnings = [];
        var server = DataSyncTestServices.CreateServer(_fixture, new FakeDataSyncProcessor(async context =>
        {
            // Saved by the import before the erasure, like the records that a processor saves with each batch
            await using (var db = _fixture.CreateDbContext())
            {
                db.DataSyncRunRecords.Add(CreateRecord(context, Guid.NewGuid(), "0044 20 7946 0999"));
                await db.SaveChangesAsync();
            }

            warnings = await RemoveAsync(customer, isHardDelete);
            context.SharedRecords.Add(CreateRecord(context, customer.Id, Email));
            context.SharedRecords.Add(CreateRecord(context, Guid.NewGuid(), "stock:1:2:3"));
            return new DataSyncProcessingResult
            {
                ItemsProcessed = 1, ItemsUpdated = 1,
                Issues =
                {
                    new DataSyncIssue
                    {
                        RunId = context.Run.Id, Code = "phone", Severity = DataSyncIssueSeverity.Warning, RowNumber = 2,
                        EntityKey = Email, Message = $"Phone of {Email} is odd", RawValue = "+44 20 7946 0999"
                    }
                }
            };
        }));
        runId = await DataSyncTestServices.QueueImportAsync(server, Csv);

        await server.TryProcessNextQueuedRunAsync();

        warnings.ShouldContain(w => w.Contains($"run {runId}") && w.Contains("may have created the customer again"));
        await using var verify = _fixture.CreateDbContext();
        var run = await verify.DataSyncRuns.Include(r => r.Issues).Include(r => r.Records).SingleAsync();
        run.ItemsUpdated.ShouldBe(1);
        run.StageMessage!.ShouldContain("may have created them again");
        var issue = run.Issues.ShouldHaveSingleItem();
        (issue.Code, issue.RowNumber, issue.EntityKey, issue.RawValue).ShouldBe(("phone", 2, null, null));
        issue.Message.ShouldNotContain("jo@");
        run.Records.Select(r => r.ExternalKey).OfType<string>().ShouldBe(["stock:1:2:3"]);
        if (run.ErrorReportFilePath is { } report)
        {
            var text = await File.ReadAllTextAsync(report);
            text.ShouldNotContain(Email);
            text.Replace(" ", "").ShouldNotContain("207946"); // Shorter, it could be part of an ID
        }

        // The mark goes with the next clean-up.
        await _sync.DeleteUnusedLocalFilesAsync();
        (await GetRunAsync()).OptionsJson.ShouldBeNull();
    }

    [Fact]
    public async Task RunningImportWithoutTheCustomer_KeepsItsReport()
    {
        var customer = await CreateCustomerAsync();
        List<string> warnings = [];
        var server = DataSyncTestServices.CreateServer(_fixture, new FakeDataSyncProcessor(async context =>
        {
            warnings = await RemoveAsync(customer, isHardDelete: false);
            return new DataSyncProcessingResult
            {
                ItemsProcessed = 1,
                Issues = { new DataSyncIssue { RunId = context.Run.Id, Code = "phone", EntityKey = "maryjo@example.com", Message = "Odd", RawValue = "+44" } }
            };
        }));
        await DataSyncTestServices.QueueImportAsync(server, OtherCsv);

        await server.TryProcessNextQueuedRunAsync();

        warnings.ShouldBeEmpty("this server has the file and saw that the customer is not in it");
        await using var db = _fixture.CreateDbContext();
        (await db.DataSyncIssues.SingleAsync()).RawValue.ShouldBe("+44");
        (await db.DataSyncRuns.SingleAsync()).StageMessage!.ShouldNotContain("created them again");
    }

    [Fact]
    public async Task RevertedImport_KeepsTheCorrectedUploadAndEarlierExports()
    {
        const string csv = "Email,First Name\nann@example.com,Ann\nbob@example.com,Bob\n";
        await CreateCustomerAsync();
        var wrong = await DataSyncTestServices.QueueImportAsync(_sync, csv);
        await _sync.TryProcessNextQueuedRunAsync();
        var export = await _sync.StartExportAsync(new StartDataSyncExportDto { EntityType = DataSyncEntityType.Customers }, null, null);
        await _sync.TryProcessNextQueuedRunAsync();
        var corrected = await DataSyncTestServices.UploadCustomersAsync(_sync, csv);

        (await _sync.RevertRunAsync(wrong)).Success.ShouldBeTrue();

        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Customers.Select(c => c.Email).ToListAsync()).ShouldBe([Email], "the revert did delete what the import created");
        }

        (await _sync.GetRunAsync(export.ResultObject!.Id))!.HasExportArtifact.ShouldBeTrue();
        await ShouldCommitAsync(corrected.Id);
    }

    // Control: this worked before marks existed too, and must keep working.
    [Fact]
    public async Task DeleteThatKeepsImportData_LeavesDataSyncAlone_AndTheUsualDeleteDoesNot()
    {
        var customers = _fixture.GetService<ICustomerService>();
        var first = await CreateCustomerAsync();
        var session = await DataSyncTestServices.UploadCustomersAsync(_sync, Csv);

        (await customers.DeleteAsync(new DeleteCustomerParameters { CustomerId = first.Id, KeepImportData = true })).Success.ShouldBeTrue();
        (await GetSessionAsync(session.Id)).ArtifactFilePath.ShouldNotBeNull();

        var second = await CreateCustomerAsync();
        (await customers.DeleteAsync(second.Id)).Success.ShouldBeTrue();
        (await GetSessionAsync(session.Id)).ArtifactFilePath.ShouldBeNull();
    }

    /// <summary>
    /// The removal reads the stored files after it has looked for running imports. An import that starts in between must
    /// look for itself.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueuedImportThatStartsDuringTheFileCheck_StopsByItself_AndStaffAreTold(bool isFileOnAnotherServer)
    {
        var customer = await CreateCustomerAsync();
        var isImported = false;
        var server = DataSyncTestServices.CreateServer(_fixture, new FakeDataSyncProcessor(_ =>
        {
            isImported = true;
            return Task.FromResult(new DataSyncProcessingResult());
        }));
        var runId = await DataSyncTestServices.QueueImportAsync(server, LongCsv);
        var hasStarted = false;
        var files = new HookedArtifactService(Files, async open =>
        {
            if (!hasStarted)
            {
                hasStarted = true;
                (await server.TryProcessNextQueuedRunAsync()).ShouldBeTrue();
            }

            return isFileOnAnotherServer ? null : await open();
        });

        var warnings = await EraseAsync(customer, files);

        isImported.ShouldBeFalse("the file holds the customer");
        warnings.ShouldContain(w => w.Contains(runId.ToString()) && w.Contains("held this customer") && w.Contains("Upload the file again"));
        var run = await GetRunAsync();
        (run.Status, run.InputFilePath).ShouldBe((DataSyncRunStatus.Failed, null));

        // The mark goes with the next clean-up.
        await _sync.DeleteUnusedLocalFilesAsync();
        (await GetRunAsync()).OptionsJson.ShouldBeNull();
    }

    /// <summary>
    /// The import then has a run that did not exist when the removal listed the files.
    /// </summary>
    [Fact]
    public async Task UploadConfirmedOnItsServerDuringTheFileCheck_DoesNotCreateTheCustomerAgain()
    {
        var customer = await CreateCustomerAsync();
        var session = await DataSyncTestServices.UploadCustomersAsync(_sync, LongCsv);
        var isConfirmed = false;
        var files = new HookedArtifactService(Files, async _ =>
        {
            if (!isConfirmed)
            {
                isConfirmed = true;
                await ShouldCommitAsync(session.Id);
            }

            return null; // Not on this server.
        });

        await EraseAsync(customer, files);
        await _sync.TryProcessNextQueuedRunAsync();

        (await GetRunAsync()).Status.ShouldBe(DataSyncRunStatus.Failed);
        await using var db = _fixture.CreateDbContext();
        (await db.Customers.CountAsync(c => c.Email == Email)).ShouldBe(0);
    }

    [Fact]
    public async Task QueuedImportWithoutTheCustomer_ThatStartsDuringTheFileCheck_GoesOn()
    {
        var customer = await CreateCustomerAsync();
        await DataSyncTestServices.QueueImportAsync(_sync, OtherCsv);
        var hasStarted = false;
        var files = new HookedArtifactService(Files, async open =>
        {
            if (!hasStarted)
            {
                hasStarted = true;
                await _sync.TryProcessNextQueuedRunAsync();
            }

            return await open();
        });

        (await EraseAsync(customer, files)).ShouldBeEmpty();

        var run = await GetRunAsync();
        (run.Status, run.ItemsCreated).ShouldBe((DataSyncRunStatus.Completed, 1));
        run.StageMessage!.ShouldNotContain("created them again");
        run.OptionsJson?.ShouldNotContain("erasureMarks");
    }

    /// <summary>
    /// Servers that do not share their data protection keys. The import cannot know, so it says that it may have happened.
    /// </summary>
    [Fact]
    public async Task QueuedImportOnAServerThatCannotReadTheMark_TellsStaff()
    {
        var customer = await CreateCustomerAsync();
        await DataSyncTestServices.QueueImportAsync(_sync, LongCsv);
        await EraseAsync(customer, new HookedArtifactService(Files, _ => Task.FromResult<Stream?>(null)), new EphemeralDataProtectionProvider());

        await _sync.TryProcessNextQueuedRunAsync();

        var run = await GetRunAsync();
        run.StageMessage!.ShouldContain("may have created them again");
        await using var db = _fixture.CreateDbContext();
        (await db.DataSyncRunRecords.CountAsync(r => r.ExternalKey == Email)).ShouldBe(0);
    }

    [Theory]
    [InlineData("_jo_@example.com")]
    [InlineData("-jo@example.com")]
    [InlineData("jo_@example.com")]
    [InlineData("jo.o'neil@example.com")]
    [InlineData("jo/sales@example.com")]
    [InlineData("jo@bücher.example")]
    [InlineData("用户@example.com")]
    public async Task UploadOnAnotherServer_IsClearedForEveryKindOfAddress(string email)
    {
        var customer = await CreateCustomerAsync(email);
        await DataSyncTestServices.QueueImportAsync(_sync, LongCsv.Replace(Email, email));
        await OnAnotherServerAsync(() => RemoveAsync(customer, isHardDelete: false));

        await _sync.TryProcessNextQueuedRunAsync();

        await using var db = _fixture.CreateDbContext();
        (await db.Customers.CountAsync(c => c.Email == email)).ShouldBe(0, (await GetRunAsync()).StageMessage);
    }

    /// <summary>
    /// "_jo@example.com" is Jo in Markdown, or someone else. Their data stays, and staff are asked to look.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportWithAnAddressThatCanBeSomeoneElses_StillRuns_AndStaffAreTold(bool isFileOnAnotherServer)
    {
        const string csv = "Email,First Name\n_jo@example.com,Someone\n";
        var customer = await CreateCustomerAsync();
        var waiting = await DataSyncTestServices.UploadCustomersAsync(_sync, csv);
        var runId = await DataSyncTestServices.QueueImportAsync(_sync, csv);

        List<string> warnings = [];
        if (isFileOnAnotherServer)
        {
            await OnAnotherServerAsync(async () => warnings = await RemoveAsync(customer, isHardDelete: false));
        }
        else
        {
            warnings = await RemoveAsync(customer, isHardDelete: false);
        }

        // What a session stores is in the database, so every server sees it.
        warnings.ShouldContain(w => w.StartsWith("These may hold this customer") && w.Contains("upload of customers from "));
        if (!isFileOnAnotherServer)
        {
            warnings.ShouldHaveSingleItem().ShouldContain($"run {runId}");
        }

        await _sync.TryProcessNextQueuedRunAsync();
        var run = await GetRunAsync();
        (run.Status, run.ItemsCreated).ShouldBe((DataSyncRunStatus.Completed, 1));
        run.StageMessage!.ShouldContain("can also be read as someone else's");
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.DataSyncRunRecords.CountAsync(r => r.ExternalKey == "_jo@example.com")).ShouldBe(1);
        }

        // Once checked, the mark goes and the message stays.
        await _sync.DeleteUnusedLocalFilesAsync();
        run = await GetRunAsync();
        run.OptionsJson?.ShouldNotContain("erasureMarks");
        run.InputFilePath.ShouldNotBeNull();
        run.StageMessage!.Split("can also be read as").Length.ShouldBe(2);
        await ShouldCommitAsync(waiting.Id);
    }

    [Fact]
    public async Task TwoRemovalsDuringOneImport_BothLeaveNothing()
    {
        var first = await CreateCustomerAsync();
        var second = await CreateCustomerAsync("ann@example.com");
        var server = DataSyncTestServices.CreateServer(_fixture, new FakeDataSyncProcessor(async context =>
        {
            await RemoveAsync(first, isHardDelete: false);
            await RemoveAsync(second, isHardDelete: true);
            return new DataSyncProcessingResult
            {
                ItemsProcessed = 1,
                Issues = { new DataSyncIssue { RunId = context.Run.Id, Code = "x", EntityKey = "ann@example.com", Message = Email, RawValue = "+44" } }
            };
        }));
        await DataSyncTestServices.QueueImportAsync(server, LongCsv + "ann@example.com,Ann,\n");

        await server.TryProcessNextQueuedRunAsync();

        await using var db = _fixture.CreateDbContext();
        var issue = await db.DataSyncIssues.SingleAsync();
        $"{issue.EntityKey}{issue.Message}{issue.RawValue}".ShouldNotContain("@");
    }

    private IDataSyncArtifactService Files => _fixture.GetService<IDataSyncArtifactService>();

    private async Task<List<string>> EraseAsync(Customer customer, IDataSyncArtifactService files, IDataProtectionProvider? keys = null)
    {
        using var scope = _fixture.CreateScope();
        object[] arguments = keys == null ? [files] : [files, keys];
        var privacy = ActivatorUtilities.CreateInstance<CustomerPrivacyService>(scope.ServiceProvider, arguments);
        var erased = await privacy.EraseCustomerAsync(new EraseCustomerParameters { CustomerId = customer.Id, Reason = "GDPR" });
        erased.Success.ShouldBeTrue(string.Join("; ", erased.Messages.Select(m => m.Message)));
        return [.. erased.ResultObject!.Warnings];
    }

    private static DataSyncRunRecord CreateRecord(DataSyncProcessingContext context, Guid entityId, string key) => new()
    {
        RunId = context.Run.Id, EntityKind = "Customer", EntityId = entityId, Action = DataSyncRecordAction.Updated, ExternalKey = key
    };

    /// <summary>
    /// Runs the code on a server that has none of the stored files.
    /// </summary>
    private async Task OnAnotherServerAsync(Func<Task> action)
    {
        List<string> paths;
        await using (var db = _fixture.CreateDbContext())
        {
            paths =
            [
                .. await db.DataSyncSessions.Where(s => s.ArtifactFilePath != null).Select(s => s.ArtifactFilePath!).ToListAsync(),
                .. await db.DataSyncRuns.Where(r => r.InputFilePath != null).Select(r => r.InputFilePath!).ToListAsync()
            ];
        }

        paths = [.. paths.Distinct()];
        paths.ShouldNotBeEmpty();
        paths.ForEach(p => File.Move(p, p + ".elsewhere"));
        await action();
        paths.ForEach(p => File.Move(p + ".elsewhere", p));
    }

    private async Task ShouldCommitAsync(Guid sessionId)
    {
        var commit = await _sync.CommitSessionAsync(sessionId, "user", "User");
        commit.Success.ShouldBeTrue(string.Join("; ", commit.Messages.Select(m => m.Message)));
    }

    private async Task ShouldNotCommitAsync(Guid sessionId)
    {
        var commit = await _sync.CommitSessionAsync(sessionId, "user", "User");
        commit.Success.ShouldBeFalse();
        commit.Messages.ShouldContain(m => m.Message!.Contains("Upload the file again"));
    }

    private async Task<DataSyncSession> GetSessionAsync(Guid id)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.DataSyncSessions.AsNoTracking().SingleAsync(s => s.Id == id);
    }

    private async Task<DataSyncRun> GetRunAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.DataSyncRuns.AsNoTracking().SingleAsync();
    }

    private async Task<Customer> CreateCustomerAsync(string email = Email)
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(email, "Jo", "Bloggs");
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return customer;
    }

    private async Task<List<string>> RemoveAsync(Customer customer, bool isHardDelete)
    {
        if (isHardDelete)
        {
            var deleted = await _fixture.GetService<ICustomerService>().DeleteAsync(customer.Id);
            deleted.Success.ShouldBeTrue();
            return [.. deleted.Messages.Where(m => m.ResultMessageType == ResultMessageType.Warning).Select(m => m.Message!)];
        }

        var erased = await _fixture.GetService<ICustomerPrivacyService>().EraseCustomerAsync(
            new EraseCustomerParameters { CustomerId = customer.Id, Reason = "GDPR" });
        erased.Success.ShouldBeTrue(string.Join("; ", erased.Messages.Select(m => m.Message)));
        return [.. erased.ResultObject!.Warnings];
    }
}
