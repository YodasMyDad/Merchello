using System.Globalization;
using System.Text.RegularExpressions;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.ProductSync.Models;
using Merchello.Tests.DataSync.Release2142;
using Merchello.Tests.ProductSync;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// Importing a file twice must give the same result as importing it once. This edits every column of every export, one at
/// a time, and imports each edited file twice.
/// </summary>
[Collection("Integration Tests")]
public class ImportTwiceTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private const int EditsPerColumn = 1;

    public static TheoryData<DataSyncEntityType, bool, DataSyncUpdateMode> Files() => CreateData(Enum.GetValues<DataSyncEntityType>());

    // An inventory file makes no new records
    public static TheoryData<DataSyncEntityType, bool, DataSyncUpdateMode> FilesWithNewRecords() =>
        CreateData(Enum.GetValues<DataSyncEntityType>().Where(t => t != DataSyncEntityType.Inventory));

    private static TheoryData<DataSyncEntityType, bool, DataSyncUpdateMode> CreateData(IEnumerable<DataSyncEntityType> types)
    {
        var data = new TheoryData<DataSyncEntityType, bool, DataSyncUpdateMode>();
        foreach (var type in types)
        {
            foreach (var isOld in new[] { false, true })
            {
                data.Add(type, isOld, DataSyncUpdateMode.CreateAndUpdate);
                data.Add(type, isOld, DataSyncUpdateMode.PatchNonEmpty);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Files))]
    public async Task AnEditedColumn_ImportedTwice_IsTheSameAsOnce(DataSyncEntityType type, bool isOld, DataSyncUpdateMode mode)
    {
        var runner = new DataSyncTestRunner(fixture);

        await EditEveryColumnAsync(
            () => SeedAsync(type),
            () => isOld ? ExportOldAsync(type) : runner.ExportAsync(type),
            csv => runner.ImportAsync(type, csv, o => o.UpdateMode = mode),
            NameColumn(type));
    }

    [Theory]
    [InlineData(ProductSyncProfile.ShopifyStrict)]
    [InlineData(ProductSyncProfile.MerchelloExtended)]
    public async Task AnEditedColumnOfProductSync_ImportedTwice_IsTheSameAsOnce(ProductSyncProfile profile)
    {
        await EditEveryColumnAsync(
            () => SeedAsync(DataSyncEntityType.Products),
            async () => CsvTestEditor.WithoutRows(await new ProductSyncTestRunner(fixture).ExportAsync(profile), "Handle", ""),
            csv => new ProductSyncTestRunner(fixture).ImportAsync(csv, profile),
            NameColumn(DataSyncEntityType.Products));
    }

    [Theory]
    [MemberData(nameof(FilesWithNewRecords))]
    public async Task NewRecords_ImportedTwice_AreTheSameAsOnce(DataSyncEntityType type, bool isOld, DataSyncUpdateMode mode)
    {
        var runner = new DataSyncTestRunner(fixture);

        await ImportIntoAnotherShopAsync(
            type,
            () => isOld ? ExportOldAsync(type) : runner.ExportAsync(type),
            csv => runner.ImportAsync(type, csv, o => o.UpdateMode = mode));
    }

    [Theory]
    [InlineData(ProductSyncProfile.ShopifyStrict)]
    [InlineData(ProductSyncProfile.MerchelloExtended)]
    public async Task NewRecordsOfProductSync_ImportedTwice_AreTheSameAsOnce(ProductSyncProfile profile)
    {
        await ImportIntoAnotherShopAsync(
            DataSyncEntityType.Products,
            async () => CsvTestEditor.WithoutRows(await new ProductSyncTestRunner(fixture).ExportAsync(profile), "Handle", ""),
            csv => new ProductSyncTestRunner(fixture).ImportAsync(csv, profile));
    }

    private async Task ImportIntoAnotherShopAsync(DataSyncEntityType type, Func<Task<string>> export, Func<string, Task> import)
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        await SeedAsync(type);
        var csv = await export();
        if (type == DataSyncEntityType.Reviews)
        {
            await using var db = fixture.CreateDbContext();
            await db.ProductReviews.ExecuteDeleteAsync();
        }
        else
        {
            fixture.ResetDatabase();
            var builder = fixture.CreateDataBuilder();
            builder.CreateWarehouse("Main");
            builder.CreateTaxGroup();
            await builder.SaveChangesAsync();
        }

        var before = await DatabaseSnapshot.CaptureAsync(fixture);
        await import(csv);
        var once = await DatabaseSnapshot.CaptureAsync(fixture);
        await import(csv);

        before.DifferencesTo(once).ShouldNotBeEmpty();
        once.ShouldEqual(await DatabaseSnapshot.CaptureAsync(fixture));
    }

    private async Task EditEveryColumnAsync(Func<Task> seed, Func<Task<string>> export, Func<string, Task> import, string nameColumn)
    {
        var random = new Random(24);
        var problems = new List<string>();
        var (edits, refused, changes) = (0, 0, 0);
        var (headers, rows, before) = await StartAsync();
        for (var column = 0; column < headers.Count; column++)
        {
            for (var edit = 0; edit < EditsPerColumn; edit++)
            {
                var header = headers[column];
                var filled = rows.Where(r => r[header].Length > 0).ToList();
                if (filled.Count == 0)
                {
                    break;
                }

                var row = filled[random.Next(filled.Count)];
                var original = row[header];
                var others = rows.Select(r => r[header]).Where(v => v.Length > 0 && v != original).Distinct().ToList();
                row[header] = (column + edit) % 3 == 0 && others.Count > 0 ? others[random.Next(others.Count)] : Change(original, random);
                var name = $"{header}: \"{original}\" -> \"{row[header]}\"";
                var csv = CsvTestEditor.Write(headers, rows);
                edits++;
                try
                {
                    await import(csv);
                }
                catch (ShouldAssertException)
                {
                    // The preview has an error, so there is no import at all
                    refused++;
                    row[header] = original;
                    continue;
                }

                var once = await DatabaseSnapshot.CaptureAsync(fixture);
                await import(csv);
                var differences = once.DifferencesTo(await DatabaseSnapshot.CaptureAsync(fixture));
                if (differences.Count > 0)
                {
                    problems.Add($"{name}\n  {string.Join("\n  ", differences.Take(8))}");
                }

                if (before.DifferencesTo(once).Count + differences.Count > 0)
                {
                    changes++;
                    (headers, rows, before) = await StartAsync();
                }
                else
                {
                    row[header] = original;
                }
            }
        }

        problems.ShouldBeEmpty();
        edits.ShouldBeGreaterThan(headers.Count / 3);
        refused.ShouldBeLessThan(edits / 2);
        changes.ShouldBeGreaterThan(0);

        async Task<(List<string>, List<Dictionary<string, string>>, DatabaseSnapshot)> StartAsync()
        {
            fixture.ResetDatabase();
            fixture.ResetMocks();
            await seed();
            var (exportedHeaders, exportedRows) = CsvTestEditor.Read(await export());
            // Exports are ordered by ID, and the seed makes new IDs each time. The rows of one record stay in their order.
            exportedRows = exportedRows.OrderBy(r => r[nameColumn], StringComparer.Ordinal).ToList();
            return (exportedHeaders, exportedRows, await DatabaseSnapshot.CaptureAsync(fixture));
        }
    }

    private static string NameColumn(DataSyncEntityType type) => type switch
    {
        DataSyncEntityType.Customers => "Email",
        DataSyncEntityType.Orders => "Name",
        DataSyncEntityType.Products => "Handle",
        DataSyncEntityType.Inventory => "SKU",
        DataSyncEntityType.Shipping => "Shipping Option",
        _ => "body"
    };

    /// <summary>
    /// Another value of the same kind. In a JSON cell, one of its texts.
    /// </summary>
    private static string Change(string value, Random random)
    {
        if (value[0] is '[' or '{')
        {
            var texts = Regex.Matches(value, ":\"([^\"\\\\]+)\"");
            if (texts.Count == 0)
            {
                return value;
            }

            var text = texts[random.Next(texts.Count)].Groups[1];
            return value[..text.Index] + Change(text.Value, random) + value[(text.Index + text.Length)..];
        }

        return decimal.TryParse(value, CultureInfo.InvariantCulture, out var number) ? (number + 3).ToString(CultureInfo.InvariantCulture)
            : bool.TryParse(value, out var flag) ? (!flag).ToString().ToUpperInvariant()
            : Guid.TryParse(value, out _) ? Guid.NewGuid().ToString()
            : DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var date) ? date.AddDays(3).ToString("O")
            : value.Contains('@') ? "x" + value
            : value + "x";
    }

    private Task SeedAsync(DataSyncEntityType type) => type switch
    {
        DataSyncEntityType.Customers => new CustomerImportSafetyTests(fixture).SeedAsync(),
        DataSyncEntityType.Orders => new OrderImportSafetyTests(fixture).SeedAsync(),
        DataSyncEntityType.Products => new ProductImportSafetyTests(fixture).SeedAwkwardCatalogAsync(),
        DataSyncEntityType.Inventory => new InventoryImportSafetyTests(fixture).SeedAwkwardStockAsync(),
        DataSyncEntityType.Shipping => new ShippingImportSafetyTests(fixture).SeedAsync(),
        _ => new ReviewImportSafetyTests(fixture).SeedReviewsAsync()
    };

    private Task<string> ExportOldAsync(DataSyncEntityType type) => type switch
    {
        DataSyncEntityType.Customers => Release2142Customers.ExportAsync(fixture),
        DataSyncEntityType.Orders => Release2142Orders.ExportAsync(fixture),
        DataSyncEntityType.Products => ExportOldProductsAsync(),
        DataSyncEntityType.Inventory => Release2142Inventory.ExportAsync(fixture),
        DataSyncEntityType.Shipping => Release2142Shipping.ExportAsync(fixture, "USD"),
        _ => Release2142Reviews.ExportAsync(fixture)
    };

    private Task<string> ExportOldProductsAsync()
    {
        // DataSync resolves pictures the same way when it reads the file
        var media = fixture.GetService<IDataSyncMediaService>();
        return Release2142Products.ExportAsync(fixture, true, image => media.ResolveMediaPublicUrl(image, null));
    }
}
