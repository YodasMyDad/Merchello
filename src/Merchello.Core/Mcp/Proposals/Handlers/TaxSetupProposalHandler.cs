using System.Text.Json;
using Merchello.Core.Accounting.Dtos;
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
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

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
        var result = new CrudResult<McpStagedProposalData>();
        var payload = ParsePayload(arguments, result);
        if (!result.Success || payload == null)
        {
            return result;
        }

        if (payload.TaxGroups.Count == 0 &&
            payload.ShippingTaxOverrides.Count == 0 &&
            payload.ManualProviderSettings == null)
        {
            result.AddErrorMessage("Provide at least one taxGroup, shippingTaxOverride, or manualProviderSettings entry.");
            return result;
        }

        var existingGroups = await taxService.GetTaxGroups(ct);
        var existingOverrides = await taxService.GetAllShippingTaxOverridesAsync(ct);
        var changes = new List<McpProposalChangeItem>();
        var targetIds = new List<string>();

        foreach (var group in payload.TaxGroups)
        {
            var existing = group.Id.HasValue
                ? existingGroups.FirstOrDefault(g => g.Id == group.Id.Value)
                : existingGroups.FirstOrDefault(g => string.Equals(g.Name, group.Name, StringComparison.OrdinalIgnoreCase));

            if (existing != null)
            {
                targetIds.Add($"taxGroup:{existing.Id:D}");
                changes.Add(new McpProposalChangeItem
                {
                    Entity = "TaxGroup",
                    Field = existing.Name ?? group.Name,
                    Operation = "update",
                    OldValue = $"{existing.Name} ({existing.TaxPercentage}%)",
                    NewValue = $"{group.Name} ({group.TaxPercentage}%)"
                });
            }
            else
            {
                changes.Add(new McpProposalChangeItem
                {
                    Entity = "TaxGroup",
                    Field = group.Name,
                    Operation = "create",
                    NewValue = $"{group.Name} ({group.TaxPercentage}%)"
                });
            }

            foreach (var rate in group.Rates)
            {
                var regionLabel = string.IsNullOrWhiteSpace(rate.RegionCode)
                    ? rate.CountryCode
                    : $"{rate.CountryCode}-{rate.RegionCode}";
                changes.Add(new McpProposalChangeItem
                {
                    Entity = "TaxGroupRate",
                    Field = $"{group.Name} [{regionLabel}]",
                    Operation = "upsert",
                    NewValue = $"{rate.TaxPercentage}%"
                });
            }
        }

        foreach (var ov in payload.ShippingTaxOverrides)
        {
            var existingOv = existingOverrides.FirstOrDefault(o =>
                o.CountryCode.Equals(ov.CountryCode, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(o.RegionCode ?? string.Empty, ov.RegionCode ?? string.Empty, StringComparison.OrdinalIgnoreCase));
            var regionLabel = string.IsNullOrWhiteSpace(ov.RegionCode)
                ? ov.CountryCode
                : $"{ov.CountryCode}-{ov.RegionCode}";
            var groupLabel = !string.IsNullOrWhiteSpace(ov.ShippingTaxGroupName)
                ? ov.ShippingTaxGroupName
                : (ov.ShippingTaxGroupId?.ToString("D") ?? "Never taxed");

            if (existingOv != null)
            {
                targetIds.Add($"shippingTaxOverride:{existingOv.Id:D}");
            }

            changes.Add(new McpProposalChangeItem
            {
                Entity = "ShippingTaxOverride",
                Field = regionLabel,
                Operation = existingOv != null ? "update" : "create",
                OldValue = existingOv != null ? (existingOv.ShippingTaxGroupId?.ToString("D") ?? "Never taxed") : null,
                NewValue = groupLabel
            });
        }

        if (payload.ManualProviderSettings != null)
        {
            if (payload.ManualProviderSettings.ActivateManualProvider)
            {
                changes.Add(new McpProposalChangeItem
                {
                    Entity = "TaxProvider",
                    Field = "ActiveProvider",
                    Operation = "update",
                    NewValue = "manual"
                });
            }

            if (payload.ManualProviderSettings.IsShippingTaxable.HasValue)
            {
                changes.Add(new McpProposalChangeItem
                {
                    Entity = "TaxProvider.Manual",
                    Field = "isShippingTaxable",
                    Operation = "update",
                    NewValue = payload.ManualProviderSettings.IsShippingTaxable.Value.ToString()
                });
            }

            if (payload.ManualProviderSettings.ShippingTaxGroupId.HasValue ||
                !string.IsNullOrWhiteSpace(payload.ManualProviderSettings.ShippingTaxGroupName))
            {
                changes.Add(new McpProposalChangeItem
                {
                    Entity = "TaxProvider.Manual",
                    Field = "shippingTaxGroupId",
                    Operation = "update",
                    NewValue = payload.ManualProviderSettings.ShippingTaxGroupName
                        ?? payload.ManualProviderSettings.ShippingTaxGroupId?.ToString("D")
                });
            }
        }

        var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var snapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct);

        var preview = new McpProposalPreview
        {
            Changes = changes,
            AffectedCount = Math.Max(1, changes.Count)
        };

        var effectivePermissions = payload.ManualProviderSettings != null
            ? (IReadOnlyList<string>)[MerchelloPermissions.Settings.Write, MerchelloPermissions.Providers.Manage]
            : RequiredPermissions;

        result.ResultObject = new McpStagedProposalData
        {
            ActionKind = ActionKind,
            Mode = Mode,
            Title = $"Apply Tax Setup ({changes.Count} change{(changes.Count == 1 ? "" : "s")})",
            Summary = $"Configure {payload.TaxGroups.Count} tax group(s), {payload.ShippingTaxOverrides.Count} shipping tax override(s), and manual tax provider settings.",
            PayloadJson = payloadJson,
            Preview = preview,
            TargetIds = targetIds,
            SnapshotHash = snapshotHash,
            RequiresTypedConfirm = RequiresTypedConfirm,
            ConfirmationPhrase = BuildConfirmationPhrase(preview),
            RequiredPermissions = effectivePermissions
        };

        return result;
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
        }, JsonOptions);

        return McpCryptoHelper.ComputeSha256Hex(canonical);
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var result = new CrudResult<object>();
        var payload = JsonSerializer.Deserialize<TaxSetupPayload>(proposal.PayloadJson ?? "{}", JsonOptions);
        if (payload == null)
        {
            result.AddErrorMessage("Invalid tax setup payload.");
            return result;
        }

        var currentGroups = await taxService.GetTaxGroups(ct);
        var groupsByName = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        var groupsById = new Dictionary<Guid, Core.Accounting.Models.TaxGroup>();
        foreach (var g in currentGroups)
        {
            groupsById[g.Id] = g;
            if (!string.IsNullOrWhiteSpace(g.Name))
            {
                groupsByName[g.Name] = g.Id;
            }
        }

        var createdGroups = new List<object>();
        var updatedGroups = new List<object>();
        var upsertedRates = 0;
        var upsertedOverrides = 0;

        foreach (var group in payload.TaxGroups)
        {
            Guid groupId;
            if (group.Id.HasValue && groupsById.ContainsKey(group.Id.Value))
            {
                var upd = await taxService.UpdateTaxGroup(group.Id.Value, group.Name, group.TaxPercentage, ct);
                if (!upd.Success || upd.ResultObject == null)
                {
                    CopyErrors(upd, result);
                    return result;
                }

                groupId = upd.ResultObject.Id;
                if (!string.IsNullOrWhiteSpace(upd.ResultObject.Name))
                {
                    groupsByName[upd.ResultObject.Name] = groupId;
                }
                updatedGroups.Add(new { id = groupId, name = upd.ResultObject.Name, taxPercentage = upd.ResultObject.TaxPercentage });
            }
            else if (groupsByName.TryGetValue(group.Name, out var existingByNameId))
            {
                var upd = await taxService.UpdateTaxGroup(existingByNameId, group.Name, group.TaxPercentage, ct);
                if (!upd.Success || upd.ResultObject == null)
                {
                    CopyErrors(upd, result);
                    return result;
                }

                groupId = upd.ResultObject.Id;
                updatedGroups.Add(new { id = groupId, name = upd.ResultObject.Name, taxPercentage = upd.ResultObject.TaxPercentage });
            }
            else
            {
                var create = await taxService.CreateTaxGroup(group.Name, group.TaxPercentage, ct);
                if (!create.Success || create.ResultObject == null)
                {
                    CopyErrors(create, result);
                    return result;
                }

                groupId = create.ResultObject.Id;
                if (!string.IsNullOrWhiteSpace(create.ResultObject.Name))
                {
                    groupsByName[create.ResultObject.Name] = groupId;
                }
                createdGroups.Add(new { id = groupId, name = create.ResultObject.Name, taxPercentage = create.ResultObject.TaxPercentage });
            }

            if (group.Rates.Count > 0)
            {
                var existingRates = await taxService.GetRatesForTaxGroup(groupId, ct);
                foreach (var rate in group.Rates)
                {
                    var match = existingRates.FirstOrDefault(r =>
                        r.CountryCode.Equals(rate.CountryCode, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(r.RegionCode ?? string.Empty, rate.RegionCode ?? string.Empty, StringComparison.OrdinalIgnoreCase));

                    if (match != null)
                    {
                        var rUpd = await taxService.UpdateTaxGroupRate(match.Id, rate.TaxPercentage, ct);
                        if (!rUpd.Success)
                        {
                            CopyErrors(rUpd, result);
                            return result;
                        }
                    }
                    else
                    {
                        var rCreate = await taxService.CreateTaxGroupRate(groupId, rate.CountryCode, rate.RegionCode, rate.TaxPercentage, ct);
                        if (!rCreate.Success)
                        {
                            CopyErrors(rCreate, result);
                            return result;
                        }
                    }

                    upsertedRates++;
                }
            }
        }

        if (payload.ShippingTaxOverrides.Count > 0)
        {
            var existingOverrides = await taxService.GetAllShippingTaxOverridesAsync(ct);
            foreach (var ov in payload.ShippingTaxOverrides)
            {
                Guid? resolvedGroupId = ov.ShippingTaxGroupId;
                if (!resolvedGroupId.HasValue && !string.IsNullOrWhiteSpace(ov.ShippingTaxGroupName))
                {
                    if (!groupsByName.TryGetValue(ov.ShippingTaxGroupName, out var foundId))
                    {
                        result.AddErrorMessage($"Tax group '{ov.ShippingTaxGroupName}' for shipping tax override '{ov.CountryCode}' was not found.");
                        return result;
                    }

                    resolvedGroupId = foundId;
                }

                var existingOv = existingOverrides.FirstOrDefault(o =>
                    o.CountryCode.Equals(ov.CountryCode, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(o.RegionCode ?? string.Empty, ov.RegionCode ?? string.Empty, StringComparison.OrdinalIgnoreCase));

                if (existingOv != null)
                {
                    var uRes = await taxService.UpdateShippingTaxOverrideAsync(
                        existingOv.Id,
                        new UpdateShippingTaxOverrideDto { ShippingTaxGroupId = resolvedGroupId },
                        ct);
                    if (!uRes.Success)
                    {
                        CopyErrors(uRes, result);
                        return result;
                    }
                }
                else
                {
                    var cRes = await taxService.CreateShippingTaxOverrideAsync(
                        new CreateShippingTaxOverrideDto
                        {
                            CountryCode = ov.CountryCode,
                            RegionCode = ov.RegionCode,
                            ShippingTaxGroupId = resolvedGroupId
                        },
                        ct);
                    if (!cRes.Success)
                    {
                        CopyErrors(cRes, result);
                        return result;
                    }
                }

                upsertedOverrides++;
            }
        }

        if (payload.ManualProviderSettings != null)
        {
            if (permissionEvaluator != null &&
                context.CurrentUser != null &&
                !permissionEvaluator.HasPermission(context.CurrentUser, MerchelloPermissions.Providers.Manage))
            {
                result.AddErrorMessage("Modifying tax provider activation or settings requires 'Merchello.Providers.Manage' permission.");
                return result;
            }

            if (payload.ManualProviderSettings.ActivateManualProvider)
            {
                await taxProviderManager.SetActiveProviderAsync("manual", ct);
            }

            var activeProvider = await taxProviderManager.GetActiveProviderAsync(ct);
            var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (activeProvider?.Configuration != null &&
                string.Equals(activeProvider.Metadata.Alias, "manual", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var kvp in activeProvider.Configuration.GetAll())
                {
                    settings[kvp.Key] = kvp.Value;
                }
            }

            if (payload.ManualProviderSettings.IsShippingTaxable.HasValue)
            {
                settings["isShippingTaxable"] = payload.ManualProviderSettings.IsShippingTaxable.Value ? "true" : "false";
            }

            Guid? manualShippingGroupId = payload.ManualProviderSettings.ShippingTaxGroupId;
            if (!manualShippingGroupId.HasValue && !string.IsNullOrWhiteSpace(payload.ManualProviderSettings.ShippingTaxGroupName))
            {
                if (groupsByName.TryGetValue(payload.ManualProviderSettings.ShippingTaxGroupName, out var foundId))
                {
                    manualShippingGroupId = foundId;
                }
            }

            if (manualShippingGroupId.HasValue)
            {
                settings["shippingTaxGroupId"] = manualShippingGroupId.Value.ToString("D");
            }

            if (settings.Count > 0)
            {
                await taxProviderManager.SaveProviderSettingsAsync("manual", settings, ct);
            }
        }

        result.ResultObject = new
        {
            applied = true,
            createdGroups,
            updatedGroups,
            upsertedRates,
            upsertedOverrides
        };
        return result;
    }

    private static TaxSetupPayload? ParsePayload(JsonElement arguments, CrudResult<McpStagedProposalData> errors)
    {
        TaxSetupPayload? payload;
        try
        {
            payload = arguments.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<TaxSetupPayload>(arguments.GetRawText(), JsonOptions)
                : null;
        }
        catch (JsonException ex)
        {
            errors.AddErrorMessage($"Invalid tax setup arguments: {ex.Message}");
            return null;
        }

        if (payload == null)
        {
            errors.AddErrorMessage("Tax setup arguments are required.");
            return null;
        }

        foreach (var g in payload.TaxGroups)
        {
            if (string.IsNullOrWhiteSpace(g.Name))
            {
                errors.AddErrorMessage("Every tax group must have a non-empty name.");
                break;
            }

            g.Name = g.Name.Trim();
            if (g.TaxPercentage < 0m || g.TaxPercentage > 100m)
            {
                errors.AddErrorMessage($"Tax percentage for '{g.Name}' must be between 0 and 100.");
                break;
            }

            foreach (var r in g.Rates)
            {
                r.CountryCode = (r.CountryCode ?? string.Empty).Trim().ToUpperInvariant();
                r.RegionCode = string.IsNullOrWhiteSpace(r.RegionCode) ? null : r.RegionCode.Trim().ToUpperInvariant();
                if (r.CountryCode.Length != 2 || !r.CountryCode.All(char.IsAsciiLetter))
                {
                    errors.AddErrorMessage($"Invalid 2-letter ISO countryCode '{r.CountryCode}' in tax group '{g.Name}'.");
                    break;
                }

                if (r.TaxPercentage < 0m || r.TaxPercentage > 100m)
                {
                    errors.AddErrorMessage($"Regional tax percentage for '{r.CountryCode}' must be between 0 and 100.");
                    break;
                }
            }
        }

        foreach (var ov in payload.ShippingTaxOverrides)
        {
            ov.CountryCode = (ov.CountryCode ?? string.Empty).Trim().ToUpperInvariant();
            ov.RegionCode = string.IsNullOrWhiteSpace(ov.RegionCode) ? null : ov.RegionCode.Trim().ToUpperInvariant();
            if (ov.CountryCode.Length != 2 || !ov.CountryCode.All(char.IsAsciiLetter))
            {
                errors.AddErrorMessage($"Invalid 2-letter ISO countryCode '{ov.CountryCode}' in shippingTaxOverrides.");
                break;
            }
        }

        return payload;
    }

    private static void CopyErrors<T>(CrudResult<T> source, CrudResult<object> target)
    {
        foreach (var msg in source.Messages)
        {
            target.Messages.Add(msg);
        }

        if (target.Success)
        {
            target.AddErrorMessage("Tax setup operation failed.");
        }
    }

    private sealed class TaxSetupPayload
    {
        public List<TaxGroupItem> TaxGroups { get; set; } = [];
        public List<ShippingTaxOverrideItem> ShippingTaxOverrides { get; set; } = [];
        public ManualTaxProviderSettingsItem? ManualProviderSettings { get; set; }
    }

    private sealed class TaxGroupItem
    {
        public Guid? Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public decimal TaxPercentage { get; set; }
        public List<TaxGroupRateItem> Rates { get; set; } = [];
    }

    private sealed class TaxGroupRateItem
    {
        public string CountryCode { get; set; } = string.Empty;
        public string? RegionCode { get; set; }
        public decimal TaxPercentage { get; set; }
    }

    private sealed class ShippingTaxOverrideItem
    {
        public string CountryCode { get; set; } = string.Empty;
        public string? RegionCode { get; set; }
        public Guid? ShippingTaxGroupId { get; set; }
        public string? ShippingTaxGroupName { get; set; }
    }

    private sealed class ManualTaxProviderSettingsItem
    {
        public bool ActivateManualProvider { get; set; }
        public bool? IsShippingTaxable { get; set; }
        public Guid? ShippingTaxGroupId { get; set; }
        public string? ShippingTaxGroupName { get; set; }
    }
}
