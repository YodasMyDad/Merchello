using System.Text.Json;
using Merchello.Core.AddressLookup.Models;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Tests.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Mcp.Review;

/// <summary>
/// A hand-off in a store that uses the global settings, through the whole proposal service: the answer, the stored
/// proposal, the audit entries and the errors have no global value, and the store gets one complete set.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class McpProviderHandoffCompleteSetTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private const string Mark = "GLOBALVAL";
    private static readonly string[] Aliases = ["braintree", "stripe", "fedex", "shipbob", "avalara", "frankfurter", "google-places"];

    private readonly McpProposalReviewHost _host = new(site);
    private List<ProviderConfiguration> _rowsBefore = [];

    public async Task InitializeAsync()
    {
        _rowsBefore = await _host.QueryAsync(db => db.ProviderConfigurations.AsNoTracking().Where(p => Aliases.Contains(p.ProviderKey)).ToListAsync());
        await DeleteRowsAsync();
    }

    /// <summary>The site is shared with other tests, so its providers get the settings back that they had.</summary>
    public async Task DisposeAsync()
    {
        await DeleteRowsAsync();
        await _host.QueryAsync(db =>
        {
            db.ProviderConfigurations.AddRange(_rowsBefore);
            return db.SaveChangesAsync();
        });
    }

    [Theory]
    [InlineData("payment", "braintree", true)]
    [InlineData("payment", "braintree", false)]
    [InlineData("payment", "stripe", false)]
    [InlineData("shipping", "fedex", false)]
    [InlineData("fulfilment", "shipbob", false)]
    [InlineData("tax", "avalara", false)]
    [InlineData("exchange-rate", "frankfurter", false)]
    [InlineData("address-lookup", "google-places", false)]
    public async Task TheStoreGetsOneCompleteSet_AndNoGlobalValueIsShownAnywhere(string category, string alias, bool asksForLiveMode)
    {
        await using var services = _host.Services.CreateAsyncScope();
        var protector = services.ServiceProvider.GetRequiredService<IProviderSettingsProtector>();
        var (_, _, fields, _) = await services.ServiceProvider.GetRequiredService<IMcpProviderInspectorService>()
            .GetProviderFieldsAsync(category, alias, string.Empty, default);
        var isAddress = category == "exchange-rate";
        var global = JsonSerializer.Serialize(fields.ToDictionary(
            f => f.Key,
            f => isAddress ? $"https://{Mark.ToLowerInvariant()}.example.com" : $"{Mark}-{f.Key}"));
        await _host.QueryAsync(db =>
        {
            var row = CreateRow(category);
            row.ProviderKey = alias;
            row.DisplayName = $"Shared {alias}";
            row.IsEnabled = true;
            row.SettingsJson = protector.Protect(global);
            db.ProviderConfigurations.Add(row);
            return db.SaveChangesAsync();
        });
        var storeId = await _host.SecondStoreAsync();
        _host.StoreId = storeId;
        var auditBefore = await _host.QueryAsync(db => db.AuditTrailEntries.Select(a => a.Id).ToListAsync());

        // The assistant sends one ordinary setting only
        var first = fields.FirstOrDefault(f => !f.IsSensitive && f.IsRequired) ?? fields.First(f => !f.IsSensitive);
        var arguments = new Dictionary<string, object>
        {
            ["category"] = category,
            ["alias"] = alias,
            ["configuration"] = new Dictionary<string, string> { [first.Key] = isAddress ? "https://own.example.com" : $"own-{first.Key}" }
        };
        if (asksForLiveMode)
        {
            arguments["isTestMode"] = false;
        }

        var proposal = await _host.StageAsync(McpActionKind.ProviderHandoff, arguments);
        List<Guid> proposals = [proposal.Id];
        List<string> shown = [JsonSerializer.Serialize(proposal)];
        proposal.Preview!.Changes.Any(c => (c.Note ?? string.Empty).Contains("no real card is charged")).ShouldBe(category == "payment");

        var required = JsonSerializer.SerializeToElement(proposal.Preview.Metadata!["sensitiveFields"]).EnumerateArray()
            .Where(f => f.GetProperty("isRequired").GetBoolean())
            .Select(f => f.GetProperty("key").GetString()!)
            .ToList();
        if (required.Count > 0)
        {
            var refused = await _host.ApplyAsync(proposal);
            refused.Succeeded.ShouldBeFalse();
            shown.Add(JsonSerializer.Serialize(refused));
            (await RowsAsync(alias)).ShouldNotContain(r => r.StoreId == storeId && r.SettingsJson != null);
            proposal = await _host.StageAsync(McpActionKind.ProviderHandoff, arguments);
            proposals.Add(proposal.Id);
        }

        var result = await _host.ApplyAsync(proposal, required.ToDictionary(k => k, k => $"own-{k}"));
        result.Succeeded.ShouldBeTrue(result.ErrorMessage);
        shown.Add(JsonSerializer.Serialize(result));

        var rows = await RowsAsync(alias);
        var own = rows.Single(r => r.StoreId == storeId);
        var saved = protector.Unprotect(own.SettingsJson!)!;
        saved.ShouldNotContain(Mark, Case.Insensitive);
        using var savedSettings = JsonDocument.Parse(saved);
        fields.Where(f => f.IsRequired && string.IsNullOrWhiteSpace(f.DefaultValue)).Select(f => f.Key)
            .ShouldBeSubsetOf(savedSettings.RootElement.EnumerateObject().Select(p => p.Name));
        ((own as PaymentProviderSetting)?.IsTestMode).ShouldBe(category == "payment" ? true : null);
        protector.Unprotect(rows.Single(r => r.StoreId == null).SettingsJson!).ShouldBe(global);

        var stored = await _host.QueryAsync(db => db.McpActionProposals.AsNoTracking().Where(p => proposals.Contains(p.Id)).ToListAsync());
        stored.Count.ShouldBe(proposals.Count);
        shown.Add(JsonSerializer.Serialize(stored));
        var audit = await _host.QueryAsync(db => db.AuditTrailEntries.AsNoTracking().Where(a => !auditBefore.Contains(a.Id)).ToListAsync());
        audit.ShouldNotBeEmpty();
        shown.Add(JsonSerializer.Serialize(audit));
        shown.ShouldAllBe(text => !text.Contains(Mark, StringComparison.OrdinalIgnoreCase));
    }

    private static ProviderConfiguration CreateRow(string category) => category switch
    {
        "payment" => new PaymentProviderSetting { IsTestMode = false, IsVaultingEnabled = true },
        "shipping" => new ShippingProviderConfiguration(),
        "fulfilment" => new FulfilmentProviderConfiguration(),
        "tax" => new TaxProviderSetting(),
        "exchange-rate" => new ExchangeRateProviderSetting(),
        _ => new AddressLookupProviderSetting()
    };

    private Task<List<ProviderConfiguration>> RowsAsync(string alias) =>
        _host.QueryAsync(db => db.ProviderConfigurations.AsNoTracking().Where(p => p.ProviderKey == alias).ToListAsync());

    private Task<int> DeleteRowsAsync() =>
        _host.QueryAsync(db => db.ProviderConfigurations.Where(p => Aliases.Contains(p.ProviderKey)).ExecuteDeleteAsync());
}
