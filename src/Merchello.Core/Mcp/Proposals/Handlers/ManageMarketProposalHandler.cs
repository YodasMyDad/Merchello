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

        if (payload == null)
        {
            result.AddErrorMessage("Market arguments are required.");
            return result;
        }

        if (payload.Id.HasValue && payload.Id.Value == Guid.Empty)
        {
            result.AddErrorMessage("id must be a valid non-empty market UUID.");
            return result;
        }

        var hasCurrencyProp = HasJsonProperty(arguments, "currencyCode", out var currencyEl);
        var hasDefaultCultureProp = HasJsonProperty(arguments, "defaultCulture", out _);
        var hasPricesIncludeTaxProp = HasJsonProperty(arguments, "pricesIncludeTax", out _);
        var hasShippingPricesIncludeTaxProp = HasJsonProperty(arguments, "shippingPricesIncludeTax", out _);
        var hasCountryCodesProp = HasJsonProperty(arguments, "countryCodes", out var countryCodesEl);

        List<string>? normalizedRequestedCountries = null;
        if (hasCountryCodesProp && countryCodesEl.ValueKind != JsonValueKind.Null)
        {
            var rawCodes = payload.CountryCodes ?? [];
            normalizedRequestedCountries = [];
            foreach (var rawCode in rawCodes)
            {
                if (!TryNormalizeIsoCountryCode(rawCode, out var normalizedCountry))
                {
                    result.AddErrorMessage($"Invalid country code '{rawCode}'. Country codes must be 2-letter ISO 3166-1 alpha-2 codes (e.g. US, GB, DE).");
                    return result;
                }

                normalizedRequestedCountries.Add(normalizedCountry);
            }

            normalizedRequestedCountries = normalizedRequestedCountries
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(c => c, StringComparer.Ordinal)
                .ToList();
        }

        string resolvedName;
        string resolvedCurrencyCode;
        string? resolvedDefaultCulture;
        bool? resolvedPricesIncludeTax;
        bool? resolvedShippingPricesIncludeTax;
        decimal resolvedPercentageAdjustment;
        MarketRoundingRule resolvedRoundingRule;
        bool resolvedIsDefault;
        bool resolvedIsActive;
        int resolvedSortOrder;
        List<string> resolvedCountryCodes;

        var targetIds = new List<string>();
        var changes = new List<McpProposalChangeItem>();
        Market? existing = null;

        if (payload.Id.HasValue)
        {
            existing = await marketService.GetMarketByIdAsync(payload.Id.Value, ct);
            if (existing == null)
            {
                result.AddErrorMessage($"Market '{payload.Id}' was not found.");
                return result;
            }

            resolvedName = string.IsNullOrWhiteSpace(payload.Name)
                ? existing.Name
                : payload.Name.Trim();

            if (hasCurrencyProp && currencyEl.ValueKind != JsonValueKind.Null)
            {
                if (!TryNormalizeIsoCurrencyCode(payload.CurrencyCode, out var normalizedCurrency))
                {
                    result.AddErrorMessage("A valid 3-letter ISO currencyCode is required (e.g. USD, EUR, GBP).");
                    return result;
                }
                resolvedCurrencyCode = normalizedCurrency;
            }
            else
            {
                resolvedCurrencyCode = existing.CurrencyCode;
            }

            resolvedDefaultCulture = hasDefaultCultureProp
                ? (string.IsNullOrWhiteSpace(payload.DefaultCulture) ? null : payload.DefaultCulture.Trim())
                : existing.DefaultCulture;
            resolvedPricesIncludeTax = hasPricesIncludeTaxProp ? payload.PricesIncludeTax : existing.PricesIncludeTax;
            resolvedShippingPricesIncludeTax = hasShippingPricesIncludeTaxProp ? payload.ShippingPricesIncludeTax : existing.ShippingPricesIncludeTax;
            resolvedPercentageAdjustment = payload.PercentageAdjustment ?? existing.PercentageAdjustment;
            resolvedRoundingRule = payload.RoundingRule ?? existing.RoundingRule;
            resolvedIsDefault = payload.IsDefault ?? existing.IsDefault;
            resolvedIsActive = payload.IsActive ?? existing.IsActive;
            resolvedSortOrder = payload.SortOrder ?? existing.SortOrder;
            resolvedCountryCodes = normalizedRequestedCountries
                ?? (existing.Countries ?? [])
                    .Select(c => c.CountryCode.Trim().ToUpperInvariant())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(c => c, StringComparer.Ordinal)
                    .ToList();

            targetIds.Add($"market:{existing.Id:D}");

            void AddUpdateDiff(string field, string? oldVal, string? newVal)
            {
                if (string.Equals(oldVal, newVal, StringComparison.Ordinal))
                {
                    return;
                }

                changes.Add(new McpProposalChangeItem
                {
                    Entity = "Market",
                    Field = field,
                    Operation = "update",
                    OldValue = oldVal,
                    NewValue = newVal
                });
            }

            var existingCountries = string.Join(",", (existing.Countries ?? [])
                .Select(c => c.CountryCode.Trim().ToUpperInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(c => c, StringComparer.Ordinal));
            var newCountries = string.Join(",", resolvedCountryCodes);

            AddUpdateDiff("Name", existing.Name, resolvedName);
            AddUpdateDiff("CurrencyCode", existing.CurrencyCode, resolvedCurrencyCode);
            AddUpdateDiff("DefaultCulture", existing.DefaultCulture ?? "(none)", resolvedDefaultCulture ?? "(none)");
            AddUpdateDiff("PricesIncludeTax", FormatNullableBool(existing.PricesIncludeTax), FormatNullableBool(resolvedPricesIncludeTax));
            AddUpdateDiff("ShippingPricesIncludeTax", FormatNullableBool(existing.ShippingPricesIncludeTax), FormatNullableBool(resolvedShippingPricesIncludeTax));
            AddUpdateDiff("PercentageAdjustment", $"{existing.PercentageAdjustment}%", $"{resolvedPercentageAdjustment}%");
            AddUpdateDiff("RoundingRule", existing.RoundingRule.ToString(), resolvedRoundingRule.ToString());
            AddUpdateDiff("IsDefault", existing.IsDefault.ToString(), resolvedIsDefault.ToString());
            AddUpdateDiff("IsActive", existing.IsActive.ToString(), resolvedIsActive.ToString());
            AddUpdateDiff("SortOrder", existing.SortOrder.ToString(), resolvedSortOrder.ToString());
            AddUpdateDiff("CountryCodes", $"[{existingCountries}]", $"[{newCountries}]");

            if (changes.Count == 0)
            {
                result.AddErrorMessage("No market changes were detected compared to the current saved values.");
                return result;
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(payload.Name))
            {
                result.AddErrorMessage("name is required.");
                return result;
            }

            if (!TryNormalizeIsoCurrencyCode(payload.CurrencyCode, out var normalizedCurrency))
            {
                result.AddErrorMessage("A valid 3-letter ISO currencyCode is required (e.g. USD, EUR, GBP).");
                return result;
            }

            resolvedName = payload.Name.Trim();
            resolvedCurrencyCode = normalizedCurrency;
            resolvedDefaultCulture = string.IsNullOrWhiteSpace(payload.DefaultCulture) ? null : payload.DefaultCulture.Trim();
            resolvedPricesIncludeTax = payload.PricesIncludeTax;
            resolvedShippingPricesIncludeTax = payload.ShippingPricesIncludeTax;
            resolvedPercentageAdjustment = payload.PercentageAdjustment ?? 0m;
            resolvedRoundingRule = payload.RoundingRule ?? MarketRoundingRule.None;
            resolvedIsDefault = payload.IsDefault ?? false;
            resolvedIsActive = payload.IsActive ?? true;
            resolvedSortOrder = payload.SortOrder ?? 0;
            resolvedCountryCodes = normalizedRequestedCountries ?? [];

            changes.Add(new McpProposalChangeItem
            {
                Entity = "Market",
                Field = resolvedName,
                Operation = "create",
                NewValue = $"{resolvedName} ({resolvedCurrencyCode}, Countries=[{string.Join(",", resolvedCountryCodes)}], Culture={resolvedDefaultCulture ?? "(inherit)"}, PricesIncTax={FormatNullableBool(resolvedPricesIncludeTax)}, ShipIncTax={FormatNullableBool(resolvedShippingPricesIncludeTax)}, Adj={resolvedPercentageAdjustment}%, Rounding={resolvedRoundingRule}, Default={resolvedIsDefault}, Active={resolvedIsActive}, SortOrder={resolvedSortOrder})"
            });
        }

        var mergedPayload = new MarketPayload
        {
            Id = payload.Id,
            Name = resolvedName,
            Alias = payload.Alias?.Trim(),
            CurrencyCode = resolvedCurrencyCode,
            DefaultCulture = resolvedDefaultCulture,
            PricesIncludeTax = resolvedPricesIncludeTax,
            ShippingPricesIncludeTax = resolvedShippingPricesIncludeTax,
            PercentageAdjustment = resolvedPercentageAdjustment,
            RoundingRule = resolvedRoundingRule,
            IsDefault = resolvedIsDefault,
            IsActive = resolvedIsActive,
            SortOrder = resolvedSortOrder,
            CountryCodes = resolvedCountryCodes
        };

        var payloadJson = JsonSerializer.Serialize(mergedPayload, JsonOptions);
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var snapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct);

        result.ResultObject = new McpStagedProposalData
        {
            ActionKind = ActionKind,
            Mode = Mode,
            Title = existing != null ? $"Update Market: {resolvedName}" : $"Create Market: {resolvedName}",
            Summary = $"{(existing != null ? "Update" : "Create")} market '{resolvedName}' ({resolvedCurrencyCode}, {resolvedCountryCodes.Count} country code(s)).",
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

        var countryCodes = (payload.CountryCodes ?? []).Where(c => !string.IsNullOrWhiteSpace(c)).ToList();

        CrudResult<Market> op;
        if (payload.Id.HasValue)
        {
            op = await marketService.UpdateMarketAsync(payload.Id.Value, new UpdateMarketDto
            {
                Name = payload.Name ?? string.Empty,
                CurrencyCode = payload.CurrencyCode ?? string.Empty,
                DefaultCulture = payload.DefaultCulture,
                PricesIncludeTax = payload.PricesIncludeTax,
                ShippingPricesIncludeTax = payload.ShippingPricesIncludeTax,
                PercentageAdjustment = payload.PercentageAdjustment ?? 0m,
                RoundingRule = payload.RoundingRule ?? MarketRoundingRule.None,
                IsDefault = payload.IsDefault ?? false,
                IsActive = payload.IsActive ?? true,
                SortOrder = payload.SortOrder ?? 0,
                CountryCodes = countryCodes
            }, ct);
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
                CountryCodes = countryCodes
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

    private static bool HasJsonProperty(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in element.EnumerateObject())
            {
                if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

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

    private static string FormatNullableBool(bool? value) =>
        value.HasValue ? value.Value.ToString() : "(inherit)";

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
