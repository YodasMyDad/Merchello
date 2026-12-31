using System.Text.Json;
using Merchello.Core.Mcp.Models;
using Merchello.Tests.Http;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.Mcp.Review;

/// <summary>
/// A store has a complete set of provider settings of its own, or uses the global
/// one. The screen of a hand-off has to say what the store gets.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class McpProviderHandoffStoreTests(MerchelloHttpFixture site, ITestOutputHelper output)
{
    private readonly McpProposalReviewHost _host = new(site);

    [Theory]
    [InlineData("only one value")]
    [InlineData("all required values")]
    [InlineData("global values stay hidden")]
    public async Task AStoreThatUsedTheGlobalSettings_GetsWhatTheScreenShows(string what)
    {
        var secondStore = await _host.SecondStoreAsync();
        await _host.QueryAsync(db => db.ProviderConfigurations.Where(p => p.ProviderKey == "braintree").ExecuteDeleteAsync());
        // A global set, as in a shop with several stores
        var global = await _host.ApplyAsync(await _host.StageAsync(McpActionKind.ProviderHandoff, new
        {
            category = "payment", alias = "braintree", displayName = "Global Braintree", enableAfterSave = true,
            configuration = new Dictionary<string, string> { ["merchantId"] = "global-merchant", ["publicKey"] = "global-public", ["merchantAccountId"] = "global-account" }
        }), new Dictionary<string, string> { ["privateKey"] = "global private key" });
        global.Succeeded.ShouldBeTrue(global.ErrorMessage);
        await _host.QueryAsync(db => db.ProviderConfigurations.Where(p => p.ProviderKey == "braintree").ExecuteUpdateAsync(s => s.SetProperty(p => p.StoreId, (Guid?)null)));
        _host.StoreId = secondStore;
        var configuration = what == "only one value"
            ? new Dictionary<string, string> { ["merchantId"] = "store-merchant" }
            : new Dictionary<string, string> { ["merchantId"] = "store-merchant", ["publicKey"] = "store-public" };
        var proposal = await _host.StageAsync(McpActionKind.ProviderHandoff, new { category = "payment", alias = "braintree", configuration });
        output.WriteLine("SHOWN " + string.Join(" | ", proposal.Preview!.Changes.Select(c => $"{c.Entity}/{c.Field}[{c.Operation}]: {c.OldValue} -> {c.NewValue} ({c.Note})")));
        output.WriteLine("NOTES " + string.Join(" | ", proposal.Preview.Warnings.Concat(proposal.Preview.Skipped)));

        if (what == "global values stay hidden")
        {
            // The preview is also the answer to the assistant, and a store may only see the names of the global settings
            proposal.Preview.Changes.ShouldNotContain(c => (c.OldValue ?? "").StartsWith("global-"));
            return;
        }

        var secrets = new Dictionary<string, string> { ["privateKey"] = "store private key" };
        if (what == "only one value")
        {
            // The window asks for what the assistant left out. Without it, nothing is saved.
            JsonSerializer.Serialize(proposal.Preview.Metadata).ShouldContain("publicKey");
            (await _host.ApplyAsync(proposal, secrets)).ErrorMessage!.ShouldContain("never a mix of both");
            proposal = await _host.StageAsync(McpActionKind.ProviderHandoff, new { category = "payment", alias = "braintree", configuration });
            secrets["publicKey"] = "store-public";
        }

        var result = await _host.ApplyAsync(proposal, secrets);

        output.WriteLine($"RESULT {result.Succeeded} {result.ErrorMessage}");
        var rows = await _host.QueryAsync(db => db.ProviderConfigurations.AsNoTracking().Where(p => p.ProviderKey == "braintree").ToListAsync());
        foreach (var row in rows)
        {
            output.WriteLine($"ROW store {row.StoreId} name {row.DisplayName} enabled {row.IsEnabled} settings {row.SettingsJson?.Length}");
        }

        result.Succeeded.ShouldBeTrue(result.ErrorMessage);
        rows.Count.ShouldBe(2);
        rows.Single(r => r.StoreId == secondStore).DisplayName.ShouldBe("Global Braintree");

        // The store no longer has the global account and name, so the screen has to say so
        proposal.Preview!.Changes.ShouldContain(c => c.Field.EndsWith("merchantAccountId", StringComparison.OrdinalIgnoreCase) || (c.Note ?? "").Contains("global", StringComparison.OrdinalIgnoreCase));
        var switched = proposal.Preview.Changes.Single(c => c.Field == "SettingsInUse");
        switched.OldValue.ShouldBe("global settings (merchantAccountId, merchantId, privateKey, publicKey)");
        switched.NewValue.ShouldBe("only this store's own settings");
        switched.Note!.ShouldContain("this store gets none: merchantAccountId.");
        proposal.Preview.Warnings[0].ShouldContain("After you save, it uses only its own settings.");
    }
}
