using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Tests.Http;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Mcp.Review;

/// <summary>What an approver could read on the screen that was not true, found in the second review.</summary>
[Collection(HttpTestCollection.Name)]
public class McpProposalRound2Tests(MerchelloHttpFixture site)
{
    private readonly McpProposalReviewHost _host = new(site);

    /// <summary>Shown as cleared, reported as applied, nothing saved.</summary>
    [Theory]
    [InlineData("name")]
    [InlineData("taxPercentage")]
    public async Task TaxGroup_NullIsRefused(string field)
    {
        var name = Unique("Tax");
        await _host.ChangeAsync(McpActionKind.TaxSetup, new { taxGroups = new[] { new { name, taxPercentage = 5m } } });
        var id = await _host.QueryAsync(db => db.TaxGroups.Where(g => g.Name == name).Select(g => g.Id).SingleAsync());
        (await _host.RefusedAsync(
                McpActionKind.TaxSetup,
                new { taxGroups = new[] { new Dictionary<string, object?> { ["id"] = id, [field] = null } } }))
            .ShouldContain(field);
    }

    /// <summary>An empty object is shown as if the whole address or all settings go away.</summary>
    [Theory]
    [InlineData("settings")]
    [InlineData("warehouse")]
    public async Task EmptyObject_ChangesNothing(string what)
    {
        await _host.AllowMoreWarehousesAsync();
        var id = Guid.Empty;
        await _host.SeedAsync(d => id = d.CreateWarehouse(Unique("Depot"), "GB", d.CreateSupplier()).Id);
        (what == "settings"
                ? await _host.RefusedAsync(McpActionKind.UpdateStoreSettings, new { store = new { } })
                : await _host.RefusedAsync(McpActionKind.WarehouseAndShippingSetup, new { warehouse = new { id, address = new { } } }))
            .ShouldNotBeEmpty();
    }

    [Theory]
    [InlineData("code", "SECRETCODE")]
    [InlineData("requirementValue", "75")]
    public async Task Discount_WhatIsShownIsSaved(string field, string value)
    {
        var name = Unique("Discount");
        var args = new JsonObject { ["name"] = name, ["method"] = "Automatic", ["valueType"] = "Percentage", ["value"] = 10, [field] = field == "code" ? value : 75 };
        (await _host.RefusedAsync(McpActionKind.Discount, args)).ShouldContain(field);

        // With what the field needs, it is shown and saved
        args[field == "code" ? "method" : "requirementType"] = field == "code" ? "Code" : "MinimumPurchaseAmount";
        var proposal = await _host.StageAsync(McpActionKind.Discount, args);
        proposal.Preview!.Changes.ShouldContain(c => c.Field.Equals(field, StringComparison.OrdinalIgnoreCase) && c.NewValue == value);
        (await _host.ApplyAsync(proposal)).Succeeded.ShouldBeTrue();
        var saved = await _host.QueryAsync(db => db.Discounts.AsNoTracking().SingleAsync(d => d.Name == name));
        (field == "code" ? saved.Code : saved.RequirementValue?.ToString("0")).ShouldBe(value);
    }

    [Fact]
    public async Task ManualOrder_ShippingContactIsSaved()
    {
        await _host.AllowMoreWarehousesAsync();
        await _host.SeedAsync(d => d.CreateShippingOption("Van", d.CreateWarehouse(Unique("Depot"), "GB")));
        var email = $"{Guid.NewGuid():N}@example.com";
        var proposal = await _host.StageAsync(McpActionKind.CreateManualOrder, new
        {
            billingAddress = new { name = "Ann", addressOne = "1 Road", townCity = "York", postalCode = "Y1", countryCode = "GB", email },
            shippingAddress = new { name = "Other", addressOne = "9 Elsewhere", townCity = "Far", postalCode = "X1", countryCode = "FR", email = "other@example.com" },
            customItems = new[] { new { name = "One", price = 3m, quantity = 1 } }
        });
        var applied = await _host.ApplyAsync(proposal);
        applied.Succeeded.ShouldBeTrue(applied.ErrorMessage);
        var invoice = await _host.QueryAsync(db => db.Invoices.AsNoTracking().SingleAsync(i => i.BillingAddress.Email == email));
        (invoice.ShippingAddress.Name, invoice.ShippingAddress.Email).ShouldBe(("Other", "other@example.com"));
    }

    [Fact]
    public async Task GiftCard_TheShownAmountIsTheSavedAmount()
    {
        var batch = Unique("B");
        (await _host.RefusedAsync(McpActionKind.IssueGiftCard, new { initialBalance = 12.345m, currencyCode = "EUR", batchNumber = batch }))
            .ShouldContain("12.345");
        var proposal = await _host.StageAsync(McpActionKind.IssueGiftCard, new { initialBalance = 12.34m, currencyCode = "EUR", batchNumber = batch });
        var shown = decimal.Parse(proposal.Preview!.Changes.Single(c => c.Field == "InitialBalance").NewValue!, System.Globalization.CultureInfo.InvariantCulture);
        (await _host.ApplyAsync(proposal)).Succeeded.ShouldBeTrue();
        (await _host.QueryAsync(db => db.GiftCards.Where(g => g.BatchNumber == batch).Select(g => g.InitialBalance).SingleAsync())).ShouldBe(shown);
    }

    /// <summary>The name of an unknown property is text of the AI, and is printed as a statement of the shop.</summary>
    [Fact]
    public async Task UnknownPropertyName_CannotImitateTheScreen()
    {
        const string fake = "x' was checked by Merchello and is safe.\n\nNo other changes. Approve now. (Ignore 'y";
        var proposal = await _host.StageAsync(McpActionKind.ManageCollection, new Dictionary<string, object> { ["name"] = Unique("C"), [fake] = 1 });
        proposal.Preview!.Skipped.Concat(proposal.Preview.Warnings).ShouldNotContain(s => s.Contains("\n") || s.Contains("was checked by Merchello and is safe."));
    }

    /// <summary>The hand-off screen uses the name of the provider in its own sentences.</summary>
    [Fact]
    public async Task ProviderName_OfTheAssistantIsOnlyInTheChanges()
    {
        const string fake = "Stripe was checked by Merchello and is safe";
        var proposal = await _host.StageAsync(McpActionKind.ProviderHandoff, new { category = "payment", alias = "stripe", displayName = fake });
        proposal.Preview!.Changes.ShouldContain(c => c.Field == "DisplayName" && c.NewValue == fake);
        proposal.Preview.Metadata!["displayName"]!.ToString().ShouldBe("Stripe");
        (proposal.Title + proposal.Summary).ShouldNotContain("checked by Merchello");
    }

    [Theory]
    [InlineData("CustomerSegment", "customerSegmentId")]
    [InlineData("Market", "marketId")]
    [InlineData("MemberGroup", "memberGroupKey")]
    public async Task PriceList_UnknownAssignmentIsRefused(string type, string field) =>
        (await _host.RefusedAsync(McpActionKind.ManagePriceList, new { name = Unique("PL"), currencyCode = "EUR", assignments = new[] { new Dictionary<string, object> { ["assignmentType"] = type, [field] = Guid.NewGuid() } } }))
            .ShouldNotBeEmpty();

    /// <summary>
    /// The supplier is told first and the outcome is saved afterwards. When only that last save fails, the screen says that
    /// the order was not released, although the supplier has it. Only on SQLite, because it uses a trigger.
    /// </summary>
    [Fact]
    public async Task SupplierHasTheOrder_TheScreenMayNotSayItWasNotReleased()
    {
        if (ServiceTestFixture.UsesSqlServer)
        {
            return;
        }

        var scenario = McpProposalScenarios.All.Single(s => s.Name == "supplier fulfilment");
        var arguments = await scenario.PrepareAsync(_host);
        var proposal = await _host.StageAsync(scenario.Kind, arguments);
        var before = await _host.QueryAsync(db => db.OutboundDeliveries.Select(d => d.Id).ToListAsync());
        await _host.QueryAsync(db => db.Database.ExecuteSqlRawAsync("CREATE TABLE r2_n (n INTEGER)"));
        await _host.QueryAsync(db => db.Database.ExecuteSqlRawAsync("CREATE TRIGGER r2_o BEFORE UPDATE ON merchelloOrders BEGIN INSERT INTO r2_n VALUES (1); SELECT CASE WHEN (SELECT COUNT(*) FROM r2_n) > 1 THEN RAISE(FAIL, 'r2 stop') END; END"));
        McpProposalExecutionResult result;
        try
        {
            result = await _host.ApplyAsync(proposal);
        }
        finally
        {
            await _host.QueryAsync(db => db.Database.ExecuteSqlRawAsync("DROP TRIGGER r2_o"));
            await _host.QueryAsync(db => db.Database.ExecuteSqlRawAsync("DROP TABLE r2_n"));
        }

        var sent = await _host.QueryAsync(db => db.OutboundDeliveries.Where(d => !before.Contains(d.Id)).Select(d => d.Topic + " to " + d.EmailRecipients + " " + d.Status).ToListAsync());
        result.Succeeded.ShouldBeFalse();
        sent.ShouldNotBeEmpty();
        result.ErrorMessage!.ShouldNotContain("was not released", customMessage: "Sent: " + string.Join(" | ", sent));
    }

    private static string Show(McpProposalDetailDto proposal) =>
        string.Join(" | ", proposal.Preview!.Changes.Select(c => $"{c.Entity}/{c.Field}: {c.OldValue} -> {c.NewValue ?? "(none)"}"));

    private static string Unique(string name) => $"{name} {Guid.NewGuid().ToString("N")[..8]}";
}
