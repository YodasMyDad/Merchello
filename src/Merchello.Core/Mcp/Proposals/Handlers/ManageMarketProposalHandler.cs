using System.Text.Json;
using System.Text.Json.Serialization;
using Merchello.Core.Authorization;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class ManageMarketProposalHandler(IMarketService marketService) : IMcpProposalHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public McpActionKind ActionKind => McpActionKind.ManageMarket;

    public McpProposalMode Mode => McpProposalMode.DirectExecute;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Write];

    public bool RequiresTypedConfirm => false;

    public string? BuildConfirmationPhrase(McpProposalPreview preview) => null;

    public async Task<CrudResult<McpStagedProposalData>> StageAsync(
        McpProposalStageContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var result = new CrudResult<McpStagedProposalData>();
        MarketPayload? payload;
        try
        {
            payload = arguments.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<MarketPayload>(arguments.GetRawText(), JsonOptions)
                : null;
        }
        catch (JsonException ex)
        {
            result.AddErrorMessage($"Invalid market arguments: {ex.Message}");
            return result;
        }

        if (payload == null || string.IsNullOrWhiteSpace(payload.Name))
        {
            result.AddErrorMessage("name is required.");
            return result;
        }

        if (string.IsNullOrWhiteSpace(payload.CurrencyCode) || payload.CurrencyCode.Trim().Length != 3)
        {
            result.AddErrorMessage("A valid 3-letter ISO currencyCode is required (e.g. USD, EUR, GBP).");
            return result;
        }

        payload.Name = payload.Name.Trim();
        payload.CurrencyCode = payload.CurrencyCode.Trim().ToUpperInvariant();
        payload.CountryCodes = (payload.CountryCodes ?? [])
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(c => c)
            .ToList();

        var targetIds = new List<string>();
        var changes = new List<McpProposalChangeItem>();

        if (payload.Id.HasValue)
        {
            var existing = await marketService.GetMarketByIdAsync(payload.Id.Value, ct);
            if (existing == null)
            {
                result.AddErrorMessage($"Market '{payload.Id}' was not found.");
                return result;
            }

            targetIds.Add($"market:{existing.Id:D}");
            var existingCountries = string.Join(",", (existing.Countries ?? []).Select(c => c.CountryCode).OrderBy(c => c));
            changes.Add(new McpProposalChangeItem
            {
                Entity = "Market",
                Field = payload.Name,
                Operation = "update",
                OldValue = $"{existing.Name} ({existing.CurrencyCode}, Countries=[{existingCountries}], Adj={existing.PercentageAdjustment}%, Rounding={existing.RoundingRule})",
                NewValue = $"{payload.Name} ({payload.CurrencyCode}, Countries=[{string.Join(",", payload.CountryCodes)}], Adj={payload.PercentageAdjustment}%, Rounding={payload.RoundingRule})"
            });
        }
        else
        {
            changes.Add(new McpProposalChangeItem
            {
                Entity = "Market",
                Field = payload.Name,
                Operation = "create",
                NewValue = $"{payload.Name} ({payload.CurrencyCode}, Countries=[{string.Join(",", payload.CountryCodes)}], Adj={payload.PercentageAdjustment}%, Rounding={payload.RoundingRule})"
            });
        }

        var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var snapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct);

        result.ResultObject = new McpStagedProposalData
        {
            ActionKind = ActionKind,
            Mode = Mode,
            Title = payload.Id.HasValue ? $"Update Market: {payload.Name}" : $"Create Market: {payload.Name}",
            Summary = $"{(payload.Id.HasValue ? "Update" : "Create")} market '{payload.Name}' ({payload.CurrencyCode}, {payload.CountryCodes.Count} country code(s)).",
            PayloadJson = payloadJson,
            Preview = new McpProposalPreview { Changes = changes, AffectedCount = 1 },
            TargetIds = targetIds,
            SnapshotHash = snapshotHash,
            RequiresTypedConfirm = false,
            RequiredPermissions = RequiredPermissions
        };

        return result;
    }

    public async Task<string> ComputeSnapshotHashAsync(
        JsonElement payload,
        IReadOnlyList<string> targetIds,
        CancellationToken ct = default)
    {
        if (payload.TryGetProperty("id", out var idEl) && Guid.TryParse(idEl.GetString(), out var id))
        {
            var existing = await marketService.GetMarketByIdAsync(id, ct);
            object snap = existing == null
                ? new { missing = true, id }
                : new { missing = false, existing.Id, existing.Name, existing.CurrencyCode, existing.DateUpdatedUtc };
            return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(snap, JsonOptions));
        }

        var all = await marketService.GetMarketsAsync(includeInactive: true, ct);
        return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(
            all.OrderBy(m => m.Id).Select(m => new { m.Id, m.Alias, m.Name }).ToList(),
            JsonOptions));
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var result = new CrudResult<object>();
        var payload = JsonSerializer.Deserialize<MarketPayload>(proposal.PayloadJson ?? "{}", JsonOptions);
        if (payload == null)
        {
            result.AddErrorMessage("Invalid market payload.");
            return result;
        }

        CrudResult<Market> op;
        if (payload.Id.HasValue)
        {
            op = await marketService.UpdateMarketAsync(payload.Id.Value, new UpdateMarketDto
            {
                Name = payload.Name,
                CurrencyCode = payload.CurrencyCode,
                DefaultCulture = payload.DefaultCulture,
                PricesIncludeTax = payload.PricesIncludeTax,
                ShippingPricesIncludeTax = payload.ShippingPricesIncludeTax,
                PercentageAdjustment = payload.PercentageAdjustment,
                RoundingRule = payload.RoundingRule,
                IsDefault = payload.IsDefault,
                IsActive = payload.IsActive,
                SortOrder = payload.SortOrder,
                CountryCodes = payload.CountryCodes
            }, ct);
        }
        else
        {
            op = await marketService.CreateMarketAsync(new CreateMarketDto
            {
                Name = payload.Name,
                Alias = payload.Alias,
                CurrencyCode = payload.CurrencyCode,
                DefaultCulture = payload.DefaultCulture,
                PricesIncludeTax = payload.PricesIncludeTax,
                ShippingPricesIncludeTax = payload.ShippingPricesIncludeTax,
                PercentageAdjustment = payload.PercentageAdjustment,
                RoundingRule = payload.RoundingRule,
                IsDefault = payload.IsDefault,
                IsActive = payload.IsActive,
                SortOrder = payload.SortOrder,
                CountryCodes = payload.CountryCodes
            }, ct);
        }

        if (!op.Success || op.ResultObject == null)
        {
            foreach (var msg in op.Messages) result.Messages.Add(msg);
            if (result.Success) result.AddErrorMessage("Market operation failed.");
            return result;
        }

        result.ResultObject = new
        {
            id = op.ResultObject.Id,
            name = op.ResultObject.Name,
            alias = op.ResultObject.Alias,
            currencyCode = op.ResultObject.CurrencyCode
        };
        return result;
    }

    private sealed class MarketPayload
    {
        public Guid? Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? Alias { get; set; }
        public string CurrencyCode { get; set; } = "USD";
        public string? DefaultCulture { get; set; }
        public bool? PricesIncludeTax { get; set; }
        public bool? ShippingPricesIncludeTax { get; set; }
        public decimal PercentageAdjustment { get; set; }
        public MarketRoundingRule RoundingRule { get; set; } = MarketRoundingRule.None;
        public bool IsDefault { get; set; }
        public bool IsActive { get; set; } = true;
        public int SortOrder { get; set; }
        public List<string> CountryCodes { get; set; } = [];
    }
}
