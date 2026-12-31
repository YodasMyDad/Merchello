using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Shouldly;

namespace Merchello.Tests.DataSync;

/// <summary>
/// Blanks the cells of our own export and compares the whole database after each import. Records do not affect each other,
/// so one import checks a cell of every record. When it does anything unexpected, its cells are checked again one by one,
/// so that a problem always names its own column and row.
/// </summary>
internal sealed partial class BlankCellMatrix(ServiceTestFixture fixture, BlankCellSource source, DataSyncUpdateMode mode, bool isConfirmed)
{
    private const int MaxProblems = 20;

    /// <summary>
    /// A row without one of these cannot be imported at all, so the preview refuses the file.
    /// </summary>
    private static readonly HashSet<string> Required =
    [
        "Handle", "Title", "Variant SKU", "SKU", "Email", "Shipping Option", "Country Code", "Name", "rating", "product_handle", "body"
    ];

    private readonly DataSyncTestRunner _runner = new(fixture);
    private readonly HashSet<string> _checked = [];
    private readonly List<string> _problems = [];
    private readonly Dictionary<string, List<(int Row, string Column)>> _filledCells = [];
    private List<string> _headers = [];
    private List<Dictionary<string, string>> _rows = [];
    private List<ExportedRecord> _records = [];
    private DatabaseSnapshot _before = null!;
    private int _copies;

    /// <summary>
    /// Blanks each column in the whole file, once with nothing and once with spaces, and all optional columns together.
    /// </summary>
    public async Task CheckColumnsAsync()
    {
        _checked.Clear();
        await SeedAsync(copies: 1);
        await CheckAsync([new BlankCells("every column that is not required", null, null, [.. _headers.Where(h => !Required.Contains(h))])]);
        foreach (var header in _headers)
        {
            await CheckAsync([new BlankCells($"\"{header}\" in all rows", null, null, [header])]);
            await CheckAsync([new BlankCells($"\"{header}\" in all rows, with spaces", null, null, [header], " \u00A0\t")]);
        }

        _checked.Count.ShouldBe(1 + (2 * _headers.Count));
        _problems.ShouldBeEmpty();
    }

    /// <summary>
    /// Blanks every filled cell on its own.
    /// </summary>
    public async Task CheckCellsAsync()
    {
        _checked.Clear();
        await SeedAsync(source.Copies);

        // Copies of a record share its cells, so that a record with many rows does not need many imports
        var cells = _records.Where(r => r.Name == r.Original).ToDictionary(r => r.Name, r => new Queue<(int Row, string Column, string Name)>(
            FilledCells(r).Select(c => (c.Row, c.Column, $"\"{c.Column}\" in row {c.Row + 1} of '{r.Name}' ({Summary(r.Rows[c.Row])})"))));
        var expected = cells.Values.Sum(c => c.Count);
        expected.ShouldBeGreaterThan(0);
        while (cells.Values.Any(c => c.Count > 0))
        {
            var batch = new List<BlankCells>();
            foreach (var record in _records)
            {
                if (cells[record.Original].TryDequeue(out var cell))
                {
                    batch.Add(new BlankCells(cell.Name, record.Name, cell.Row, [cell.Column]));
                }
            }

            await CheckAsync(batch);
        }

        _checked.Count.ShouldBe(expected);
        _problems.ShouldBeEmpty();
    }

    /// <summary>
    /// The required columns are first, because a refused file needs another preview for its other cells.
    /// </summary>
    private List<(int Row, string Column)> FilledCells(ExportedRecord record) =>
    [
        .. from header in _headers.OrderBy(h => !Required.Contains(h))
           from row in Enumerable.Range(0, record.Rows.Count)
           where _rows[record.Rows[row]][header].Length > 0
           select (row, header)
    ];

    private async Task CheckAsync(IReadOnlyList<BlankCells> batch)
    {
        if (batch.Count == 0)
        {
            return;
        }

        var csv = Write(batch);
        var document = Parse(csv);
        var preview = await _runner.PreviewAsync(source.Type, csv, o => o.UpdateMode = mode);
        if (!preview.Validation!.IsValid)
        {
            await CheckRefusedAsync(batch, document, preview.Validation.Issues.Where(i => i.Severity == DataSyncIssueSeverity.Error).ToList());
            return;
        }

        var shown = DataSyncTestRunner.Losses(preview);
        var losing = isConfirmed && batch.Count > 1 && shown.Length > 0 ? await FindLosingRecordsAsync(document, preview) : [];
        var run = await _runner.RunAsync(preview, clearBlankValues: isConfirmed);
        var after = await DatabaseSnapshot.CaptureAsync(fixture);
        var changes = _before.DifferencesTo(after)
            .Where(d => !d.Contains(".DateUpdated") && !d.Contains(".UpdateDate:") && !d.StartsWith("merchelloAuditTrail", StringComparison.Ordinal))
            .ToList();

        List<string> found = [];
        var isExpected = !isConfirmed ? changes.Count == 0
            : batch.Count == 1 ? (shown.Length > 0) == (changes.Count > 0)
            : FindChangedRecords(changes, after).SetEquals(losing);
        if (!isExpected)
        {
            found.Add($"{changes.Count} change(s), the preview showed [{shown}]: {string.Join("; ", changes.Take(3).Select(c => c[..Math.Min(c.Length, 300)]))}");
        }

        if (isConfirmed && shown.Length > 0)
        {
            // The result repeats what the preview showed, and nothing is left for the next import
            if (run.Summary?.VerificationMessage?.Contains(shown, StringComparison.Ordinal) != true)
            {
                found.Add($"the preview showed [{shown}], the result says [{run.Summary?.VerificationMessage}]");
            }

            if (DataSyncTestRunner.Losses(await _runner.PreviewAsync(source.Type, csv, o => o.UpdateMode = mode)) is { Length: > 0 } left)
            {
                found.Add($"after the import the preview still shows [{left}]");
            }
        }

        if (changes.Count > 0)
        {
            await SeedAsync(_copies);
        }

        if (found.Count > 0 && batch.Count > 1)
        {
            await CheckOneByOneAsync(batch, string.Join("; ", found));
            return;
        }

        foreach (var cells in batch)
        {
            _checked.Add(cells.Name);
            found.ForEach(f => AddProblem(cells.Name, f));
        }
    }

    /// <summary>
    /// The preview refuses a file for a blank required cell. The records without an error are checked without it.
    /// </summary>
    private async Task CheckRefusedAsync(IReadOnlyList<BlankCells> batch, DataSyncTableDocument document, List<DataSyncIssueDto> errors)
    {
        if (batch.Count == 1)
        {
            _checked.Add(batch[0].Name);
            if (!batch[0].Columns.Any(Required.Contains))
            {
                AddProblem(batch[0].Name, $"refused: {errors[0].Message}");
            }

            return;
        }

        var lines = errors.Select(e => e.RowNumber).ToHashSet();
        var refused = batch.Where(c => _records.Single(r => r.Name == c.Record).Rows.Any(r => lines.Contains(document.Rows[r].RowNumber))).ToList();
        if (refused.Count == 0 || refused.Any(c => !c.Columns.Any(Required.Contains)))
        {
            await CheckOneByOneAsync(batch, $"refused: {errors[0].Message}");
            return;
        }

        refused.ForEach(c => _checked.Add(c.Name));
        await CheckAsync([.. batch.Except(refused)]);
    }

    private async Task CheckOneByOneAsync(IReadOnlyList<BlankCells> batch, string problem)
    {
        var known = _problems.Count;
        foreach (var cells in batch)
        {
            await CheckAsync([cells]);
        }

        if (_problems.Count == known)
        {
            AddProblem(string.Join(", ", batch.Select(c => c.Name)), $"only when all of them are blank: {problem}");
        }
    }

    private void AddProblem(string cells, string problem)
    {
        _problems.Add($"{source.Type}, {mode}{(isConfirmed ? ", confirmed" : "")}, {cells}: {problem}");
        if (_problems.Count == MaxProblems)
        {
            _problems.Add("More cells were not checked.");
            _problems.ShouldBeEmpty();
        }
    }

    /// <summary>
    /// The records for which the preview shows a loss. The preview only has totals, so this makes the same plan again.
    /// </summary>
    private async Task<HashSet<string>> FindLosingRecordsAsync(DataSyncTableDocument document, DataSyncSessionDto preview)
    {
        var planner = fixture.GetService<IEnumerable<IDataSyncEntityProcessor>>().Single(p => p.EntityType == source.Type)
            .ShouldBeAssignableTo<IDataSyncImportPlanner>()!;
        var plan = await planner.PlanImportAsync(new PlanDataSyncImportParameters
        {
            Document = document,
            TargetToSourceMap = DataSyncMappedRow.BuildTargetMap(preview.ColumnMappings),
            Options = preview.Options
        });
        fixture.DbContext.ChangeTracker.Clear();
        DataSyncImportPlan.GetFingerprint(plan.LossKeys).ShouldBe(preview.DryRunPreview!.ClearFingerprint);
        return LossesOf(plan).Values.Select(l => l.Record).Distinct()
            .SelectMany(id => FindRecords(_before.TextOfRowsWithId(id.ToString()!)).DefaultIfEmpty($"unknown record {id}"))
            .ToHashSet();
    }

    private HashSet<string> FindChangedRecords(List<string> changes, DatabaseSnapshot after) =>
        changes.Select(DatabaseSnapshot.RowOf).Distinct()
            .SelectMany(row => FindRecords(_before.TextOf(row) + after.TextOf(row)).DefaultIfEmpty($"unknown row {row}"))
            .ToHashSet();

    private IEnumerable<string> FindRecords(string text) =>
        _records.Where(r => r.Ids.Any(id => text.Contains(id, StringComparison.OrdinalIgnoreCase))).Select(r => r.Name);

    private async Task SeedAsync(int copies)
    {
        _copies = copies;
        await source.SeedAsync(fixture, copies);
        fixture.DbContext.ChangeTracker.Clear();
        var document = Parse(await _runner.ExportAsync(source.Type));
        _headers = [.. document.Headers];
        _rows = [.. document.Rows.Select(r => _headers.ToDictionary(h => h, h => r[h] ?? ""))];
        _before = await DatabaseSnapshot.CaptureAsync(fixture);

        // An ID that several records have, such as the one of a warehouse, does not identify a record
        var groups = Enumerable.Range(0, _rows.Count).GroupBy(r => _rows[r][source.KeyColumn])
            .Select(g => (Name: g.Key, Rows: g.ToList(), Ids: g.SelectMany(r => _rows[r].Values).Where(v => Guid.TryParse(v, out _)).Select(v => Guid.Parse(v).ToString()).ToHashSet()))
            .ToList();
        var shared = groups.SelectMany(g => g.Ids).GroupBy(id => id).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        _records =
        [
            .. groups.Select(g => new ExportedRecord(g.Name, CopySuffix().Replace(g.Name, ""), [.. g.Rows.OrderBy(Content, StringComparer.Ordinal)],
                [.. g.Ids.Except(shared).DefaultIfEmpty(g.Name)]))
        ];

        // A record always has the same cells in the same rows, or one cell would be checked twice and another one never
        foreach (var record in _records)
        {
            var cells = FilledCells(record);
            _filledCells.TryAdd(record.Original, cells);
            cells.ShouldBe(_filledCells[record.Original], $"The cells of '{record.Name}' are not the same as before");
        }
    }

    /// <summary>
    /// The cells of a row without what is new in every seed. Rows without a natural order are exported in the order of their
    /// new IDs, so their place in the file does not identify them.
    /// </summary>
    private string Content(int row) => NewInEverySeed().Replace(string.Join('|', _headers.Select(h => _rows[row][h])), "");

    private string Summary(int row)
    {
        var filled = string.Join(", ", Content(row).Split('|', StringSplitOptions.RemoveEmptyEntries).Skip(1)).ReplaceLineEndings(" ");
        return filled[..Math.Min(filled.Length, 60)];
    }

    private static DataSyncTableDocument Parse(string csv) => new DataSyncCsvEngine().ParseAndInspectBytes(Encoding.UTF8.GetBytes(csv));

    private string Write(IReadOnlyList<BlankCells> batch)
    {
        var blanks = new Dictionary<(int Row, string Column), string>();
        foreach (var cells in batch)
        {
            var rows = cells.Record == null ? Enumerable.Range(0, _rows.Count) : [_records.Single(r => r.Name == cells.Record).Rows[cells.Row!.Value]];
            foreach (var row in rows)
            {
                foreach (var column in cells.Columns)
                {
                    blanks[(row, column)] = cells.Value;
                }
            }
        }

        static string Quote(string value) => $"\"{value.Replace("\"", "\"\"")}\"";
        var builder = new StringBuilder().AppendJoin(',', _headers.Select(Quote)).Append("\r\n");
        for (var r = 0; r < _rows.Count; r++)
        {
            builder.AppendJoin(',', _headers.Select(h => Quote(blanks.GetValueOrDefault((r, h)) ?? _rows[r][h]))).Append("\r\n");
        }

        return builder.ToString();
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_losses")]
    private static extern ref Dictionary<string, DataSyncImportLoss> LossesOf(DataSyncImportPlan plan);

    [GeneratedRegex(@"-copy-\d+")]
    private static partial Regex CopySuffix();

    /// <summary>
    /// IDs, moments, the SKUs that the test data builder makes up, and the suffix of a copy.
    /// </summary>
    [GeneratedRegex(@"-copy-\d+|(SKU|LINE)-[0-9a-f]+|[0-9a-f]{8}-?([0-9a-f]{4}-?){3}[0-9a-f]{12}|\d{4}-\d\d-\d\d[T ][\d:.]+Z?", RegexOptions.IgnoreCase)]
    private static partial Regex NewInEverySeed();

    /// <param name="Name">What a problem calls it.</param>
    /// <param name="Record">The record with the blank cell, or null for the whole file.</param>
    /// <param name="Row">The row within the record.</param>
    private sealed record BlankCells(string Name, string? Record, int? Row, IReadOnlyList<string> Columns, string Value = "");

    /// <param name="Original">The record that this one is a copy of, or its own name.</param>
    /// <param name="Rows">Its rows in the file, in an order that is the same after every seed.</param>
    /// <param name="Ids">What only the database rows of this record contain.</param>
    private sealed record ExportedRecord(string Name, string Original, IReadOnlyList<int> Rows, IReadOnlyList<string> Ids);
}
