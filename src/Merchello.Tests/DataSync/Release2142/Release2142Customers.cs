using Merchello.Core.Customers.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Tests.DataSync.Release2142;

/// <summary>
/// The customer file of release 2.14.2.
/// </summary>
internal static class Release2142Customers
{
    private static readonly string[] Headers =
    [
        "Customer ID", "First Name", "Last Name", "Email", "Phone",
        "Accepts Email Marketing", "Tax Exempt", "Tags", "Note",
        "Default Address Company", "Default Address Address1", "Default Address Address2",
        "Default Address City", "Default Address Province Code", "Default Address Country Code",
        "Default Address Zip", "Default Address Phone"
    ];

    public static async Task<string> ExportAsync(ServiceTestFixture fixture)
    {
        await using var db = fixture.CreateDbContext();
        var customers = await db.Customers.AsNoTracking().Where(c => !c.IsAnonymized).OrderBy(c => c.Id).ToListAsync();
        var addresses = (await db.CustomerAddresses.AsNoTracking()
                .OrderByDescending(a => a.IsDefault)
                .ThenByDescending(a => a.DateUpdated)
                .ToListAsync())
            .ToLookup(a => a.CustomerId);
        return Release2142Csv.Write(Headers, customers.Select(c => Map(c, addresses[c.Id].FirstOrDefault())));
    }

    private static Dictionary<string, string?> Map(Customer c, CustomerAddress? addr) => new(StringComparer.OrdinalIgnoreCase)
    {
        ["Customer ID"] = c.ExtendedData.TryGetValue("Shopify:CustomerId", out var id) ? id.UnwrapJsonElement()?.ToString() : c.Id.ToString(),
        ["First Name"] = c.FirstName,
        ["Last Name"] = c.LastName,
        ["Email"] = c.Email,
        ["Phone"] = c.Phone,
        ["Accepts Email Marketing"] = c.AcceptsMarketing ? "yes" : "no",
        ["Tax Exempt"] = c.TaxExempt ? "yes" : "no",
        ["Tags"] = string.Join(", ", c.Tags),
        ["Note"] = c.Notes,
        ["Default Address Company"] = addr?.Company,
        ["Default Address Address1"] = addr?.AddressOne,
        ["Default Address Address2"] = addr?.AddressTwo,
        ["Default Address City"] = addr?.TownCity,
        ["Default Address Province Code"] = addr?.CountyStateCode ?? addr?.CountyState,
        ["Default Address Country Code"] = addr?.CountryCode,
        ["Default Address Zip"] = addr?.PostalCode,
        ["Default Address Phone"] = addr?.Phone
    };
}
