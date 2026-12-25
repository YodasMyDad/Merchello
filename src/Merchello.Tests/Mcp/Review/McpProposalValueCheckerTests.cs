using System.Reflection;
using System.Runtime.CompilerServices;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Products.Models;
using Merchello.Tests.Http;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Mcp.Review;

/// <summary>
/// A value is stored as the reviewer sees it, or it is refused when it is staged: the same on SQLite and SQL Server.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class McpProposalValueCheckerTests(MerchelloHttpFixture site)
{
    // The handler works these out or drops them, so they are not in the payload that a person approves
    private static readonly string[] NotInThePayload =
    [
        "BulkCatalogUpdate: priceAdjustment.",
        "BulkCatalogUpdate: stockAdjustment.",
        "CreateManualOrder: customItems.addons."
    ];

    private readonly McpProposalReviewHost _host = new(site);

    /// <summary>A handler or field added later cannot be forgotten: this test names what is missing.</summary>
    [Fact]
    public async Task EveryTextAndNumber_HasAKnownLimit()
    {
        var model = await _host.QueryAsync(db => Task.FromResult(db.Model));
        var handlers = typeof(IMcpProposalHandler).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && t.IsAssignableTo(typeof(IMcpProposalHandler)))
            .ToList();
        handlers.Count.ShouldBe(Enum.GetValues<McpActionKind>().Length);

        var unknown = new List<string>();
        foreach (var type in handlers)
        {
            var kind = ((IMcpProposalHandler)RuntimeHelpers.GetUninitializedObject(type)).ActionKind;
            var fields = ListFields(ArgumentsOf(type), string.Empty);
            unknown.AddRange(fields.Where(f => !McpProposalValueChecker.IsKnown(kind, f, model)).Select(f => $"{kind}: {f}"));
        }

        unknown.RemoveAll(f => NotInThePayload.Any(f.StartsWith));

        unknown.ShouldBeEmpty("Add these fields to McpProposalValueChecker.");
    }

    [Theory]
    [InlineData(McpActionKind.ManageCollection, typeof(ProductCollection))]
    [InlineData(McpActionKind.ManageFilterGroup, typeof(ProductFilterGroup))]
    public async Task ALongName_IsSavedUpToTheLimit_AndRefusedAboveIt(McpActionKind kind, Type entity)
    {
        var limit = await _host.QueryAsync(db => Task.FromResult(db.Model.FindEntityType(entity)!.FindProperty("Name")!.GetMaxLength()!.Value));
        var longest = Unique(string.Empty).PadRight(limit, 'n');

        await _host.ChangeAsync(kind, new { name = longest });

        (await _host.RefusedAsync(kind, new { name = longest + "n" }))
            .ShouldBe($"name is {limit + 1} characters long. The limit is {limit}. Send a shorter text.");
        (await _host.QueryAsync(db => kind switch
        {
            McpActionKind.ManageCollection => db.ProductCollections.CountAsync(e => e.Name == longest),
            _ => db.ProductFilterGroups.CountAsync(e => e.Name == longest)
        })).ShouldBe(1);
    }

    /// <summary>The name of a product type has no limit in the database. The title of a proposal has one.</summary>
    [Fact]
    public async Task ANameWithoutALimit_IsShortInTheTitle_AndCompleteInTheChanges()
    {
        var name = Unique("Type").PadRight(3000, 'n');

        var proposal = await _host.StageAsync(McpActionKind.ManageProductType, new { name });

        proposal.Title.Length.ShouldBeLessThan(150);
        proposal.Preview!.Changes.ShouldContain(c => c.Field == "Name" && c.NewValue == name);
        (await _host.ApplyAsync(proposal)).Succeeded.ShouldBeTrue();
        (await _host.QueryAsync(db => db.ProductTypes.CountAsync(e => e.Name == name))).ShouldBe(1);
    }

    [Fact]
    public async Task AValueInAList_IsNamedInTheAnswer()
    {
        (await _host.RefusedAsync(McpActionKind.TaxSetup, new { taxGroups = new[] { new { name = "VAT", taxPercentage = 1.23456m } } }))
            .ShouldBe("taxGroups[0].taxPercentage 1.23456 has too many decimals, so it would be stored as 1.2346. The limit is 4 decimals.");
        (await _host.RefusedAsync(McpActionKind.ManageFilterGroup, new { name = Unique("Group"), filters = new[] { new { name = new string('n', 5000) } } }))
            .ShouldStartWith("filters[0].name is 5000 characters long. The limit is ");
    }

    [Fact]
    public async Task AnAmountWithMoreDecimalsThanItsCurrency_IsRefused()
    {
        (await _host.RefusedAsync(McpActionKind.IssueGiftCard, new { initialBalance = 1000.5m, currencyCode = "JPY" })).ShouldContain("JPY");
        await _host.StageAsync(McpActionKind.IssueGiftCard, new { initialBalance = 1000m, currencyCode = "JPY" });
    }

    [Theory]
    [InlineData("store", "email", "not an address")]
    [InlineData("store", "websiteUrl", "javascript:alert(1)")]
    [InlineData("policies", "termsUrl", "//evil.example")]
    [InlineData("email", "defaultFromAddress", "Shop <shop@example.com>")]
    [InlineData("email", "defaultFromName", "Shop\nBcc: someone@example.com")]
    public async Task ASettingThatCannotBeSaved_IsRefusedWhenStaging(string section, string field, string value) =>
        (await _host.RefusedAsync(
                McpActionKind.UpdateStoreSettings,
                new Dictionary<string, object> { [section] = new Dictionary<string, object> { [field] = value } }))
            .ShouldStartWith($"{section}.{field} must be ");

    [Theory]
    [InlineData("storeEmail", "not an address")]
    [InlineData("storeWebsiteUrl", "example.com")]
    public async Task AStoreDetailThatCannotBeSaved_IsRefusedWhenStaging(string field, string value) =>
        (await _host.RefusedAsync(
                McpActionKind.StoreSetup,
                new Dictionary<string, object> { ["storeName"] = "Shop", ["storeCurrencyCode"] = "GBP", ["defaultShippingCountry"] = "GB", [field] = value }))
            .ShouldStartWith($"{field} must be ");

    [Theory]
    [InlineData("weightTiers", """[{"countryCode":"GB","minWeightKg":5,"maxWeightKg":5,"surcharge":1}]""", "maxWeightKg")]
    [InlineData("weightTiers", """[{"countryCode":"GB","minWeightKg":0,"maxWeightKg":5,"surcharge":1},{"countryCode":"gb","minWeightKg":4,"surcharge":2}]""", "overlap")]
    [InlineData("costs", """[{"countryCode":"GB","cost":1},{"countryCode":"gb","cost":2}]""", "same destination")]
    [InlineData("postcodeRules", """[{"countryCode":"GB","pattern":"BT","matchType":"Prefix","action":"Block","surcharge":5}]""", "no surcharge")]
    [InlineData("postcodeRules", """[{"countryCode":"GB","pattern":"BT","matchType":"Prefix","action":"Block"},{"countryCode":"GB","pattern":"bt","matchType":"prefix","action":"Block"}]""", "more than once")]
    [InlineData("postcodeRules", """[{"countryCode":"GB","pattern":"BT","matchType":"Nonsense","action":"Block"}]""", "matchType")]
    [InlineData("daysFrom", "0", "daysFrom")]
    public async Task AShippingOptionThatCannotBeSaved_IsRefusedWhenStaging(string field, string json, string reason)
    {
        await _host.AllowMoreWarehousesAsync();
        var id = Guid.Empty;
        await _host.SeedAsync(d => id = d.CreateShippingOption("Van", d.CreateWarehouse(Unique("Depot"), "GB")).Id);
        var option = new System.Text.Json.Nodes.JsonObject { ["id"] = id.ToString(), [field] = System.Text.Json.Nodes.JsonNode.Parse(json) };
        (await _host.RefusedAsync(McpActionKind.WarehouseAndShippingSetup, new { shippingOptions = new[] { option } })).ShouldContain(reason);
    }

    /// <summary>
    /// The type of the arguments, from the call that reads them in the handler. With runtime async the method keeps its
    /// variables itself, and there is no compiler-made class with a field for each.
    /// </summary>
    private static Type ArgumentsOf(Type handler)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        // Store setup stores its arguments in another form
        return handler.GetNestedType("SetupPayload", all) ?? handler.GetNestedTypes(all)
            .SelectMany(t => t.GetFields(all))
            .Select(f => f.FieldType)
            .Concat(handler.GetMethods(all).SelectMany(m => m.GetMethodBody()?.LocalVariables ?? []).Select(v => v.LocalType))
            .First(t => t.IsGenericType && t.GetGenericTypeDefinition() == typeof(McpProposalArguments<>))
            .GetGenericArguments()[0];
    }

    private static IEnumerable<string> ListFields(Type type, string path)
    {
        foreach (var property in type.GetProperties().Where(p => p.CanWrite))
        {
            var name = System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(property.Name);
            var childPath = path.Length == 0 ? name : $"{path}.{name}";
            var value = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            if (value.IsGenericType && !value.IsAssignableTo(typeof(System.Collections.IDictionary)) &&
                value.IsAssignableTo(typeof(System.Collections.IEnumerable)))
            {
                value = value.GetGenericArguments()[0];
            }

            if (value == typeof(string) || value == typeof(decimal))
            {
                yield return childPath;
            }
            else if (value is { IsClass: true } && value.Assembly == typeof(IMcpProposalHandler).Assembly)
            {
                foreach (var child in ListFields(value, childPath))
                {
                    yield return child;
                }
            }
        }
    }

    private static string Unique(string name) => $"{name} {Guid.NewGuid().ToString("N")[..8]}".Trim();
}
