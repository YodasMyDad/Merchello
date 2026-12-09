using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Localization.Dtos;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class ProductTranslationProposalHandler(
    ICatalogLocalizationService localizationService,
    IProductService productService) : IMcpProposalHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public McpActionKind ActionKind => McpActionKind.ProductTranslation;

    public McpProposalMode Mode => McpProposalMode.DirectExecute;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Write];

    public bool RequiresTypedConfirm => false;

    public string? BuildConfirmationPhrase(McpProposalPreview preview) => null;

    public async Task<CrudResult<McpStagedProposalData>> StageAsync(
        McpProposalStageContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var result = new CrudResult<McpStagedProposalData>();
        ProductRootTranslationDto? payload;
        try
        {
            payload = arguments.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<ProductRootTranslationDto>(arguments.GetRawText(), JsonOptions)
                : null;
        }
        catch (JsonException ex)
        {
            result.AddErrorMessage($"Invalid translation arguments: {ex.Message}");
            return result;
        }

        if (payload == null || payload.ProductRootId == Guid.Empty)
        {
            result.AddErrorMessage("A valid productRootId UUID is required.");
            return result;
        }

        if (string.IsNullOrWhiteSpace(payload.Culture))
        {
            result.AddErrorMessage("culture is required (e.g. 'fr-FR', 'de-DE').");
            return result;
        }

        payload.Culture = payload.Culture.Trim();
        var productRoot = await productService.GetProductRootWithDetails(payload.ProductRootId, ct);
        if (productRoot == null)
        {
            result.AddErrorMessage($"Product root '{payload.ProductRootId}' was not found.");
            return result;
        }

        var existing = await localizationService.GetProductRootTranslationAsync(payload.ProductRootId, payload.Culture, ct);
        var changes = new List<McpProposalChangeItem>();
        var op = existing == null ? "create" : "update";

        void AddFieldDiff(string field, string? oldVal, string? newVal)
        {
            if (newVal == null || string.Equals(oldVal, newVal, StringComparison.Ordinal))
            {
                return;
            }

            changes.Add(new McpProposalChangeItem
            {
                Entity = $"ProductTranslation ({payload.Culture})",
                Field = field,
                Operation = op,
                OldValue = oldVal,
                NewValue = newVal
            });
        }

        AddFieldDiff("RootName", existing?.RootName, payload.RootName);
        AddFieldDiff("RootUrl", existing?.RootUrl, payload.RootUrl);
        AddFieldDiff("PageTitle", existing?.PageTitle, payload.PageTitle);
        AddFieldDiff("MetaDescription", existing?.MetaDescription, payload.MetaDescription);
        AddFieldDiff("Description", existing?.Description, payload.Description);

        if (payload.OptionTranslations.Count > 0)
        {
            changes.Add(new McpProposalChangeItem
            {
                Entity = $"ProductTranslation ({payload.Culture})",
                Field = "OptionTranslations",
                Operation = op,
                OldValue = $"{existing?.OptionTranslations.Count ?? 0} option(s)",
                NewValue = $"{payload.OptionTranslations.Count} option(s)"
            });
        }

        if (payload.OptionValueTranslations.Count > 0)
        {
            changes.Add(new McpProposalChangeItem
            {
                Entity = $"ProductTranslation ({payload.Culture})",
                Field = "OptionValueTranslations",
                Operation = op,
                OldValue = $"{existing?.OptionValueTranslations.Count ?? 0} value(s)",
                NewValue = $"{payload.OptionValueTranslations.Count} value(s)"
            });
        }

        if (changes.Count == 0)
        {
            result.AddErrorMessage("No translation changes were provided compared to the current saved values.");
            return result;
        }

        var targetIds = new List<string> { $"product-translation:{payload.ProductRootId:D}:{payload.Culture}" };
        var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var snapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct);

        result.ResultObject = new McpStagedProposalData
        {
            ActionKind = ActionKind,
            Mode = Mode,
            Title = $"Translate Product ({payload.Culture}): {productRoot.RootName}",
            Summary = $"{(existing == null ? "Create" : "Update")} {payload.Culture} translation for '{productRoot.RootName}' ({changes.Count} field change(s)).",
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
        var rootId = payload.TryGetProperty("productRootId", out var idEl) && Guid.TryParse(idEl.GetString(), out var parsed)
            ? parsed
            : Guid.Empty;
        var culture = payload.TryGetProperty("culture", out var cEl) ? cEl.GetString() ?? string.Empty : string.Empty;

        var existing = rootId != Guid.Empty && !string.IsNullOrWhiteSpace(culture)
            ? await localizationService.GetProductRootTranslationAsync(rootId, culture, ct)
            : null;

        return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(new { rootId, culture, existing }, JsonOptions));
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var result = new CrudResult<object>();
        var payload = JsonSerializer.Deserialize<ProductRootTranslationDto>(proposal.PayloadJson ?? "{}", JsonOptions);
        if (payload == null)
        {
            result.AddErrorMessage("Invalid product translation payload.");
            return result;
        }

        var saved = await localizationService.SaveProductRootTranslationAsync(payload, ct);
        if (!saved.Success || saved.ResultObject == null)
        {
            foreach (var msg in saved.Messages) result.Messages.Add(msg);
            if (result.Success) result.AddErrorMessage("Failed to save product translation.");
            return result;
        }

        result.ResultObject = new
        {
            productRootId = saved.ResultObject.ProductRootId,
            culture = saved.ResultObject.Culture,
            rootName = saved.ResultObject.RootName
        };
        return result;
    }
}
