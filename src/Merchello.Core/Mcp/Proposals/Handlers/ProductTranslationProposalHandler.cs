using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Authorization;
using Merchello.Core.Localization.Dtos;
using Merchello.Core.Localization.Factories;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class ProductTranslationProposalHandler(
    ICatalogLocalizationService localizationService,
    IProductService productService,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IMcpProposalHandler
{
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
        if (!McpProposalArguments<ProductTranslationPayload>.TryRead(arguments, out var args, out var error))
        {
            return McpProposalResult.Rejected(error);
        }

        var payload = args.Value;
        if (payload.ProductRootId == Guid.Empty)
        {
            return McpProposalResult.Rejected("A valid productRootId UUID is required.");
        }

        payload.Culture = LocalizationTranslationFactory.NormalizeCulture(payload.Culture ?? string.Empty);
        if (string.IsNullOrWhiteSpace(payload.Culture))
        {
            return McpProposalResult.Rejected("culture is required (e.g. 'fr-FR', 'de-DE').");
        }

        var productRoot = await IsProductRootAllowedInStoreAsync(payload.ProductRootId, ct)
            ? await productService.GetProductRootWithDetails(payload.ProductRootId, ct)
            : null;
        if (productRoot == null)
        {
            return McpProposalResult.Rejected($"Product root '{payload.ProductRootId}' was not found.");
        }

        if (FindUnknownOption(payload, productRoot) is { } unknownOption)
        {
            return McpProposalResult.Rejected($"Option '{unknownOption}' does not belong to product {McpProposalText.Quote(productRoot.RootName)}.");
        }

        // As the service stores it
        payload.RootUrl = payload.RootUrl?.Trim('/').ToLowerInvariant();
        payload.OptionTranslations = payload.OptionTranslations?.OrderBy(o => o.ProductOptionId).ToList();
        payload.OptionValueTranslations = payload.OptionValueTranslations?.OrderBy(v => v.ProductOptionValueId).ToList();
        var existing = await GetExactCultureTranslationAsync(payload.ProductRootId, payload.Culture, ct);
        IReadOnlyList<string> targetIds = [$"product-translation:{payload.ProductRootId:D}:{payload.Culture}"];
        var payloadJson = McpProposalJson.Serialize(args.ToChangePayload());
        using var payloadDoc = JsonDocument.Parse(payloadJson);

        return new CrudResult<McpStagedProposalData>
        {
            ResultObject = new McpStagedProposalData
            {
                ActionKind = ActionKind,
                Mode = Mode,
                Title = $"Translate Product ({payload.Culture}): {McpProposalText.Quote(productRoot.RootName)}",
                Summary = $"{(existing == null ? "Create" : "Update")} {payload.Culture} translation for {McpProposalText.Quote(productRoot.RootName)}.",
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
        var change = payload.Deserialize<ProductTranslationPayload>(McpProposalJson.Options)!;
        if (string.IsNullOrWhiteSpace(change.Culture) || !await IsProductRootAllowedInStoreAsync(change.ProductRootId, ct))
        {
            return null;
        }

        if (change.OptionTranslations is { Count: > 0 } || change.OptionValueTranslations is { Count: > 0 })
        {
            var productRoot = await productService.GetProductRootWithDetails(change.ProductRootId, ct);
            if (productRoot == null || FindUnknownOption(change, productRoot) != null)
            {
                return null;
            }
        }

        var label = $"ProductTranslation ({change.Culture}) of {change.ProductRootId:D}";
        var existing = await GetExactCultureTranslationAsync(change.ProductRootId, change.Culture, ct);
        if (existing == null)
        {
            return McpProposalState.ForNew(label);
        }

        existing.OptionTranslations = existing.OptionTranslations.OrderBy(o => o.ProductOptionId).ToList();
        existing.OptionValueTranslations = existing.OptionValueTranslations.OrderBy(v => v.ProductOptionValueId).ToList();
        return McpProposalState.ForExisting(label, McpProposalJson.ToObject(existing));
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

        return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(new { rootId, culture, existing }));
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var change = JsonNode.Parse(proposal.PayloadJson ?? "{}")!.AsObject();
        var payload = McpProposalJson.Read<ProductTranslationPayload>(change);
        if (payload.ProductRootId == Guid.Empty || string.IsNullOrWhiteSpace(payload.Culture))
        {
            return McpProposalResult.NotApplied("Invalid product translation payload.");
        }

        if (!await IsProductRootAllowedInStoreAsync(payload.ProductRootId, ct))
        {
            return McpProposalResult.NotApplied($"Product root '{payload.ProductRootId}' was not found.");
        }

        // The service replaces the whole translation, so everything the payload does not name goes back unchanged.
        var existing = await GetExactCultureTranslationAsync(payload.ProductRootId, payload.Culture, ct);
        var translation = McpProposalJson.Overlay(existing ?? new ProductRootTranslationDto(), change);
        translation.OptionTranslations ??= [];
        translation.OptionValueTranslations ??= [];

        var saved = await localizationService.SaveProductRootTranslationAsync(translation, ct);
        return saved.Success && saved.ResultObject != null
            ? McpProposalResult.Applied(new
            {
                productRootId = saved.ResultObject.ProductRootId,
                culture = saved.ResultObject.Culture,
                rootName = saved.ResultObject.RootName
            })
            : McpProposalResult.NotApplied(saved, "Failed to save product translation.");
    }

    /// <summary>
    /// The service leaves out the translation of an option or value that the product does not have.
    /// </summary>
    private static Guid? FindUnknownOption(ProductTranslationPayload payload, ProductRootDetailDto productRoot)
    {
        var optionIds = productRoot.ProductOptions.Select(o => (Guid?)o.Id).ToHashSet();
        var valueIds = productRoot.ProductOptions.SelectMany(o => o.Values).Select(v => (Guid?)v.Id).ToHashSet();
        return (payload.OptionTranslations ?? []).Select(o => (Guid?)o.ProductOptionId).FirstOrDefault(id => !optionIds.Contains(id))
            ?? (payload.OptionValueTranslations ?? []).Select(v => (Guid?)v.ProductOptionValueId).FirstOrDefault(id => !valueIds.Contains(id));
    }

    private async Task<bool> IsProductRootAllowedInStoreAsync(Guid productRootId, CancellationToken ct)
    {
        var allowed = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);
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
