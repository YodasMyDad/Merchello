using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Authorization;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class ManageMarketProposalHandler(IMarketService marketService) : IMcpProposalHandler
{
    public McpActionKind ActionKind => McpActionKind.ManageMarket;

    public McpProposalMode Mode => McpProposalMode.DirectExecute;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Write, MerchelloPermissions.Catalog.Write];

    public bool RequiresTypedConfirm => false;

    public string? BuildConfirmationPhrase(McpProposalPreview preview) => null;

    public async Task<CrudResult<McpStagedProposalData>> StageAsync(
        McpProposalStageContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (!McpProposalArguments<MarketPayload>.TryRead(arguments, out var args, out var error))
        {
            return McpProposalResult.Rejected(error);
        }

        var payload = args.Value;
        if (payload.Id == Guid.Empty)
        {
            return McpProposalResult.Rejected("id must be a valid non-empty market UUID.");
        }

        Market? existing = null;
        if (payload.Id.HasValue)
        {
            existing = await marketService.GetMarketByIdAsync(payload.Id.Value, ct);
            if (existing == null)
            {
                return McpProposalResult.Rejected($"Market '{payload.Id}' was not found.");
            }

            var cannotBeCleared = args.FirstNull(
                "name", "currencyCode", "percentageAdjustment", "roundingRule", "isDefault", "isActive", "sortOrder");
            if (cannotBeCleared != null)
            {
                return McpProposalResult.Rejected($"{cannotBeCleared} cannot be cleared. Leave it out to keep its value.");
            }

            if (args.Has("alias") && payload.Alias != existing.Alias)
            {
                return McpProposalResult.Rejected("The alias of an existing market cannot be changed.");
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(payload.Name))
            {
                return McpProposalResult.Rejected("name is required.");
            }

            payload.PercentageAdjustment ??= 0m;
            payload.RoundingRule ??= MarketRoundingRule.None;
            payload.IsDefault ??= false;
            payload.IsActive ??= true;
            payload.SortOrder ??= 0;
        }

        if (existing == null || args.Has("currencyCode"))
        {
            if (!TryNormalizeIsoCurrencyCode(payload.CurrencyCode, out var currencyCode))
            {
                return McpProposalResult.Rejected("A valid 3-letter ISO currencyCode is required (e.g. USD, EUR, GBP).");
            }

            payload.CurrencyCode = currencyCode;
        }

        if (payload.CountryCodes != null)
        {
            var countryCodes = new List<string>();
            foreach (var rawCode in payload.CountryCodes)
            {
                if (!TryNormalizeIsoCountryCode(rawCode, out var countryCode))
                {
                    return McpProposalResult.Rejected($"Invalid country code {McpProposalText.Quote(rawCode)}. Country codes must be 2-letter ISO 3166-1 alpha-2 codes (e.g. US, GB, DE).");
                }

                countryCodes.Add(countryCode);
            }

            payload.CountryCodes = SortCountryCodes(countryCodes);
        }

        var name = existing?.Name ?? payload.Name;
        IReadOnlyList<string> targetIds = existing != null ? [$"market:{existing.Id:D}"] : [];
        var payloadJson = McpProposalJson.Serialize(existing != null ? args.ToChangePayload() : args.ToCreatePayload());
        using var payloadDoc = JsonDocument.Parse(payloadJson);

        return new CrudResult<McpStagedProposalData>
        {
            ResultObject = new McpStagedProposalData
            {
                ActionKind = ActionKind,
                Mode = Mode,
                Title = existing != null ? $"Update Market: {McpProposalText.Quote(name)}" : $"Create Market: {McpProposalText.Quote(name)}",
                Summary = $"{(existing != null ? "Update" : "Create")} market {McpProposalText.Quote(name)}.",
                PayloadJson = payloadJson,
                Preview = new McpProposalPreview { Skipped = args.Ignored, AffectedCount = 1 },
                TargetIds = targetIds,
                SnapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct),
                RequiresTypedConfirm = false,
                RequiredPermissions = RequiredPermissions
            }
        };
    }

    public async Task<McpProposalState?> ReadCurrentStateAsync(JsonElement payload, CancellationToken ct = default)
    {
        var change = payload.Deserialize<MarketPayload>(McpProposalJson.Options)!;
        Market? existing = null;
        if (change.Id.HasValue)
        {
            existing = await marketService.GetMarketByIdAsync(change.Id.Value, ct);
            if (existing == null)
            {
                return null;
            }
        }

        var effects = new List<McpProposalChangeItem>();
        if (change.IsDefault == true && existing?.IsDefault != true)
        {
            var markets = await marketService.GetMarketsAsync(includeInactive: true, ct);
            effects.AddRange(markets
                .Where(m => m.IsDefault && m.Id != change.Id && (existing == null || m.StoreId == existing.StoreId))
                .OrderBy(m => m.Id)
                .Select(m => new McpProposalChangeItem
                {
                    Entity = $"Market: {m.Name}",
                    Field = "IsDefault",
                    OldValue = "true",
                    NewValue = "false",
                    Note = "Only one market can be the default."
                }));
        }

        return existing == null
            ? McpProposalState.ForNew($"Market: {change.Name}", effects)
            : McpProposalState.ForExisting($"Market: {existing.Name}", McpProposalJson.ToObject(ToPayload(existing)), effects);
    }

    public async Task<string> ComputeSnapshotHashAsync(
        JsonElement payload,
        IReadOnlyList<string> targetIds,
        CancellationToken ct = default)
    {
        if (payload.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String && Guid.TryParse(idEl.GetString(), out var id))
        {
            var existing = await marketService.GetMarketByIdAsync(id, ct);
            object snap = existing == null
                ? new { missing = true, id }
                : new
                {
                    missing = false,
                    existing.Id,
                    existing.Name,
                    existing.CurrencyCode,
                    existing.DefaultCulture,
                    existing.PricesIncludeTax,
                    existing.ShippingPricesIncludeTax,
                    existing.PercentageAdjustment,
                    existing.RoundingRule,
                    existing.IsDefault,
                    existing.IsActive,
                    existing.SortOrder,
                    countries = (existing.Countries ?? []).Select(c => c.CountryCode).OrderBy(c => c, StringComparer.Ordinal).ToList(),
                    existing.DateUpdatedUtc
                };
            return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(snap));
        }

        var all = await marketService.GetMarketsAsync(includeInactive: true, ct);
        return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(
            all.OrderBy(m => m.Id).Select(m => new { m.Id, m.Alias, m.Name }).ToList()));
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var change = JsonNode.Parse(proposal.PayloadJson ?? "{}")!.AsObject();
        var payload = McpProposalJson.Read<MarketPayload>(change);

        CrudResult<Market> op;
        if (payload.Id.HasValue)
        {
            var existing = await marketService.GetMarketByIdAsync(payload.Id.Value, ct);
            if (existing == null)
            {
                return McpProposalResult.NotApplied($"Market '{payload.Id}' was not found.");
            }

            // The service replaces the whole market, so everything the payload does not name goes back unchanged.
            var update = McpProposalJson.Overlay(
                new UpdateMarketDto
                {
                    Name = existing.Name,
                    CurrencyCode = existing.CurrencyCode,
                    DefaultCulture = existing.DefaultCulture,
                    PricesIncludeTax = existing.PricesIncludeTax,
                    ShippingPricesIncludeTax = existing.ShippingPricesIncludeTax,
                    PercentageAdjustment = existing.PercentageAdjustment,
                    RoundingRule = existing.RoundingRule,
                    IsDefault = existing.IsDefault,
                    IsActive = existing.IsActive,
                    SortOrder = existing.SortOrder,
                    CountryCodes = existing.Countries.Select(c => c.CountryCode).ToList()
                },
                change);
            update.CountryCodes ??= [];
            op = await marketService.UpdateMarketAsync(payload.Id.Value, update, ct);
        }
        else
        {
            op = await marketService.CreateMarketAsync(new CreateMarketDto
            {
                Name = payload.Name ?? string.Empty,
                Alias = payload.Alias,
                CurrencyCode = payload.CurrencyCode ?? string.Empty,
                DefaultCulture = payload.DefaultCulture,
                PricesIncludeTax = payload.PricesIncludeTax,
                ShippingPricesIncludeTax = payload.ShippingPricesIncludeTax,
                PercentageAdjustment = payload.PercentageAdjustment ?? 0m,
                RoundingRule = payload.RoundingRule ?? MarketRoundingRule.None,
                IsDefault = payload.IsDefault ?? false,
                IsActive = payload.IsActive ?? true,
                SortOrder = payload.SortOrder ?? 0,
                CountryCodes = payload.CountryCodes ?? []
            }, ct);
        }

        return op.Success && op.ResultObject != null
            ? McpProposalResult.Applied(new
            {
                id = op.ResultObject.Id,
                name = op.ResultObject.Name,
                alias = op.ResultObject.Alias,
                currencyCode = op.ResultObject.CurrencyCode
            })
            : McpProposalResult.NotApplied(op, "Market operation failed.");
    }

    private static MarketPayload ToPayload(Market market) => new()
    {
        Id = market.Id,
        Name = market.Name,
        Alias = market.Alias,
        CurrencyCode = market.CurrencyCode,
        DefaultCulture = market.DefaultCulture,
        PricesIncludeTax = market.PricesIncludeTax,
        ShippingPricesIncludeTax = market.ShippingPricesIncludeTax,
        PercentageAdjustment = market.PercentageAdjustment,
        RoundingRule = market.RoundingRule,
        IsDefault = market.IsDefault,
        IsActive = market.IsActive,
        SortOrder = market.SortOrder,
        CountryCodes = SortCountryCodes(market.Countries.Select(c => c.CountryCode))
    };

    private static List<string> SortCountryCodes(IEnumerable<string> countryCodes) =>
        countryCodes
            .Select(c => c.Trim().ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

    private static bool TryNormalizeIsoCurrencyCode(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length != 3 || !trimmed.All(char.IsAsciiLetter))
        {
            return false;
        }

        normalized = trimmed.ToUpperInvariant();
        return true;
    }

    private static bool TryNormalizeIsoCountryCode(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length != 2 || !char.IsAsciiLetter(trimmed[0]) || !char.IsAsciiLetter(trimmed[1]))
        {
            return false;
        }

        normalized = trimmed.ToUpperInvariant();
        return true;
    }

    private sealed class MarketPayload
    {
        public Guid? Id { get; set; }
        public string? Name { get; set; }
        public string? Alias { get; set; }
        public string? CurrencyCode { get; set; }
        public string? DefaultCulture { get; set; }
        public bool? PricesIncludeTax { get; set; }
        public bool? ShippingPricesIncludeTax { get; set; }
        public decimal? PercentageAdjustment { get; set; }
        public MarketRoundingRule? RoundingRule { get; set; }
        public bool? IsDefault { get; set; }
        public bool? IsActive { get; set; }
        public int? SortOrder { get; set; }
        public List<string>? CountryCodes { get; set; }
    }
}
