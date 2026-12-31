using System.Text.Json;
using Merchello.Core.Customers.Factories;
using Merchello.Core.Customers.Models;
using Merchello.Core.DataSync.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// Random addresses in one building against a random row, imported three times.
/// </summary>
[Collection("Integration Tests")]
public class CustomerAddressMatchingTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private const int Customers = 150;
    private const string SecondLine = "Default Address Address2";
    private static readonly string?[] SecondLines = [null, "Flat 1", "flat  1", "Flat 2", "Flat 3"];
    private static readonly string?[] Postcodes = [null, "LS1 1AA", "LS1 1AA", "ls1 1aa"];
    private static readonly string?[] Companies = [null, "Acme", "Bolt"];

    [Fact]
    public async Task ARow_NeverChangesOrRepeatsAnotherAddressInTheBuilding()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var runner = new DataSyncTestRunner(fixture);
        var problems = new List<string>();
        for (var seed = 0; seed < Customers; seed++)
        {
            var random = new Random(seed);
            var email = $"c{seed}@example.com";
            var customerId = await SeedAsync(email, random);
            var row = CreateRow(email, random);
            var csv = string.Join(',', row.Keys) + "\n" + string.Join(',', row.Values.Select(v => $"\"{v.Replace("\"", "\"\"")}\"")) + "\n";
            var before = await ReadAsync(customerId);

            await runner.ImportAsync(DataSyncEntityType.Customers, csv);
            var first = await ReadAsync(customerId);
            await runner.ImportAsync(DataSyncEntityType.Customers, csv);
            await runner.ImportAsync(DataSyncEntityType.Customers, csv);
            var third = await ReadAsync(customerId);

            problems.AddRange(FindProblems(before, first, third, row)
                .Select(p => $"{p}\n  seed {seed}\n  had  {Show(before)}\n  row  {csv}  now  {Show(first)}\n  3rd  {Show(third)}"));
        }

        problems.ShouldBeEmpty();
    }

    private static IEnumerable<string> FindProblems(
        List<CustomerAddress> before, List<CustomerAddress> first, List<CustomerAddress> third, Dictionary<string, string> row)
    {
        if (Show(third) != Show(first))
        {
            yield return "A repeated import changes addresses";
        }

        var hasLine = row.TryGetValue(SecondLine, out var line);
        var changed = 0;
        foreach (var old in before)
        {
            var now = first.SingleOrDefault(a => a.Id == old.Id);
            if (now == null)
            {
                yield return "An address is lost";
                continue;
            }

            if (Show([old]) == Show([now]))
            {
                continue;
            }

            changed++;
            var hadLine = !string.IsNullOrEmpty(old.AddressTwo);
            if (now.IsDefault != old.IsDefault)
            {
                yield return "Another address is the default";
            }

            if (hadLine && Normalize(old.AddressTwo) != Normalize(now.AddressTwo))
            {
                yield return "A second line is overwritten";
            }

            if (hadLine && !string.IsNullOrEmpty(line) && Normalize(line) != Normalize(old.AddressTwo))
            {
                yield return "Another flat is changed";
            }

            if (hadLine && hasLine && string.IsNullOrEmpty(line) &&
                before.Any(a => string.IsNullOrEmpty(a.AddressTwo) && Normalize(a.PostalCode) == Normalize(old.PostalCode)))
            {
                yield return "A blank second line changes a flat, although an address without one exists";
            }
        }

        if (changed > 1)
        {
            yield return "More than one address is changed";
        }

        if (first.Count(a => a.IsDefault) > 1)
        {
            yield return "Two addresses are the default";
        }

        if (first.Where(a => before.All(b => b.Id != a.Id)).GroupBy(a => (Normalize(a.AddressTwo), Normalize(a.PostalCode))).Any(g => g.Count() > 1))
        {
            yield return "The same address is added twice";
        }
    }

    private async Task<Guid> SeedAsync(string email, Random random)
    {
        var builder = fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(email, "Pat", "Smith");
        await builder.SaveChangesAsync();
        var factory = new CustomerAddressFactory();
        var hasDefault = random.Next(4) != 0;
        await using var db = fixture.CreateDbContext();
        for (var i = random.Next(1, 4) - 1; i >= 0; i--)
        {
            db.CustomerAddresses.Add(factory.Create(
                customer.Id, $"A{i}", AddressType.Both, hasDefault && i == 0, "Pat Smith", Pick(random, Companies),
                random.Next(5) == 0 ? "1 HIGH street" : "1 High Street", Pick(random, SecondLines), "Leeds", null, null,
                Pick(random, Postcodes), "United Kingdom", "GB", $"0{i}"));
        }

        await db.SaveChangesAsync();
        return customer.Id;
    }

    private static Dictionary<string, string> CreateRow(string email, Random random)
    {
        var row = new Dictionary<string, string>
        {
            ["Email"] = email,
            ["First Name"] = "Pat",
            ["Last Name"] = "Smith",
            ["Default Address Address1"] = "1 High Street",
            ["Default Address City"] = "Leeds",
            ["Default Address Country Code"] = "GB"
        };
        if (random.Next(5) > 0)
        {
            row[SecondLine] = Pick(random, SecondLines) ?? "";
        }

        if (random.Next(5) > 0)
        {
            row["Default Address Zip"] = Pick(random, Postcodes) ?? "";
        }

        if (random.Next(2) > 0)
        {
            row["Default Address Company"] = Pick(random, Companies) ?? "";
        }

        if (random.Next(2) > 0)
        {
            row["Default Address Phone"] = Pick(random, ["00", "01", "09", ""])!;
        }

        if (random.Next(2) > 0)
        {
            row["Merchello:AdditionalAddressesJson"] = JsonSerializer.Serialize(Enumerable.Range(0, random.Next(1, 4)).Select(_ => new
            {
                address1 = "1 High Street",
                address2 = Pick(random, SecondLines),
                city = "Leeds",
                zip = "LS1 1AA",
                countryCodeV2 = "GB"
            }));
        }

        return row;
    }

    private static string? Pick(Random random, string?[] from) => from[random.Next(from.Length)];

    private static string Normalize(string? text) =>
        string.Join(' ', (text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    private async Task<List<CustomerAddress>> ReadAsync(Guid customerId)
    {
        await using var db = fixture.CreateDbContext();
        return await db.CustomerAddresses.AsNoTracking().Where(a => a.CustomerId == customerId).OrderBy(a => a.Label).ThenBy(a => a.Id).ToListAsync();
    }

    private static string Show(IEnumerable<CustomerAddress> addresses) =>
        string.Join("  ", addresses.Select(a => $"[{a.Label}{(a.IsDefault ? "*" : "")} {a.AddressOne}/{a.AddressTwo}/{a.PostalCode}/{a.Company}/{a.Phone}]"));
}
