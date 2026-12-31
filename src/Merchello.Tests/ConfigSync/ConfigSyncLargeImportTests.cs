using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.Settings.Factories;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.ConfigSync;

/// <summary>
/// Other saves wait for an import and give up after 25 seconds, so a large one must not take long. A clock would also
/// measure how busy the computer is, so these tests compare a small and a large file in the same run. The number of
/// queries must stay the same, writes may grow with the number of rows, and so may the time spent outside the database.
/// </summary>
[Collection("Integration Tests")]
public class ConfigSyncLargeImportTests(ServiceTestFixture fixture, ITestOutputHelper output) : IClassFixture<ServiceTestFixture>
{
    private const int MinRounds = 3;
    private const int MaxRounds = 10;

    /// <summary>
    /// For a step that is slow for each row. The test needs about 10 seconds, or a minute when the computer is very busy. The
    /// test run itself stops a test after 5 minutes, without a message.
    /// </summary>
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(3);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task LargeImport_IsFast_AndIsInTheAuditTrail()
    {
        // About a second for 3,300 rows. A query per row made it a minute.
        const int few = 30;
        const int many = 300;
        var create = new Comparison(many / few);
        for (var round = 0; round < MinRounds || (round < MaxRounds && !create.KeepsPace); round++)
        {
            await ResetAsync();
            create.Small.Add(await ImportAsync(TaxRatesAndReturnReasons(few)));
            await ResetAsync();
            create.Large.Add(await ImportAsync(TaxRatesAndReturnReasons(many)));
        }

        ShouldNotSlowDown("create", create);
        await using var check = fixture.CreateDbContext();
        var entry = await check.AuditTrailEntries.SingleAsync(e => e.EntityType == "StoreConfiguration");
        entry.ActionDescription!.ShouldContain($"{10 + many} created");
    }

    [Fact]
    public async Task EveryList_IsFast()
    {
        const int few = 250;
        const int many = 2000;
        Dictionary<string, Comparison> steps = [];
        using var limit = new CancellationTokenSource(Limit);
        try
        {
            for (var round = 0; round == 0 || (round < MaxRounds && !steps.Values.All(s => s.KeepsPace)); round++)
            {
                foreach (var count in new[] { few, few, few, many })
                {
                    await ResetAsync();
                    await AddAsync("create", count, "x", r => r.CreateCount);
                    await AddAsync("unchanged", count, "x", r => r.UnchangedCount);
                    await AddAsync("update", count, "y", r => r.UpdateCount);
                }
            }
        }
        catch (Exception ex) when (limit.IsCancellationRequested)
        {
            var finished = steps.SelectMany(s => s.Value.Small.Concat(s.Value.Large).Select(m => $"{s.Key}: {m}"));
            throw new TimeoutException($"The imports took more than {Limit.TotalMinutes} minutes, so a step is slow for each row. Finished: {string.Join("; ", finished)}", ex);
        }

        foreach (var (what, step) in steps)
        {
            ShouldNotSlowDown(what, step);
        }

        async Task AddAsync(string what, int count, string text, Func<ConfigSyncDiffResultDto, int> getCount)
        {
            var measurement = await ImportAsync(Big(count, text), limit.Token);
            getCount(measurement.Result).ShouldBe(count * 6);
            steps.TryAdd(what, new Comparison(many / few));
            (count == few ? steps[what].Small : steps[what].Large).Add(measurement);
        }
    }

    private void ShouldNotSlowDown(string what, Comparison step)
    {
        output.WriteLine($"{what}, {step.Large.Count} rounds: {step.Small.MinBy(m => m.OwnTime)}; {step.TimesTheRows} times the rows: {step.Large.MinBy(m => m.OwnTime)}");
        var small = step.Small[0];
        step.Large.ShouldAllBe(m => m.Queries == small.Queries);
        step.Large.ShouldAllBe(m => m.Commands <= small.Commands * step.TimesTheRows);
        step.KeepsPace.ShouldBeTrue($"{what}: the time per row must not grow with the number of rows");
    }

    private async Task ResetAsync()
    {
        fixture.ResetDatabase();
        await using var db = fixture.CreateDbContext();
        db.Add(new MerchelloStoreFactory().CreateStore("default", "Shop", "EUR", "DE", isDefault: true));
        await db.SaveChangesAsync();
    }

    private static StoreConfigSnapshotDto TaxRatesAndReturnReasons(int ratesPerGroup)
    {
        var file = new StoreConfigSnapshotDto { StoreSettings = null };
        for (var g = 0; g < 10; g++)
        {
            file.TaxGroups.Add(new ConfigSyncTaxGroupDto
            {
                Id = Guid.NewGuid(), Name = $"T{g}", TaxPercentage = 1,
                Rates = Enumerable.Range(0, ratesPerGroup).Select(r => new ConfigSyncTaxGroupRateDto { Id = Guid.NewGuid(), CountryCode = "US", RegionCode = $"R{r}", TaxPercentage = 2 }).ToList()
            });
        }

        file.ReturnReasons = Enumerable.Range(0, ratesPerGroup).Select(i => new ConfigSyncReturnReasonDto { Name = $"Reason {i}" }).ToList();
        return file;
    }

    private static StoreConfigSnapshotDto Big(int count, string text)
    {
        var file = new StoreConfigSnapshotDto { StoreSettings = null };
        for (var i = 0; i < count; i++)
        {
            file.TaxGroups.Add(new() { Id = ConfigSyncSampleData.Id($"t{i}"), Name = $"T{i}", TaxPercentage = text.Length + (text == "y" ? 1 : 0), Rates = [new() { Id = ConfigSyncSampleData.Id($"r{i}"), CountryCode = "FR", TaxPercentage = 3 }] });
            file.Markets.Add(new() { Id = ConfigSyncSampleData.Id($"m{i}"), Name = $"M{i} {text}", Alias = $"m{i}", CurrencyCode = "EUR", CountryCodes = ["FR", "DE"] });
            file.CustomOrderStatuses.Add(new() { Id = ConfigSyncSampleData.Id($"s{i}"), Name = $"S{i} {text}", Alias = $"s{i}" });
            file.ReturnReasons.Add(new() { Id = ConfigSyncSampleData.Id($"rr{i}"), Name = $"R{i}", Description = text });
            file.DocumentTemplates.Add(new() { Id = ConfigSyncSampleData.Id($"d{i}"), Name = $"D{i} {text}", Alias = $"d{i}", TemplateType = "Print", OutputFormat = "Html", ViewPath = "~/Views/Merchello/Print/A.cshtml" });
            file.EmailTemplates.Add(new() { Id = ConfigSyncSampleData.Id($"e{i}"), Name = $"E{i}", Topic = "order.created", TemplatePath = "Order.cshtml", SubjectExpression = text });
        }

        return file;
    }

    private async Task<Measurement> ImportAsync(StoreConfigSnapshotDto snapshot, CancellationToken ct = default)
    {
        var file = JsonSerializer.Deserialize<StoreConfigSnapshotDto>(JsonSerializer.Serialize(snapshot, Web), Web)!;
        var counter = new QueryCountingInterceptor();
        var database = new DatabaseTimeInterceptor();
        using var scope = fixture.CreateScope();
        var service = ActivatorUtilities.CreateInstance<StoreConfigSyncService>(scope.ServiceProvider, fixture.CreateScopeProvider(counter, database));

        var watch = Stopwatch.StartNew();
        var result = await service.ImportAsync(new ConfigSyncImportRequestDto { Snapshot = file, DryRun = false }, ct);
        var elapsed = watch.Elapsed;

        result.Success.ShouldBeTrue(string.Join(" ", result.Messages.Select(m => m.Message)));
        counter.Count.ShouldBeGreaterThan(0);
        return new Measurement(result.ResultObject!, elapsed - database.Elapsed, elapsed, counter.Count, database.Commands);
    }

    /// <param name="OwnTime">Without the time that the database needed.</param>
    private sealed record Measurement(ConfigSyncDiffResultDto Result, TimeSpan OwnTime, TimeSpan Elapsed, int Queries, int Commands)
    {
        public override string ToString() =>
            $"{OwnTime.TotalMilliseconds:0} ms of {Elapsed.TotalMilliseconds:0} ms, {Queries} queries, {Commands} commands";
    }

    private sealed class Comparison(int timesTheRows)
    {
        public int TimesTheRows => timesTheRows;
        public List<Measurement> Small { get; } = [];
        public List<Measurement> Large { get; } = [];

        /// <summary>The fastest of the rounds counts: that is the one the rest of the computer disturbed least.</summary>
        public bool KeepsPace => Large.Min(m => m.OwnTime) < Small.Min(m => m.OwnTime) * timesTheRows * 3;
    }

    /// <summary>Adds up how long the database was busy with commands and commits.</summary>
    private sealed class DatabaseTimeInterceptor : DbCommandInterceptor, IDbTransactionInterceptor
    {
        public TimeSpan Elapsed { get; private set; }
        public int Commands { get; private set; }

        public override DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData eventData, DbDataReader result) => Add(eventData, result);

        public override int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result) => Add(eventData, result);

        public override object? ScalarExecuted(DbCommand command, CommandExecutedEventData eventData, object? result) => Add(eventData, result);

        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Add(eventData, result));

        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Add(eventData, result));

        public override ValueTask<object?> ScalarExecutedAsync(DbCommand command, CommandExecutedEventData eventData, object? result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Add(eventData, result));

        public void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) => Elapsed += eventData.Duration;

        public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            Elapsed += eventData.Duration;
            return Task.CompletedTask;
        }

        private T Add<T>(CommandExecutedEventData eventData, T result)
        {
            Elapsed += eventData.Duration;
            Commands++;
            return result;
        }
    }
}
