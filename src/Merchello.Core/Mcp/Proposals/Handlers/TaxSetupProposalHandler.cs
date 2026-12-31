using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Tax.Providers.Interfaces;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class TaxSetupProposalHandler(
    ITaxService taxService,
    ITaxProviderManager taxProviderManager,
    IMerchelloPermissionEvaluator? permissionEvaluator = null) : IMcpProposalHandler
{
    private const string ManualProvider = "manual";
    private const string ShippingTaxableKey = "isShippingTaxable";
    private const string ShippingTaxGroupKey = "shippingTaxGroupId";

    private const string SaveFailed = "Tax setup operation failed.";

    public McpActionKind ActionKind => McpActionKind.TaxSetup;

    public McpProposalMode Mode => McpProposalMode.DirectExecute;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Write];

    public bool RequiresTypedConfirm => true;

    public bool RequiresGlobalResourceAuthorization(JsonElement payload, IStoreContext? storeContext)
    {
        if (ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext) == null)
        {
            return true;
        }

        // TaxGroups, TaxGroupRates, and ShippingTaxOverrides are global cross-store entities.
        return HasNonEmptyArrayProperty(payload, "taxGroups") ||
               HasNonEmptyArrayProperty(payload, "shippingTaxOverrides");
    }

    public string? BuildConfirmationPhrase(McpProposalPreview preview) => "APPLY TAX";

    private static bool HasNonEmptyArrayProperty(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var prop in element.EnumerateObject())
        {
            if (prop.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase))
            {
                return prop.Value.ValueKind == JsonValueKind.Array && prop.Value.GetArrayLength() > 0;
            }
        }

        return false;
    }

    public async Task<CrudResult<McpStagedProposalData>> StageAsync(
        McpProposalStageContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (!McpProposalArguments<TaxSetupPayload>.TryRead(arguments, out var args, out var error))
        {
            return McpProposalResult.Rejected(error);
        }

        var payload = args.Value;
        var groups = payload.TaxGroups ?? [];
        var overrides = payload.ShippingTaxOverrides ?? [];
        var manual = payload.ManualProviderSettings;
        if (groups.Count == 0 && overrides.Count == 0 && manual == null)
        {
            return McpProposalResult.Rejected("Provide at least one taxGroup, shippingTaxOverride, or manualProviderSettings entry.");
        }

        var existingGroups = await taxService.GetTaxGroups(ct);
        var targetIds = new List<string>();
        foreach (var group in groups)
        {
            var groupError = NormalizeGroup(group, existingGroups);
            if (groupError != null)
            {
                return McpProposalResult.Rejected(groupError);
            }

            if (group.Id.HasValue)
            {
                targetIds.Add($"taxGroup:{group.Id:D}");
            }
        }

        if (groups.Where(g => g.Id.HasValue).GroupBy(g => g.Id).Any(g => g.Count() > 1) ||
            groups.Where(g => g.Name != null).GroupBy(g => g.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
        {
            return McpProposalResult.Rejected("taxGroups lists a tax group more than once.");
        }

        var existingOverrides = await taxService.GetAllShippingTaxOverridesAsync(ct);
        for (var i = 0; i < overrides.Count; i++)
        {
            var item = overrides[i];
            if (!TryNormalizeDestination(item.CountryCode, item.RegionCode, out var countryCode, out var regionCode))
            {
                return McpProposalResult.Rejected($"Invalid 2-letter ISO countryCode {McpProposalText.Quote(item.CountryCode)} in shippingTaxOverrides.");
            }

            item.CountryCode = countryCode;
            item.RegionCode = regionCode;
            var groupError = ResolveGroup(item, groups, existingGroups);
            if (groupError != null)
            {
                return McpProposalResult.Rejected(groupError);
            }

            if (FindOverride(existingOverrides, item) is { } existing)
            {
                targetIds.Add($"shippingTaxOverride:{existing.Id:D}");
            }
        }

        if (overrides.GroupBy(o => (o.CountryCode, o.RegionCode)).Any(g => g.Count() > 1))
        {
            return McpProposalResult.Rejected("shippingTaxOverrides lists a destination more than once.");
        }

        if (manual != null)
        {
            var groupError = ResolveGroup(manual, groups, existingGroups);
            if (groupError != null)
            {
                return McpProposalResult.Rejected(groupError);
            }
        }

        var change = args.ToChangePayload("taxGroups", "shippingTaxOverrides");
        args.CompleteNewRecords(change, "taxGroups");
        for (var i = 0; i < groups.Count; i++)
        {
            // The group may have been found by its name
            var item = change["taxGroups"]![i]!.AsObject();
            if (groups[i].Id.HasValue)
            {
                if (new[] { "name", "taxPercentage" }.FirstOrDefault(field => McpProposalJson.IsCleared(item, field)) is { } cleared)
                {
                    return McpProposalResult.Rejected($"taxGroups[{i}].{cleared} cannot be cleared. Leave it out to keep its value.");
                }

                item["id"] = groups[i].Id!.Value.ToString("D");
            }
        }

        for (var i = 0; i < overrides.Count; i++)
        {
            StoreGroupReference(change["shippingTaxOverrides"]![i]!.AsObject(), overrides[i]);
        }

        if (change["manualProviderSettings"] is JsonObject manualChange)
        {
            if (manual!.ActivateManualProvider == false || McpProposalJson.IsCleared(manualChange, "activateManualProvider"))
            {
                args.Ignored.Add("'manualProviderSettings.activateManualProvider' can only be true. Activate another provider in the Backoffice.");
                manualChange.Remove("activateManualProvider");
            }

            if (McpProposalJson.IsCleared(manualChange, ShippingTaxableKey))
            {
                return McpProposalResult.Rejected("manualProviderSettings.isShippingTaxable cannot be cleared. Leave it out to keep its value.");
            }

            StoreGroupReference(manualChange, manual);
        }

        var payloadJson = McpProposalJson.Serialize(change);
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var count = groups.Sum(g => 1 + (g.Rates?.Count ?? 0)) + overrides.Count + (manual != null ? 1 : 0);
        var preview = new McpProposalPreview { Skipped = args.Ignored, AffectedCount = Math.Max(1, count) };

        return new CrudResult<McpStagedProposalData>
        {
            ResultObject = new McpStagedProposalData
            {
                ActionKind = ActionKind,
                Mode = Mode,
                Title = $"Apply Tax Setup ({count} record{(count == 1 ? "" : "s")})",
                Summary = $"Configure {groups.Count} tax group(s), {overrides.Count} shipping tax override(s){(manual != null ? ", and manual tax provider settings" : string.Empty)}.",
                PayloadJson = payloadJson,
                Preview = preview,
                TargetIds = targetIds,
                SnapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct),
                RequiresTypedConfirm = RequiresTypedConfirm,
                ConfirmationPhrase = BuildConfirmationPhrase(preview),
                RequiredPermissions = manual != null
                    ? [MerchelloPermissions.Settings.Write, MerchelloPermissions.Providers.Manage]
                    : RequiredPermissions
            }
        };
    }

    public async Task<McpProposalState?> ReadCurrentStateAsync(JsonElement payload, CancellationToken ct = default)
    {
        var change = payload.Deserialize<TaxSetupPayload>(McpProposalJson.Options)!;
        var existingGroups = await taxService.GetTaxGroups(ct);
        var labels = new Dictionary<string, string> { [string.Empty] = "TaxSetup" };
        var notes = new Dictionary<string, string>();
        var effects = new List<McpProposalChangeItem>();

        var currentGroups = new JsonArray();
        var groups = change.TaxGroups ?? [];
        for (var i = 0; i < groups.Count; i++)
        {
            var group = existingGroups.FirstOrDefault(g => g.Id == groups[i].Id);
            if (groups[i].Id.HasValue && group == null)
            {
                return null;
            }

            var name = group?.Name ?? groups[i].Name;
            labels[$"taxGroups[{i}]"] = $"TaxGroup: {name}";
            var existingRates = group == null ? [] : await taxService.GetRatesForTaxGroup(group.Id, ct);
            var currentRates = new JsonArray();
            var rates = groups[i].Rates ?? [];
            for (var j = 0; j < rates.Count; j++)
            {
                labels[$"taxGroups[{i}].rates[{j}]"] = $"TaxGroupRate: {name} [{McpProposalText.Destination(rates[j].CountryCode, rates[j].RegionCode)}]";
                var rate = FindRate(existingRates, rates[j]);
                currentRates.Add(rate == null
                    ? null
                    : McpProposalJson.ToObject(new TaxGroupRateItem
                    {
                        CountryCode = rate.CountryCode.ToUpperInvariant(),
                        RegionCode = rate.RegionCode?.ToUpperInvariant(),
                        TaxPercentage = rate.TaxPercentage
                    }));
            }

            currentGroups.Add(group == null
                ? null
                : new JsonObject
                {
                    ["id"] = group.Id.ToString("D"),
                    ["name"] = group.Name,
                    ["taxPercentage"] = group.TaxPercentage,
                    ["rates"] = currentRates
                });
        }

        var currentOverrides = new JsonArray();
        var overrides = change.ShippingTaxOverrides ?? [];
        var existingOverrides = overrides.Count > 0 ? await taxService.GetAllShippingTaxOverridesAsync(ct) : [];
        for (var i = 0; i < overrides.Count; i++)
        {
            labels[$"shippingTaxOverrides[{i}]"] = $"ShippingTaxOverride: {McpProposalText.Destination(overrides[i].CountryCode, overrides[i].RegionCode)}";
            var existing = FindOverride(existingOverrides, overrides[i]);
            currentOverrides.Add(existing == null
                ? null
                : new JsonObject
                {
                    ["countryCode"] = existing.CountryCode.ToUpperInvariant(),
                    ["regionCode"] = existing.RegionCode?.ToUpperInvariant(),
                    [ShippingTaxGroupKey] = existing.ShippingTaxGroupId?.ToString("D"),
                    ["shippingTaxGroupName"] = existingGroups.FirstOrDefault(g => g.Id == existing.ShippingTaxGroupId)?.Name
                });
            if (!overrides[i].ShippingTaxGroupId.HasValue && overrides[i].ShippingTaxGroupName == null)
            {
                notes[$"shippingTaxOverrides[{i}].countryCode"] = "Shipping to this destination will never be taxed.";
                notes[$"shippingTaxOverrides[{i}].{ShippingTaxGroupKey}"] = "Shipping to this destination will never be taxed.";
            }
        }

        JsonObject? currentManual = null;
        if (change.ManualProviderSettings != null)
        {
            var providers = await taxProviderManager.GetProvidersAsync(ct);
            var manual = providers.FirstOrDefault(p => IsManual(p.Metadata.Alias));
            var groupId = manual?.Configuration?.GetValue(ShippingTaxGroupKey);
            labels["manualProviderSettings"] = $"TaxProvider: {manual?.Metadata.DisplayName ?? ManualProvider}";
            currentManual = new JsonObject
            {
                ["activateManualProvider"] = manual?.IsActive == true,
                [ShippingTaxableKey] = bool.TryParse(manual?.Configuration?.GetValue(ShippingTaxableKey), out var taxable) && taxable,
                [ShippingTaxGroupKey] = groupId,
                ["shippingTaxGroupName"] = Guid.TryParse(groupId, out var id) ? existingGroups.FirstOrDefault(g => g.Id == id)?.Name : null
            };
            if (change.ManualProviderSettings.ActivateManualProvider == true)
            {
                effects.AddRange(providers
                    .Where(p => p.IsActive && !IsManual(p.Metadata.Alias))
                    .Select(p => new McpProposalChangeItem
                    {
                        Entity = $"TaxProvider: {p.Metadata.DisplayName}",
                        Field = "IsActive",
                        OldValue = "true",
                        NewValue = "false",
                        Note = "Only one tax provider can be active."
                    }));
            }
        }

        return new McpProposalState
        {
            Current = new JsonObject
            {
                ["taxGroups"] = currentGroups,
                ["shippingTaxOverrides"] = currentOverrides,
                ["manualProviderSettings"] = currentManual
            },
            EntityLabels = labels,
            Notes = notes,
            Effects = effects
        };
    }

    public async Task<string> ComputeSnapshotHashAsync(
        JsonElement payload,
        IReadOnlyList<string> targetIds,
        CancellationToken ct = default)
    {
        var groups = await taxService.GetTaxGroups(ct);
        var overrides = await taxService.GetAllShippingTaxOverridesAsync(ct);
        var active = await taxProviderManager.GetActiveProviderAsync(ct);

        var groupSnapshots = new List<object>();
        foreach (var g in groups.OrderBy(x => x.Id))
        {
            var rates = await taxService.GetRatesForTaxGroup(g.Id, ct);
            groupSnapshots.Add(new
            {
                g.Id,
                g.Name,
                g.TaxPercentage,
                Rates = rates.OrderBy(r => r.Id).Select(r => new { r.Id, r.CountryCode, r.RegionCode, r.TaxPercentage }).ToList()
            });
        }

        var canonical = JsonSerializer.Serialize(new
        {
            Groups = groupSnapshots,
            Overrides = overrides.OrderBy(o => o.Id).Select(o => new { o.Id, o.CountryCode, o.RegionCode, o.ShippingTaxGroupId }).ToList(),
            ActiveAlias = active?.Metadata.Alias,
            IsShippingTaxable = active?.Configuration?.GetValue("isShippingTaxable"),
            ShippingTaxGroupId = active?.Configuration?.GetValue("shippingTaxGroupId")
        });

        return McpCryptoHelper.ComputeSha256Hex(canonical);
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var change = JsonNode.Parse(proposal.PayloadJson ?? "{}")!.AsObject();
        var payload = McpProposalJson.Read<TaxSetupPayload>(change);
        if (payload.ManualProviderSettings != null &&
            permissionEvaluator != null &&
            context.CurrentUser != null &&
            !permissionEvaluator.HasPermission(context.CurrentUser, MerchelloPermissions.Providers.Manage))
        {
            return McpProposalResult.NotApplied("Modifying tax provider activation or settings requires 'Merchello.Providers.Manage' permission.");
        }

        var existingGroups = await taxService.GetTaxGroups(ct);
        var groupsByName = existingGroups
            .Where(g => !string.IsNullOrWhiteSpace(g.Name))
            .GroupBy(g => g.Name!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);

        var progress = context.Progress;
        var createdGroups = new List<object>();
        var updatedGroups = new List<object>();
        var upsertedRates = 0;
        foreach (var group in payload.TaxGroups ?? [])
        {
            var existing = existingGroups.FirstOrDefault(g => g.Id == group.Id);
            if (group.Id.HasValue && existing == null)
            {
                return McpProposalResult.NotApplied($"Tax group '{group.Id}' was not found.");
            }

            var savedGroup = existing;
            void Saved(TaxGroup saved)
            {
                savedGroup = saved;
                groupsByName[saved.Name ?? string.Empty] = saved.Id;
                (existing == null ? createdGroups : updatedGroups)
                    .Add(new { id = saved.Id, name = saved.Name, taxPercentage = saved.TaxPercentage });
            }

            var groupName = group.Name ?? existing?.Name;
            if (existing == null)
            {
                progress.AddStep(
                    $"tax group {McpProposalText.Quote(groupName)}",
                    SaveFailed,
                    () => taxService.CreateTaxGroup(group.Name!, group.TaxPercentage ?? 0m, ct),
                    Saved);
            }
            else if (group.Name == null && group.TaxPercentage == null)
            {
                Saved(existing);
            }
            else
            {
                progress.AddStep(
                    $"tax group {McpProposalText.Quote(groupName)}",
                    SaveFailed,
                    () => taxService.UpdateTaxGroup(
                        existing.Id,
                        group.Name ?? existing.Name ?? string.Empty,
                        group.TaxPercentage ?? existing.TaxPercentage,
                        ct),
                    Saved);
            }

            var rates = group.Rates ?? [];
            var existingRates = rates.Count > 0 && existing != null ? await taxService.GetRatesForTaxGroup(existing.Id, ct) : [];
            foreach (var rate in rates)
            {
                var match = FindRate(existingRates, rate);
                progress.AddStep(
                    $"{McpProposalText.Destination(rate.CountryCode, rate.RegionCode)} rate of tax group {McpProposalText.Quote(groupName)}",
                    SaveFailed,
                    () => match != null
                        ? taxService.UpdateTaxGroupRate(match.Id, rate.TaxPercentage ?? 0m, ct)
                        : taxService.CreateTaxGroupRate(savedGroup!.Id, rate.CountryCode, rate.RegionCode, rate.TaxPercentage ?? 0m, ct),
                    _ => upsertedRates++);
            }
        }

        var overrides = payload.ShippingTaxOverrides ?? [];
        var existingOverrides = overrides.Count > 0 ? await taxService.GetAllShippingTaxOverridesAsync(ct) : [];
        for (var i = 0; i < overrides.Count; i++)
        {
            var item = overrides[i];
            var itemChange = change["shippingTaxOverrides"]![i]!.AsObject();
            var existing = FindOverride(existingOverrides, item);
            if (existing != null && !itemChange.ContainsKey(ShippingTaxGroupKey) && item.ShippingTaxGroupName == null)
            {
                continue;
            }

            Guid? GroupId() => item.ShippingTaxGroupName != null ? groupsByName[item.ShippingTaxGroupName] : item.ShippingTaxGroupId;
            progress.AddStep(
                $"shipping tax override for {McpProposalText.Destination(item.CountryCode, item.RegionCode)}",
                SaveFailed,
                () => existing != null
                    ? taxService.UpdateShippingTaxOverrideAsync(
                        existing.Id,
                        new UpdateShippingTaxOverrideDto { ShippingTaxGroupId = GroupId() },
                        ct)
                    : taxService.CreateShippingTaxOverrideAsync(
                        new CreateShippingTaxOverrideDto
                        {
                            CountryCode = item.CountryCode,
                            RegionCode = item.RegionCode,
                            ShippingTaxGroupId = GroupId()
                        },
                        ct));
        }

        if (payload.ManualProviderSettings is { } manual)
        {
            await AddManualProviderStepsAsync(progress, manual, change["manualProviderSettings"]!.AsObject(), groupsByName, ct);
        }

        return await progress.RunStepsAsync() ?? McpProposalResult.Applied(new
        {
            applied = true,
            createdGroups,
            updatedGroups,
            upsertedRates,
            upsertedOverrides = overrides.Count
        });
    }

    private async Task AddManualProviderStepsAsync(
        McpProposalProgress progress,
        ManualTaxProviderSettingsItem manual,
        JsonObject change,
        Dictionary<string, Guid> groupsByName,
        CancellationToken ct)
    {
        // Read before activating: the settings that are not part of the proposal have to be saved again
        var provider = (await taxProviderManager.GetProvidersAsync(ct)).FirstOrDefault(p => IsManual(p.Metadata.Alias));
        var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in provider?.Configuration?.GetAll() ?? new Dictionary<string, string>())
        {
            settings[key] = value;
        }

        if (manual.ActivateManualProvider == true && provider?.IsActive != true)
        {
            AddStep("use of the manual tax provider as the active one", () => taxProviderManager.SetActiveProviderAsync(ManualProvider, ct));
        }

        if (!change.Any(p => p.Key != "activateManualProvider"))
        {
            return;
        }

        AddStep("settings of the manual tax provider", () =>
        {
            if (manual.IsShippingTaxable.HasValue)
            {
                settings[ShippingTaxableKey] = manual.IsShippingTaxable.Value ? "true" : "false";
            }

            var groupId = manual.ShippingTaxGroupName != null ? groupsByName[manual.ShippingTaxGroupName] : manual.ShippingTaxGroupId;
            if (groupId.HasValue)
            {
                settings[ShippingTaxGroupKey] = groupId.Value.ToString("D");
            }
            else if (McpProposalJson.IsCleared(change, ShippingTaxGroupKey))
            {
                settings.Remove(ShippingTaxGroupKey);
            }

            return taxProviderManager.SaveProviderSettingsAsync(ManualProvider, settings, ct);
        });

        void AddStep(string name, Func<Task<bool>> save) =>
            progress.AddStep(name, "The manual tax provider could not be saved.", save);
    }

    private static string? NormalizeGroup(TaxGroupItem group, IReadOnlyList<TaxGroup> existingGroups)
    {
        if (!group.Id.HasValue && group.Name == null)
        {
            return "Every tax group must have a non-empty name.";
        }

        var existing = group.Id.HasValue
            ? existingGroups.FirstOrDefault(g => g.Id == group.Id.Value)
            : existingGroups.FirstOrDefault(g => string.Equals(g.Name, group.Name, StringComparison.OrdinalIgnoreCase));
        if (group.Id.HasValue && existing == null)
        {
            return $"Tax group '{group.Id}' was not found.";
        }

        group.Id = existing?.Id;
        if (existing == null && group.TaxPercentage == null)
        {
            return $"taxPercentage is required for the new tax group {McpProposalText.Quote(group.Name)}.";
        }

        if (group.TaxPercentage is < 0m or > 100m)
        {
            return $"Tax percentage for {McpProposalText.Quote(group.Name ?? existing?.Name)} must be between 0 and 100.";
        }

        foreach (var rate in group.Rates ?? [])
        {
            if (!TryNormalizeDestination(rate.CountryCode, rate.RegionCode, out var countryCode, out var regionCode))
            {
                return $"Invalid 2-letter ISO countryCode {McpProposalText.Quote(rate.CountryCode)} in tax group {McpProposalText.Quote(group.Name ?? existing?.Name)}.";
            }

            rate.CountryCode = countryCode;
            rate.RegionCode = regionCode;
            if (rate.TaxPercentage is null or < 0m or > 100m)
            {
                return $"Regional tax percentage for {McpProposalText.Quote(rate.CountryCode)} must be between 0 and 100.";
            }
        }

        return (group.Rates ?? []).GroupBy(r => (r.CountryCode, r.RegionCode)).Any(g => g.Count() > 1)
            ? $"Tax group {McpProposalText.Quote(group.Name ?? existing?.Name)} lists a destination more than once."
            : null;
    }

    /// <summary>
    /// Turns the name of an existing tax group into its id. Only a group this proposal creates keeps its name.
    /// </summary>
    private static string? ResolveGroup(
        IShippingTaxGroupReference reference,
        IReadOnlyList<TaxGroupItem> groups,
        IReadOnlyList<TaxGroup> existingGroups)
    {
        if (reference.ShippingTaxGroupId.HasValue)
        {
            reference.ShippingTaxGroupName = null;
            return existingGroups.Any(g => g.Id == reference.ShippingTaxGroupId.Value)
                ? null
                : $"Tax group '{reference.ShippingTaxGroupId}' was not found.";
        }

        if (reference.ShippingTaxGroupName == null)
        {
            return null;
        }

        if (groups.Any(g => !g.Id.HasValue && string.Equals(g.Name, reference.ShippingTaxGroupName, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var existing = existingGroups.FirstOrDefault(g =>
            string.Equals(g.Name, reference.ShippingTaxGroupName, StringComparison.OrdinalIgnoreCase));
        if (existing == null)
        {
            return $"Tax group {McpProposalText.Quote(reference.ShippingTaxGroupName)} was not found.";
        }

        reference.ShippingTaxGroupId = existing.Id;
        reference.ShippingTaxGroupName = null;
        return null;
    }

    /// <summary>
    /// Stores one reference to the tax group: its id, the name of a group this proposal creates, or null for
    /// "no tax group" when that was asked for.
    /// </summary>
    private static void StoreGroupReference(JsonObject change, IShippingTaxGroupReference reference)
    {
        var wasSent = change.ContainsKey(ShippingTaxGroupKey) || change.ContainsKey("shippingTaxGroupName");
        change.Remove(ShippingTaxGroupKey);
        change.Remove("shippingTaxGroupName");
        if (reference.ShippingTaxGroupName != null)
        {
            change["shippingTaxGroupName"] = reference.ShippingTaxGroupName;
        }
        else if (wasSent)
        {
            change[ShippingTaxGroupKey] = reference.ShippingTaxGroupId?.ToString("D");
        }
    }

    private static bool TryNormalizeDestination(string? country, string? region, out string countryCode, out string? regionCode)
    {
        countryCode = (country ?? string.Empty).Trim().ToUpperInvariant();
        regionCode = string.IsNullOrWhiteSpace(region) ? null : region.Trim().ToUpperInvariant();
        return countryCode.Length == 2 && countryCode.All(char.IsAsciiLetter);
    }

    private static TaxGroupRate? FindRate(IEnumerable<TaxGroupRate> rates, TaxGroupRateItem item) =>
        rates.FirstOrDefault(r => IsSameDestination(r.CountryCode, r.RegionCode, item.CountryCode, item.RegionCode));

    private static ShippingTaxOverride? FindOverride(IEnumerable<ShippingTaxOverride> overrides, ShippingTaxOverrideItem item) =>
        overrides.FirstOrDefault(o => IsSameDestination(o.CountryCode, o.RegionCode, item.CountryCode, item.RegionCode));

    private static bool IsSameDestination(string country, string? region, string otherCountry, string? otherRegion) =>
        string.Equals(country, otherCountry, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(region ?? string.Empty, otherRegion ?? string.Empty, StringComparison.OrdinalIgnoreCase);

    private static bool IsManual(string alias) => string.Equals(alias, ManualProvider, StringComparison.OrdinalIgnoreCase);

    private sealed class TaxSetupPayload
    {
        public List<TaxGroupItem>? TaxGroups { get; set; }
        public List<ShippingTaxOverrideItem>? ShippingTaxOverrides { get; set; }
        public ManualTaxProviderSettingsItem? ManualProviderSettings { get; set; }
    }

    private sealed class TaxGroupItem
    {
        public Guid? Id { get; set; }
        public string? Name { get; set; }
        public decimal? TaxPercentage { get; set; }
        public List<TaxGroupRateItem>? Rates { get; set; }
    }

    private sealed class TaxGroupRateItem
    {
        public string CountryCode { get; set; } = string.Empty;
        public string? RegionCode { get; set; }
        public decimal? TaxPercentage { get; set; }
    }

    private interface IShippingTaxGroupReference
    {
        Guid? ShippingTaxGroupId { get; set; }
        string? ShippingTaxGroupName { get; set; }
    }

    private sealed class ShippingTaxOverrideItem : IShippingTaxGroupReference
    {
        public string CountryCode { get; set; } = string.Empty;
        public string? RegionCode { get; set; }
        public Guid? ShippingTaxGroupId { get; set; }
        public string? ShippingTaxGroupName { get; set; }
    }

    private sealed class ManualTaxProviderSettingsItem : IShippingTaxGroupReference
    {
        public bool? ActivateManualProvider { get; set; }
        public bool? IsShippingTaxable { get; set; }
        public Guid? ShippingTaxGroupId { get; set; }
        public string? ShippingTaxGroupName { get; set; }
    }
}
