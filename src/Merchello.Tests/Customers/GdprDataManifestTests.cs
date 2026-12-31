using System.Text.RegularExpressions;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// Everything that can hold a customer's data must be in <see cref="GdprDataManifest"/>.
/// </summary>
[Collection("Integration Tests")]
public partial class GdprDataManifestTests(ServiceTestFixture fixture)
{
    [Fact]
    public void EveryTextColumn_IsClassified()
    {
        using var db = fixture.CreateDbContext();
        var actual = db.Model.GetRelationalModel().Tables.ToDictionary(
            table => table.Name,
            table => table.Columns.Where(c => c.ProviderClrType == typeof(string)).Select(c => c.Name).ToList());
        List<string> problems = [];
        foreach (var (table, columns) in actual)
        {
            var erased = Split(GdprDataManifest.ErasedColumns.GetValueOrDefault(table));
            var kept = GdprDataManifest.KeptColumns.Where(k => k.Table == table).SelectMany(k => Split(k.Columns)).ToList();
            if (erased.Count == 0 && GdprDataManifest.KeptColumns.All(k => k.Table != table) && !TablesWithoutText.Contains(table))
            {
                problems.Add($"{table}: new table with the text columns {string.Join(" ", columns)}");
                continue;
            }

            Add("not classified", columns.Except([.. erased, .. kept]));
            Add("no longer exists", erased.Concat(kept).Except(columns));
            Add("in both lists", erased.Intersect(kept));

            void Add(string problem, IEnumerable<string> names) =>
                problems.AddRange(names.Select(name => $"{table}.{name}: {problem}"));
        }

        problems.AddRange(GdprDataManifest.ErasedColumns.Keys.Concat(GdprDataManifest.KeptColumns.Select(k => k.Table)).Concat(TablesWithoutText)
            .Distinct().Except(actual.Keys).Select(table => $"{table}: no longer exists"));
        problems.ShouldBeEmpty(
            "Decide what a customer erasure does with these, then add them to GdprDataManifest:\n" + string.Join("\n", problems));
        GdprDataManifest.KeptColumns.ShouldAllBe(k => k.Reason.Length > 10);
    }

    [Fact]
    public void EveryColumnThatPointsAtACustomer_IsClassified()
    {
        using var db = fixture.CreateDbContext();
        var actual = db.Model.GetRelationalModel().Tables
            .SelectMany(table => table.Columns
                .Where(c => c.Name.EndsWith("CustomerId", StringComparison.Ordinal) && c.Name != "ProviderCustomerId")
                .Select(c => $"{table.Name}.{c.Name}"))
            .ToList();

        actual.Except(GdprDataManifest.CustomerLinks.Keys).ShouldBeEmpty("New links to a customer. Add them to GdprDataManifest.CustomerLinks.");
        GdprDataManifest.CustomerLinks.Keys.Except(actual).ShouldBeEmpty("These no longer exist.");
    }

    [Fact]
    public void EveryTableWithCustomerData_IsInTheDataExportOrListedAsLeftOut() =>
        GdprDataManifest.DsarSources.Keys.Order(StringComparer.Ordinal).ShouldBe(
            GdprDataManifest.ErasedColumns.Keys
                .Concat(GdprDataManifest.CustomerLinks.Keys.Select(link => link.Split('.')[0]))
                .Distinct()
                .Order(StringComparer.Ordinal));

    [Fact]
    public void EveryExtendedDataKey_IsClassified()
    {
        var writes = ExtendedDataWriteScanner.ScanProduct();
        var classified = Split(GdprDataManifest.RemovedKeys).Concat(GdprDataManifest.KeptKeys.SelectMany(k => Split(k.Keys))).ToList();
        var known = writes.Where(w => w.IsConstantKey).ToList();
        var unknown = writes.Where(w => !w.IsConstantKey).ToLookup(w => $"{w.File}: {w.Key}");

        known.Where(w => !classified.Contains(w.Key)).Select(w => $"{w.Key} ({w.File}:{w.Line})").ShouldBeEmpty(
            "New ExtendedData keys. Decide what a customer erasure does with them, then add them to GdprDataManifest.");
        unknown.Select(w => w.Key).Except(GdprDataManifest.UnknownKeys.Select(k => k.Write)).ShouldBeEmpty(
            "These write a key this test cannot read. Check which keys they write, then add them to GdprDataManifest.UnknownKeys.");

        classified.GroupBy(key => key).Where(g => g.Count() > 1).Select(g => g.Key).ShouldBeEmpty("These are classified twice.");
        classified.Except(known.Select(w => w.Key)).ShouldBeEmpty("Nothing writes these keys any more.");
        GdprDataManifest.UnknownKeys.Select(k => k.Write).Except(unknown.Select(w => w.Key)).ShouldBeEmpty("Nothing writes these any more.");
    }

    [Fact]
    public void EveryFileStore_IsClassified()
    {
        var stores = ExtendedDataWriteScanner.ProductFiles()
            .Where(file => FileWrite().IsMatch(File.ReadAllText(file)))
            .Select(ExtendedDataWriteScanner.RelativePath)
            .ToList();

        stores.Except(GdprDataManifest.FileStores.Select(f => f.File)).ShouldBeEmpty(
            "New code that writes files. Decide what a customer erasure does with them, then add the file to GdprDataManifest.FileStores.");
        GdprDataManifest.FileStores.Select(f => f.File).Except(stores).ShouldBeEmpty("These no longer write files.");
    }

    [GeneratedRegex(@"FileMode\.(Create|CreateNew|OpenOrCreate|Append|Truncate)\b|\bFile\.(Write|Append|Create|OpenWrite|Move|Copy|Replace)\w*\(|\bDirectory\.CreateDirectory\(|\b(AddMediaFile|AddFile|SetValueFromStream)\(|\bGetTempFileName\(")]
    private static partial Regex FileWrite();

    // Links between other records. Their customer columns are in GdprDataManifest.CustomerLinks.
    private static readonly string[] TablesWithoutText = ["merchelloDiscountUsages", "merchelloUpsellEvents"];

    private static List<string> Split(string? names) => [.. (names ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries)];
}
