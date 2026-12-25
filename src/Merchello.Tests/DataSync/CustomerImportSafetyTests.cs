using Merchello.Core.Customers.Factories;
using Merchello.Core.Customers.Models;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

[Collection("Integration Tests")]
public class CustomerImportSafetyTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly DataSyncTestRunner _runner;

    public CustomerImportSafetyTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _runner = new DataSyncTestRunner(fixture);
    }

    [Theory]
    [InlineData(DataSyncUpdateMode.CreateAndUpdate)]
    [InlineData(DataSyncUpdateMode.PatchNonEmpty)]
    public async Task ExportThenImport_ChangesNothing(DataSyncUpdateMode mode)
    {
        await SeedAsync();
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        var csv = await _runner.ExportAsync(DataSyncEntityType.Customers);
        var preview = await _runner.PreviewAsync(DataSyncEntityType.Customers, csv, o => o.UpdateMode = mode);
        var run = await _runner.ImportAsync(DataSyncEntityType.Customers, csv, o => o.UpdateMode = mode);

        preview.DryRunPreview!.WillCreateCount.ShouldBe(0);
        preview.DryRunPreview.WillUpdateCount.ShouldBe(4);
        preview.DryRunPreview.Warnings.ShouldNotContain(w => w.Contains("clear"));
        run.ItemsCreated.ShouldBe(0);
        run.ItemsUpdated.ShouldBe(4);
        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    [Fact]
    public async Task EditingOneCellOfOurExport_ChangesOnlyThatField()
    {
        await SeedAsync();
        var csv = (await _runner.ExportAsync(DataSyncEntityType.Customers)).Replace("Plain note", "New note");
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        await _runner.ImportAsync(DataSyncEntityType.Customers, csv);

        var differences = before.DifferencesTo(await DatabaseSnapshot.CaptureAsync(_fixture));
        differences.Count.ShouldBe(2, string.Join("\n", differences));
        differences.ShouldContain(d => d.Contains(".Notes: Plain note -> New note"));
        differences.ShouldContain(d => d.Contains(".DateUpdated:"));
    }

    [Theory]
    [InlineData(DataSyncUpdateMode.CreateAndUpdate)]
    [InlineData(DataSyncUpdateMode.PatchNonEmpty)]
    public async Task AMissingColumn_ChangesNothing(DataSyncUpdateMode mode)
    {
        await SeedAsync();
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        // Same street, but the file has no city, postcode or country column
        await _runner.ImportAsync(DataSyncEntityType.Customers,
            "Email,First Name,Default Address Address1\nplain@example.com,Pat,1 High Street\n", o => o.UpdateMode = mode);

        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    [Theory]
    [InlineData(DataSyncUpdateMode.CreateAndUpdate, true)]
    [InlineData(DataSyncUpdateMode.CreateAndUpdate, false)]
    [InlineData(DataSyncUpdateMode.PatchNonEmpty, true)]
    public async Task ABlankCell_ClearsOnlyInFullMode_AfterConfirmation_AndNeverAName(DataSyncUpdateMode mode, bool isConfirmed)
    {
        await SeedAsync();
        const string csv = "Email,First Name,Last Name,Phone,Accepts Email Marketing,Tax Exempt,Tags,Note\nplain@example.com,,,,,,,\n";

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Customers, csv, o => o.UpdateMode = mode);
        await _runner.ImportAsync(DataSyncEntityType.Customers, csv, o => o.UpdateMode = mode, clearBlankValues: isConfirmed);

        DataSyncTestRunner.ValuesToClear(preview).ShouldBe(mode == DataSyncUpdateMode.PatchNonEmpty ? "" : "Note (1), Phone (1), Tags (1)");
        var after = await CustomerAsync("plain@example.com");
        (after.FirstName, after.LastName).ShouldBe(("Pat", "Smith"));
        after.AcceptsMarketing.ShouldBeTrue();
        after.TaxExempt.ShouldBeTrue();
        after.TaxExemptionNumber.ShouldBe("GB123");
        if (mode == DataSyncUpdateMode.PatchNonEmpty || !isConfirmed)
        {
            (after.Phone, after.Notes).ShouldBe(("0123", "Plain note"));
            after.Tags.ShouldBe(["retail"]);
        }
        else
        {
            (after.Phone, after.Notes).ShouldBe(((string?)null, (string?)null));
            after.Tags.ShouldBeEmpty();
        }
    }

    [Theory]
    [InlineData(false, new[] { "retail", "vip" })]
    [InlineData(true, new[] { "vip" })]
    public async Task OtherTags_ReplaceTheOldOnes_OnlyAfterConfirmation(bool isConfirmed, string[] expected)
    {
        await SeedAsync();
        const string csv = "Email,First Name,Tags\nplain@example.com,Pat,vip\n";

        DataSyncTestRunner.ValuesToClear(await _runner.PreviewAsync(DataSyncEntityType.Customers, csv)).ShouldBe("Tags (1)");
        await _runner.ImportAsync(DataSyncEntityType.Customers, csv, clearBlankValues: isConfirmed);

        (await CustomerAsync("plain@example.com")).Tags.ShouldBe(expected);
    }

    [Theory]
    [InlineData(DataSyncUpdateMode.CreateAndUpdate, true, new[] { "wholesale" })]
    [InlineData(DataSyncUpdateMode.CreateAndUpdate, false, new[] { "retail", "wholesale" })]
    [InlineData(DataSyncUpdateMode.PatchNonEmpty, true, new[] { "retail", "wholesale" })]
    public async Task Tags_AreReplacedInFullModeAfterConfirmation_AndOtherwiseAdded(DataSyncUpdateMode mode, bool clearBlankValues, string[] expected)
    {
        await SeedAsync();
        const string csv = "Email,First Name,Last Name,Tags\nplain@example.com,Pat,Smith,wholesale\n";

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Customers, csv, o => o.UpdateMode = mode);
        await _runner.ImportAsync(DataSyncEntityType.Customers, csv, o => o.UpdateMode = mode, clearBlankValues: clearBlankValues);

        DataSyncTestRunner.ValuesToClear(preview).ShouldBe(mode == DataSyncUpdateMode.CreateAndUpdate ? "Tags (1)" : "");
        (await CustomerAsync("plain@example.com")).Tags.ShouldBe(expected);
    }

    [Fact]
    public async Task AddressDetails_AreUpdatedAndAnotherStreetIsAdded()
    {
        await SeedAsync();
        const string header = "Email,Default Address Company,Default Address Address1,Default Address City,Default Address Zip,Default Address Country Code\n";

        await _runner.ImportAsync(DataSyncEntityType.Customers, header + "plain@example.com,New Company,1 High Street,Leeds,LS1 1AA,GB\n");
        var updated = (await AddressesAsync("plain@example.com")).ShouldHaveSingleItem();
        (updated.Company, updated.AddressTwo, updated.IsDefault).ShouldBe(("New Company", "Flat 2", true));

        await _runner.ImportAsync(DataSyncEntityType.Customers, header + "plain@example.com,Other,9 Low Street,York,YO1 1AA,GB\n");
        var addresses = await AddressesAsync("plain@example.com");
        addresses.Count.ShouldBe(2);
        addresses.Single(a => a.IsDefault).AddressOne.ShouldBe("1 High Street");
    }

    [Fact]
    public async Task AnErasedCustomer_IsNotCreatedAgainFromAnOldExport()
    {
        await SeedAsync();
        var csv = await _runner.ExportAsync(DataSyncEntityType.Customers);
        await using (var db = _fixture.CreateDbContext())
        {
            var customer = await db.Customers.SingleAsync(c => c.Email == "plain@example.com");
            customer.IsAnonymized = true;
            customer.Email = "erased@anonymized.invalid";
            customer.FirstName = null;
            await db.SaveChangesAsync();
        }

        var before = await DatabaseSnapshot.CaptureAsync(_fixture);
        var run = await _runner.ImportAsync(DataSyncEntityType.Customers, csv);

        run.ItemsSkipped.ShouldBe(1);
        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    [Fact]
    public async Task ShopifyCustomerExport_StillCreatesAndUpdates()
    {
        const string header = "Customer ID,First Name,Last Name,Email,Accepts Email Marketing,Default Address Company,Default Address Address1,Default Address Address2,Default Address City,Default Address Province Code,Default Address Country Code,Default Address Zip,Default Address Phone,Phone,Accepts SMS Marketing,Total Spent,Total Orders,Note,Tax Exempt,Tags\n";
        await _runner.ImportAsync(DataSyncEntityType.Customers,
            header + "'6789,Ann,Lee,ann@example.com,yes,,5 Road,,Paris,,FR,'01234,'+33123,'+33456,no,10.00,1,,no,\"a, b\"\n");
        var created = await CustomerAsync("ann@example.com");
        (created.FirstName, created.Phone, created.AcceptsMarketing).ShouldBe(("Ann", "+33456", true));
        created.Tags.ShouldBe(["a", "b"]);
        created.ExtendedData["Shopify:CustomerId"].ToString().ShouldBe("6789");
        (await AddressesAsync("ann@example.com")).ShouldHaveSingleItem().PostalCode.ShouldBe("01234");

        var run = await _runner.ImportAsync(DataSyncEntityType.Customers,
            header + "'6789,Anna,Lee,ann@example.com,yes,,5 Road,,Paris,,FR,'01234,'+33123,'+33456,no,10.00,1,,no,\"a, b\"\n");
        run.ItemsUpdated.ShouldBe(1);
        (await CustomerAsync("ann@example.com")).FirstName.ShouldBe("Anna");
        (await AddressesAsync("ann@example.com")).Count.ShouldBe(1);
    }

    /// <summary>
    /// A blank says nothing, so the row is about the address the customer has. It never adds an incomplete second one.
    /// </summary>
    [Theory]
    [InlineData("Default Address Address1")]
    [InlineData("Default Address City")]
    [InlineData("Default Address Zip")]
    [InlineData("Default Address Country Code")]
    public async Task ABlankAddressCell_DoesNotAddASecondAddress(string column)
    {
        await SeedAsync();
        var csv = CsvTestEditor.Edit(await _runner.ExportAsync(DataSyncEntityType.Customers), "Email", "plain@example.com", column, "");
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        foreach (var mode in new[] { DataSyncUpdateMode.PatchNonEmpty, DataSyncUpdateMode.CreateAndUpdate })
        {
            await _runner.ImportAsync(DataSyncEntityType.Customers, csv, o => o.UpdateMode = mode, clearBlankValues: true);
            before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
        }
    }

    [Fact]
    public async Task AnIncompleteNewAddress_IsLeftOut_AndTheResultSaysSo()
    {
        await SeedAsync();
        const string csv = "First Name,Last Name,Email,Default Address Address1,Default Address City,Default Address Country Code,Default Address Zip\n" +
                           "Pat,Smith,plain@example.com,9 Other Road,,GB,M1 1AA\n";

        var run = await _runner.ImportAsync(DataSyncEntityType.Customers, csv);

        (await AddressesAsync("plain@example.com")).ShouldHaveSingleItem().AddressOne.ShouldBe("1 High Street");
        await using var db = _fixture.CreateDbContext();
        (await db.DataSyncIssues.AsNoTracking().SingleAsync(i => i.RunId == run.Id)).Code.ShouldBe("customer_address_incomplete");
    }

    /// <summary>
    /// The default address is "Unit 2" in the same building. The row is about "Unit 1", whatever its other cells say.
    /// </summary>
    /// <param name="phone">The phone cell, or null when the file has no such column.</param>
    [Theory]
    [InlineData("Unit 1", "0111")]
    [InlineData("Unit 1", "0222")]
    [InlineData("Unit 1", "0999")]
    [InlineData("Unit 1", "")]
    [InlineData("Unit 1", null)]
    [InlineData("  UNIT   1 ", "0999")]
    public async Task ARowAboutAnotherAddressInTheSameBuilding_LeavesTheDefaultAddressAlone(string secondLine, string? phone)
    {
        await SeedBuildingAsync(("Unit 2", "Acme", "0222"), ("Unit 1", "Bolt", "0111"), ("Unit 3", null, "0999"));

        foreach (var isConfirmed in new[] { false, true })
        {
            await _runner.ImportAsync(DataSyncEntityType.Customers, BuildingRow(secondLine, "Acme", phone), clearBlankValues: isConfirmed);

            var addresses = await AddressesAsync("pat@example.com");
            addresses.Count.ShouldBe(3);
            addresses.Select(a => (a.IsDefault, a.AddressTwo?.ToUpperInvariant(), a.Phone)).ShouldContain((true, "UNIT 2", "0222"));
            addresses.Select(a => (a.IsDefault, a.AddressTwo, a.Phone)).ShouldContain((false, "Unit 3", "0999"));
            var expected = phone switch { null => "0111", "" => isConfirmed ? null : "0111", _ => phone };
            addresses.Single(a => a.Company == "Acme" && !a.IsDefault).Phone.ShouldBe(expected);
        }
    }

    /// <summary>
    /// Addresses are written as "second line/company/phone", with the default one first.
    /// </summary>
    [Theory]
    // Another second line, and one cell that tells which address it is
    [InlineData("Unit 2/Acme/0222", "Unit 1/Bolt/0111", null, "Bolt", "0111", "Unit 2/Acme/0222", "Unit 1/Bolt/0111")]
    [InlineData("Unit 2/Acme/0222", "Unit 2/Bolt/0111", "Unit 2", "Bolt", "0999", "Unit 2/Acme/0222", "Unit 2/Bolt/0999")]
    // A blank second line is the address without one, unless the row has the phone of the other address
    [InlineData("Unit 2//0222", "//0111", "", "", "0999", "Unit 2//0222", "//0999")]
    [InlineData("Unit 2//0222", "//0111", "", "", "0222", "Unit 2//0222", "//0111")]
    [InlineData("//0222", "Unit 1//0111", "Unit 1", "", "0999", "//0222", "Unit 1//0999")]
    // The same address twice, and nothing that tells them apart: the columns are named after the default address
    [InlineData("Unit 2//0222", "Unit 2//0222", "Unit 2", "", "0999", "Unit 2//0999", "Unit 2//0222")]
    [InlineData("Unit 2//0222", "Unit 2//0111", "Unit 2", "", "0111", "Unit 2//0222", "Unit 2//0111")]
    public async Task AddressesInOneBuilding_AreToldApart(
        string defaultAddress, string otherAddress, string? secondLine, string company, string phone, string expectedDefault, string expectedOther)
    {
        await SeedBuildingAsync(Split(defaultAddress), Split(otherAddress));

        await _runner.ImportAsync(DataSyncEntityType.Customers, BuildingRow(secondLine, company, phone));

        var addresses = await AddressesAsync("pat@example.com");
        addresses.Count.ShouldBe(2);
        addresses.OrderByDescending(a => a.IsDefault).Select(a => $"{a.AddressTwo}/{a.Company}/{a.Phone}").ShouldBe([expectedDefault, expectedOther]);

        static (string?, string?, string?) Split(string address) => address.Split('/') is [var line, var company, var phone]
            ? (line.Length == 0 ? null : line, company.Length == 0 ? null : company, phone)
            : default;
    }

    /// <summary>
    /// Another flat is another address, also when an old file still has the flat number that was corrected in the shop.
    /// </summary>
    [Theory]
    [InlineData(DataSyncUpdateMode.CreateAndUpdate)]
    [InlineData(DataSyncUpdateMode.PatchNonEmpty)]
    public async Task ASecondLineThatNoAddressHas_IsAddedAsAnotherAddress(DataSyncUpdateMode mode)
    {
        await SeedBuildingAsync(("Unit 5", "Acme", "0222"));
        var csv = BuildingRow("Unit 2", "Acme", "0333");

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Customers, csv, o => o.UpdateMode = mode);
        await _runner.ImportAsync(DataSyncEntityType.Customers, csv, o => o.UpdateMode = mode);
        await _runner.ImportAsync(DataSyncEntityType.Customers, csv, o => o.UpdateMode = mode);

        preview.DryRunPreview!.Warnings.ShouldContain(w => w.Contains("added next to the existing addresses"));
        (await AddressesAsync("pat@example.com")).OrderByDescending(a => a.IsDefault).Select(a => $"{a.IsDefault} {a.AddressTwo}/{a.Company}/{a.Phone}")
            .ShouldBe(["True Unit 5/Acme/0222", "False Unit 2/Acme/0333"]);
    }

    [Theory]
    [InlineData("777")]
    [InlineData("1df9ae56-f5f2-4426-8f7f-664d922553a2")]
    public async Task AnUnknownIdOnRowsOfTwoCustomers_IsIgnored_SoASecondImportDoesNotMixThem(string id)
    {
        await SeedAsync();
        var csv = $"Customer ID,First Name,Last Name,Email,Phone\n{id},Plain,Buyer,plain@example.com,111\n{id},Other,Person,other-person@example.com,\n";
        var old = await CustomerAsync("plain@example.com");

        await _runner.ImportAsync(DataSyncEntityType.Customers, csv);
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);
        await _runner.ImportAsync(DataSyncEntityType.Customers, csv);

        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
        (await CustomerAsync("plain@example.com")).Id.ShouldBe(old.Id);
        var other = await CustomerAsync("other-person@example.com");
        other.FirstName.ShouldBe("Other");
        other.LastName.ShouldBe("Person");
        other.Phone.ShouldBeNull();
    }

    [Fact]
    public async Task ASecondLine_IsFilledInWhenTheOnlyAddressHasNone()
    {
        await SeedBuildingAsync((null, "Acme", "0222"));

        await _runner.ImportAsync(DataSyncEntityType.Customers, BuildingRow("Unit 2", "Acme", "0222"));

        (await AddressesAsync("pat@example.com")).ShouldHaveSingleItem().AddressTwo.ShouldBe("Unit 2");
    }

    [Fact]
    public async Task ARowAboutAnAddressStoredWithoutPostcode_LeavesTheOtherFlatAlone()
    {
        await SeedBuildingAsync(("Unit 1", "Bolt", "0111"), ("Unit 2", "Acme", "0222"), (null, "Crux", "0444"));
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.CustomerAddresses.SingleAsync(a => a.AddressTwo == "Unit 1")).PostalCode = null;
            await db.SaveChangesAsync();
        }

        await _runner.ImportAsync(DataSyncEntityType.Customers, BuildingRow("Unit 1", "Bolt", "0999"));

        (await AddressesAsync("pat@example.com")).Select(a => $"{a.AddressTwo}/{a.Company}/{a.Phone}/{a.PostalCode}").Order(StringComparer.Ordinal)
            .ShouldBe(["/Crux/0444/LS1 1AA", "Unit 1/Bolt/0111/", "Unit 1/Bolt/0999/LS1 1AA", "Unit 2/Acme/0222/LS1 1AA"]);
    }

    /// <summary>
    /// The Shopify API sends every address of a customer. Two that differ only in the second line are two addresses.
    /// </summary>
    [Theory]
    [InlineData("Flat 1", "Flat 2")]
    [InlineData("Flat 1", "")]
    [InlineData("", "Flat 2")]
    public async Task AShopifyAddressThatDiffersOnlyInTheSecondLine_IsAdded(string first, string second)
    {
        await SeedBuildingAsync((first.Length == 0 ? null : first, null, null));
        const string street = "\"\"address1\"\":\"\"1 High Street\"\",\"\"city\"\":\"\"Leeds\"\",\"\"zip\"\":\"\"LS1 1AA\"\",\"\"countryCodeV2\"\":\"\"GB\"\"";
        var csv = "Email,First Name,Last Name,Default Address Address1,Default Address Address2,Default Address City,Default Address Zip,Default Address Country Code,Merchello:AdditionalAddressesJson\n" +
                  $"pat@example.com,Pat,Smith,1 High Street,{first},Leeds,LS1 1AA,GB,\"[{{{street},\"\"address2\"\":\"\"{first}\"\"}},{{{street},\"\"address2\"\":\"\"{second}\"\"}}]\"\n";

        await _runner.ImportAsync(DataSyncEntityType.Customers, csv);
        await _runner.ImportAsync(DataSyncEntityType.Customers, csv);

        (await AddressesAsync("pat@example.com")).Select(a => a.AddressTwo ?? string.Empty).Order(StringComparer.Ordinal)
            .ShouldBe(new[] { first, second }.Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// The first address is the default one. Each has another name, which the file does not contain.
    /// </summary>
    private async Task SeedBuildingAsync(params (string? SecondLine, string? Company, string? Phone)[] addresses)
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("pat@example.com", "Pat", "Smith");
        await builder.SaveChangesAsync();
        var factory = new CustomerAddressFactory();
        await using var db = _fixture.CreateDbContext();
        db.CustomerAddresses.AddRange(addresses.Select((a, i) => factory.Create(customer.Id, $"Address {i}", AddressType.Both, i == 0, $"Name {i}", a.Company,
            "1 High Street", a.SecondLine, "Leeds", null, null, "LS1 1AA", "United Kingdom", "GB", a.Phone)));
        await db.SaveChangesAsync();
    }

    private static string BuildingRow(string? secondLine, string company, string? phone)
    {
        List<(string Column, string? Cell)> cells =
        [
            ("Email", "pat@example.com"), ("First Name", "Pat"), ("Last Name", "Smith"), ("Default Address Company", company), ("Default Address Address1", "1 High Street"),
            ("Default Address Address2", secondLine), ("Default Address City", "Leeds"), ("Default Address Zip", "LS1 1AA"), ("Default Address Country Code", "GB"),
            ("Default Address Phone", phone)
        ];
        cells.RemoveAll(c => c.Cell == null);
        return string.Join(',', cells.Select(c => c.Column)) + "\n" + string.Join(',', cells.Select(c => c.Cell)) + "\n";
    }

    private async Task<Customer> CustomerAsync(string email)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Customers.AsNoTracking().SingleAsync(c => c.Email == email);
    }

    private async Task<List<CustomerAddress>> AddressesAsync(string email)
    {
        var id = (await CustomerAsync(email)).Id;
        await using var db = _fixture.CreateDbContext();
        return await db.CustomerAddresses.AsNoTracking().Where(a => a.CustomerId == id).ToListAsync();
    }

    /// <summary>
    /// The customer ID and the email address were emptied, so nothing names the customer any more.
    /// </summary>
    [Theory]
    [InlineData("plain@example.com")]
    [InlineData("empty@example.com")]
    public async Task ARowWithoutIdAndEmail_NeverAddsASecondCustomer(string email)
    {
        await SeedAsync();
        var csv = await _runner.ExportAsync(DataSyncEntityType.Customers);
        csv = CsvTestEditor.Edit(CsvTestEditor.Edit(csv, "Email", email, "Customer ID", ""), "Email", email, "Email", "");
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Customers, csv);
        var run = await _runner.ImportAsync(DataSyncEntityType.Customers, csv);

        (preview.DryRunPreview!.WillCreateCount, run.ItemsCreated, run.ErrorCount).ShouldBe((0, 0, 1));
        preview.DryRunPreview.Warnings.Count(w => w.Contains("no customer ID and no email address")).ShouldBe(1);
        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    internal async Task SeedAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var plain = builder.CreateCustomer("plain@example.com", "Pat", "Smith");
        plain.Phone = "0123";
        plain.Notes = "Plain note";
        plain.TaxExempt = true;
        plain.TaxExemptionNumber = "GB123";
        plain.AcceptsMarketing = true;
        plain.AcceptsMarketingUpdatedAtUtc = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        plain.SetTags(["retail"]);

        var awkward = builder.CreateCustomer("Awkward.Case@Example.com", "'t Hooft, \"Jan\"", "=Müller");
        awkward.Phone = "+44 (0)20 7946 0000";
        awkward.Notes = "Line one,\nline \"two\"\n\n- end";
        awkward.SetTags(["VIP, gold", "'90s", "=sum"]);

        var shopify = builder.CreateCustomer("shopify@example.com", "Shop", "Buyer");
        shopify.ExtendedData["Shopify:CustomerId"] = "0012345";
        builder.CreateCustomer("empty@example.com", " ", "");
        await builder.SaveChangesAsync();

        var factory = new CustomerAddressFactory();
        List<CustomerAddress> addresses =
        [
            factory.Create(plain.Id, "Home", AddressType.Both, true, "Pat Smith", "Old Company", "1 High Street", "Flat 2", "Leeds",
                "West Yorkshire", null, "LS1 1AA", "United Kingdom", "GB", "0113"),
            // Two addresses in one building, neither of them the default
            factory.Create(awkward.Id, "Work", AddressType.Billing, false, "Jan", "A, \"B\" & C", "Straße 5,\nHof 2", "Unit 1", "Zürich",
                "Zürich", "ZH", "0801", "Switzerland", "CH", "+41 44"),
            factory.Create(awkward.Id, "Store", AddressType.Shipping, false, "Jan", null, "Straße 5,\nHof 2", "Unit 2", "Zürich",
                "Zürich", "ZH", "0801", "Switzerland", "CH", null)
        ];
        addresses[1].DateUpdated = addresses[2].DateUpdated = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        // The export takes the first one, which has more fields
        (addresses[1].Id, addresses[2].Id) = (new Guid("11111111-1111-1111-1111-111111111111"), new Guid("22222222-2222-2222-2222-222222222222"));
        await using var db = _fixture.CreateDbContext();
        db.CustomerAddresses.AddRange(addresses);
        await db.SaveChangesAsync();
    }
}
