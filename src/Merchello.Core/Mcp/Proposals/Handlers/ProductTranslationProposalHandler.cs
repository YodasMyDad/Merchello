using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Localization.Dtos;
using Merchello.Core.Localization.Factories;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class ProductTranslationProposalHandler(
    ICatalogLocalizationService localizationService,
    IProductService productService,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IMcpProposalHandler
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
        ProductTranslationPayload? payload;
        try
        {
            payload = arguments.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<ProductTranslationPayload>(arguments.GetRawText(), JsonOptions)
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

        var normalizedCulture = LocalizationTranslationFactory.NormalizeCulture(payload.Culture ?? string.Empty);
        if (string.IsNullOrWhiteSpace(normalizedCulture))
        {
            result.AddErrorMessage("culture is required (e.g. 'fr-FR', 'de-DE').");
            return result;
        }

        if (!await IsProductRootAllowedInStoreAsync(payload.ProductRootId, ct))
        {
            result.AddErrorMessage($"Product root '{payload.ProductRootId}' was not found.");
            return result;
        }

        var productRoot = await productService.GetProductRootWithDetails(payload.ProductRootId, ct);
        if (productRoot == null)
        {
            result.AddErrorMessage($"Product root '{payload.ProductRootId}' was not found.");
            return result;
        }

        var existing = await GetExactCultureTranslationAsync(payload.ProductRootId, normalizedCulture, ct);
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
                Entity = $"ProductTranslation ({normalizedCulture})",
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
        AddFieldDiff("ElementPropertyDataJson", existing?.ElementPropertyDataJson, payload.ElementPropertyDataJson);

        var existingOptions = existing?.OptionTranslations ?? [];
        var mergedOptions = payload.OptionTranslations != null
            ? payload.OptionTranslations.Where(o => o != null).ToList()
            : existingOptions;

        if (payload.OptionTranslations != null &&
            (mergedOptions.Count > 0 || existingOptions.Count > 0) &&
            !AreOptionTranslationsEqual(existingOptions, mergedOptions))
        {
            changes.Add(new McpProposalChangeItem
            {
                Entity = $"ProductTranslation ({normalizedCulture})",
                Field = "OptionTranslations",
                Operation = op,
                OldValue = $"{existingOptions.Count} option(s)",
                NewValue = $"{mergedOptions.Count} option(s)"
            });
        }

        var existingOptionValues = existing?.OptionValueTranslations ?? [];
        var mergedOptionValues = payload.OptionValueTranslations != null
            ? payload.OptionValueTranslations.Where(v => v != null).ToList()
            : existingOptionValues;

        if (payload.OptionValueTranslations != null &&
            (mergedOptionValues.Count > 0 || existingOptionValues.Count > 0) &&
            !AreOptionValueTranslationsEqual(existingOptionValues, mergedOptionValues))
        {
            changes.Add(new McpProposalChangeItem
            {
                Entity = $"ProductTranslation ({normalizedCulture})",
                Field = "OptionValueTranslations",
                Operation = op,
                OldValue = $"{existingOptionValues.Count} value(s)",
                NewValue = $"{mergedOptionValues.Count} value(s)"
            });
        }

        if (changes.Count == 0)
        {
            result.AddErrorMessage("No translation changes were provided compared to the current saved values.");
            return result;
        }

        var mergedDto = new ProductRootTranslationDto
        {
            ProductRootId = payload.ProductRootId,
            Culture = normalizedCulture,
            RootName = payload.RootName ?? existing?.RootName,
            RootUrl = payload.RootUrl ?? existing?.RootUrl,
            PageTitle = payload.PageTitle ?? existing?.PageTitle,
            MetaDescription = payload.MetaDescription ?? existing?.MetaDescription,
            Description = payload.Description ?? existing?.Description,
            ElementPropertyDataJson = payload.ElementPropertyDataJson ?? existing?.ElementPropertyDataJson,
            OptionTranslations = mergedOptions,
            OptionValueTranslations = mergedOptionValues
        };

        var targetIds = new List<string> { $"product-translation:{mergedDto.ProductRootId:D}:{mergedDto.Culture}" };
        var payloadJson = JsonSerializer.Serialize(mergedDto, JsonOptions);
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var snapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct);

        result.ResultObject = new McpStagedProposalData
        {
            ActionKind = ActionKind,
            Mode = Mode,
            Title = $"Translate Product ({mergedDto.Culture}): {productRoot.RootName}",
            Summary = $"{(existing == null ? "Create" : "Update")} {mergedDto.Culture} translation for '{productRoot.RootName}' ({changes.Count} field change(s)).",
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
        var rootId = payload.TryGetProperty("productRootId", out var idEl) && idEl.ValueKind == JsonValueKind.String && Guid.TryParse(idEl.GetString(), out var parsed)
            ? parsed
            : Guid.Empty;
        var culture = payload.TryGetProperty("culture", out var cEl) && cEl.ValueKind == JsonValueKind.String
            ? LocalizationTranslationFactory.NormalizeCulture(cEl.GetString() ?? string.Empty)
            : string.Empty;

        var existing = rootId != Guid.Empty && !string.IsNullOrWhiteSpace(culture)
            ? await GetExactCultureTranslationAsync(rootId, culture, ct)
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
        if (payload == null || payload.ProductRootId == Guid.Empty)
        {
            result.AddErrorMessage("Invalid product translation payload.");
            return result;
        }

        if (!await IsProductRootAllowedInStoreAsync(payload.ProductRootId, ct))
        {
            result.AddErrorMessage($"Product root '{payload.ProductRootId}' was not found.");
            return result;
        }

        payload.OptionTranslations = (payload.OptionTranslations ?? []).Where(o => o != null).ToList();
        payload.OptionValueTranslations = (payload.OptionValueTranslations ?? []).Where(v => v != null).ToList();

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

    private async Task<bool> IsProductRootAllowedInStoreAsync(Guid productRootId, CancellationToken ct)
    {
        if (multiStoreService == null || storeContext == null || storeContext.IsAllStoresScope || storeContext.CurrentStoreId == Guid.Empty)
        {
            return true;
        }

        var allowed = await multiStoreService.GetAllowedProductRootIdsAsync(storeContext.CurrentStoreId, ct);
        return allowed == null || allowed.Contains(productRootId);
    }

    private async Task<ProductRootTranslationDto?> GetExactCultureTranslationAsync(
        Guid productRootId,
        string normalizedCulture,
        CancellationToken ct)
    {
        var lookedUp = await localizationService.GetProductRootTranslationAsync(productRootId, normalizedCulture, ct);
        return lookedUp != null && string.Equals(lookedUp.Culture, normalizedCulture, StringComparison.OrdinalIgnoreCase)
            ? lookedUp
            : null;
    }

    private static bool AreOptionTranslationsEqual(
        IReadOnlyList<OptionTranslationItemDto> left,
        IReadOnlyList<OptionTranslationItemDto> right)
    {
        var leftOrdered = left
            .OrderBy(o => o.ProductOptionId)
            .Select(o => (o.ProductOptionId, Name: o.Name?.Trim() ?? string.Empty))
            .ToList();
        var rightOrdered = right
            .OrderBy(o => o.ProductOptionId)
            .Select(o => (o.ProductOptionId, Name: o.Name?.Trim() ?? string.Empty))
            .ToList();
        return leftOrdered.SequenceEqual(rightOrdered);
    }

    private static bool AreOptionValueTranslationsEqual(
        IReadOnlyList<OptionValueTranslationItemDto> left,
        IReadOnlyList<OptionValueTranslationItemDto> right)
    {
        var leftOrdered = left
            .OrderBy(v => v.ProductOptionValueId)
            .Select(v => (v.ProductOptionValueId, Name: v.Name?.Trim() ?? string.Empty, FullName: v.FullName?.Trim() ?? string.Empty))
            .ToList();
        var rightOrdered = right
            .OrderBy(v => v.ProductOptionValueId)
            .Select(v => (v.ProductOptionValueId, Name: v.Name?.Trim() ?? string.Empty, FullName: v.FullName?.Trim() ?? string.Empty))
            .ToList();
        return leftOrdered.SequenceEqual(rightOrdered);
    }

    private sealed class ProductTranslationPayload
    {
        public Guid ProductRootId { get; set; }
        public string? Culture { get; set; }
        public string? RootName { get; set; }
        public string? RootUrl { get; set; }
        public string? PageTitle { get; set; }
        public string? MetaDescription { get; set; }
        public string? Description { get; set; }
        public string? ElementPropertyDataJson { get; set; }
        public List<OptionTranslationItemDto>? OptionTranslations { get; set; }
        public List<OptionValueTranslationItemDto>? OptionValueTranslations { get; set; }
    }
}
