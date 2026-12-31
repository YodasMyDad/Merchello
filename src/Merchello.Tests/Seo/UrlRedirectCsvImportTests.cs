using System.Diagnostics;
using System.Text;
using Merchello.Core.Seo.Dtos;
using Merchello.Core.Seo.Models;
using Merchello.Core.Seo.Services;
using Merchello.Core.Seo.Services.Interfaces;
using Merchello.Core.Seo.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.Seo;

/// <summary>
/// A big file is saved in short batches: other writers get their turn, and a file that stopped halfway can be imported again.
/// </summary>
[Collection("Integration Tests")]
public class UrlRedirectCsvImportTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ITestOutputHelper _output;

    public UrlRedirectCsvImportTests(ServiceTestFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task BigFile_IsSavedInShortTransactions()
    {
        await using (var db = _fixture.CreateDbContext())
        {
            db.UrlRedirects.AddRange(Enumerable.Range(0, 5_000).Select(i => new UrlRedirect { SourcePath = $"/kept/{i}", TargetPath = $"/shop/{i}" }));
            await db.SaveChangesAsync();
        }

        var transactions = new TransactionTimer();

        var stopwatch = Stopwatch.StartNew();
        var summary = await ImportAsync(BuildCsv(5_000), transactions);

        _output.WriteLine($"{stopwatch.Elapsed.TotalSeconds:0.0} s, {transactions.Durations.Count} transactions, longest {transactions.Durations.Max().TotalSeconds:0.00} s");
        (summary.CreatedCount, summary.ErrorCount, summary.NotProcessedCount).ShouldBe((5_000, 0, 0));
        transactions.Durations.Count.ShouldBeGreaterThanOrEqualTo(10);
        transactions.RowsPerTransaction.Max().ShouldBeLessThanOrEqualTo(500);
        await using var after = _fixture.CreateDbContext();
        (await after.UrlRedirects.CountAsync()).ShouldBe(10_000);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportThatStopsHalfway_SaysSo_AndTheSameFileFinishesIt(bool isOverwriting)
    {
        var csv = BuildCsv(1_200);

        var stopped = await ImportAsync(csv, new FailFromTransaction(3), isOverwriting);

        (stopped.CreatedCount, stopped.NotProcessedCount).ShouldBe((1_000, 200));
        (await StateAsync()).Count.ShouldBe(1_000);

        var finished = await ImportAsync(csv, isOverwriting: isOverwriting);

        finished.ShouldSatisfyAllConditions(
            r => r.CreatedCount.ShouldBe(200),
            r => (isOverwriting ? r.UpdatedCount : r.SkippedCount).ShouldBe(1_000),
            r => r.NotProcessedCount.ShouldBe(0));
        var resumed = await StateAsync();
        _fixture.ResetDatabase();
        await ImportAsync(csv);
        resumed.ShouldBe(await StateAsync(), "the same as an import that did not stop");
    }

    /// <summary>
    /// Guards the difference with an import that stops halfway, which is a success with a count of what is left.
    /// </summary>
    [Fact]
    public async Task ImportThatFailsBeforeAnythingIsSaved_IsAnError()
    {
        var service = CreateService(new FailFromTransaction(1));

        var result = await service.ImportRedirectsCsvAsync(Parameters(BuildCsv(10), isOverwriting: false));

        result.Success.ShouldBeFalse();
        (await StateAsync()).ShouldBeEmpty();
    }

    /// <summary>
    /// Guards the split into batches: earlier releases saw all rows in one transaction, and the result must stay the same.
    /// </summary>
    [Fact]
    public async Task RowsOfDifferentBatches_AreStillJoinedToOneRedirect_AndLoopsAreRefused()
    {
        // a -> b in the first batch, b -> c in the second, c -> a in the last
        var rows = Enumerable.Range(0, 1_100).Select(i => $"/filler/{i},/filled/{i}").ToList();
        rows[10] = "/a,/b";
        rows[600] = "/b,/c";
        rows[1_050] = "/c,/a";
        var csv = "sourcePath,targetPath\n" + string.Join('\n', rows);

        var first = await ImportAsync(csv);
        var once = await StateAsync();
        await ImportAsync(csv, isOverwriting: true);

        once.ShouldContain("/a -> /c 301");
        once.ShouldContain("/b -> /c 301");
        once.ShouldNotContain(r => r.StartsWith("/c "));
        first.Errors.ShouldHaveSingleItem().ShouldBe("Row 1052: Redirect from '/c' to '/a' would create a redirect loop.");
        (await StateAsync()).ShouldBe(once, "importing a file twice is importing it once");
    }

    /// <summary>
    /// Compares the import with creating the same redirects one by one, for redirects in several languages that point to
    /// each other. Guards the rewrite of the import, which must not change its result.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task AnImport_GivesTheSameRedirectsAsAddingThemByHand(int seed)
    {
        var random = new Random(seed);
        string[] cultures = ["", "da", "da-DK", "en-US"];
        var rows = Enumerable.Range(0, 120)
            .Select(_ => (Source: $"/p{random.Next(12)}", Target: $"/p{random.Next(12)}", Culture: cultures[random.Next(cultures.Length)]))
            .Where(r => r.Source != r.Target)
            .ToList();
        var service = _fixture.GetService<IUrlRedirectService>();
        foreach (var (source, target, culture) in rows)
        {
            await service.CreateRedirectAsync(new CreateUrlRedirectParameters { SourcePath = source, TargetPath = target, Culture = culture, StatusCode = 301 });
        }

        var byHand = await StateAsync();
        _fixture.ResetDatabase();
        await ImportAsync("sourcePath,targetPath,culture\n" + string.Join('\n', rows.Select(r => $"{r.Source},{r.Target},{r.Culture}")));

        byHand.Count.ShouldBeGreaterThan(8);
        (await StateAsync()).ShouldBe(byHand);
    }

    private static string BuildCsv(int rows) =>
        "sourcePath,targetPath\n" + string.Join('\n', Enumerable.Range(0, rows).Select(i => $"/old/{i},/new/{i % 700}"));

    private async Task<UrlRedirectCsvImportResultDto> ImportAsync(string csv, IInterceptor? interceptor = null, bool isOverwriting = false)
    {
        var result = await CreateService(interceptor).ImportRedirectsCsvAsync(Parameters(csv, isOverwriting));
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        return result.ResultObject!;
    }

    private static ImportUrlRedirectsCsvParameters Parameters(string csv, bool isOverwriting) =>
        new() { CsvStream = new MemoryStream(Encoding.UTF8.GetBytes(csv)), OverwriteExisting = isOverwriting };

    private UrlRedirectService CreateService(IInterceptor? interceptor) =>
        ActivatorUtilities.CreateInstance<UrlRedirectService>(
            _fixture.CreateScope().ServiceProvider,
            InterceptedScopeProviderFactory.Create(_fixture, interceptor == null ? [] : [interceptor]));

    private async Task<List<string>> StateAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return (await db.UrlRedirects.AsNoTracking().ToListAsync())
            .Select(r => $"{r.SourcePath} -> {r.TargetPath} {r.StatusCode} {r.Culture}".TrimEnd())
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Measures how long each write that saves redirects has its transaction, and how many redirects it saves.
    /// </summary>
    private sealed class TransactionTimer : SaveChangesInterceptor
    {
        private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
        private TimeSpan _start;

        public List<TimeSpan> Durations { get; } = [];

        public List<int> RowsPerTransaction { get; } = [];

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            _start = _stopwatch.Elapsed;
            return ValueTask.FromResult(result);
        }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            Durations.Add(_stopwatch.Elapsed - _start);
            RowsPerTransaction.Add(result);
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>
    /// From the given save on, the database no longer answers.
    /// </summary>
    private sealed class FailFromTransaction(int number) : SaveChangesInterceptor
    {
        private int _saves;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            ++_saves >= number ? throw new DbUpdateException("The database is locked.") : ValueTask.FromResult(result);
    }
}
