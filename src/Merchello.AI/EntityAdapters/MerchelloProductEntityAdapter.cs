using System.Text;
using System.Text.Json;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Products.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.AI.Core.EntityAdapter;
using MerchelloCoreConstants = Merchello.Core.Constants;

namespace Merchello.AI.EntityAdapters;

/// <summary>
/// Backend Umbraco.AI entity adapter for Merchello products (<c>merchello-products</c>).
/// Exposes Merchello Product Types as entity subtypes for Prompt scoping and formats
/// product properties, options, and variants cleanly for LLM context.
/// </summary>
public sealed class MerchelloProductEntityAdapter(IServiceScopeFactory serviceScopeFactory)
    : AIEntityAdapterBase
{
    public override string EntityType => MerchelloCoreConstants.EntityTypes.Products;

    public override string Name => "Merchello Product";

    public override string Icon => "icon-box";

    public override bool HasSubTypes => true;

    public override async Task<IEnumerable<AIEntitySubType>> GetEntitySubTypesAsync(
        CancellationToken cancellationToken = default)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var authorizer = scope.ServiceProvider.GetService<IMerchelloAIToolAuthorizer>();
        if (authorizer is not null && !authorizer.HasPermission(MerchelloPermissions.Catalog.Read))
        {
            return [];
        }

        var productTypeService = scope.ServiceProvider.GetRequiredService<IProductTypeService>();
        var productTypes = await productTypeService.GetProductTypes(cancellationToken);

        return productTypes
            .Where(pt => !string.IsNullOrWhiteSpace(pt.Alias))
            .OrderBy(pt => pt.Name, StringComparer.OrdinalIgnoreCase)
            .Select(pt => new AIEntitySubType
            {
                Unique = pt.Id.ToString(),
                Alias = pt.Alias!,
                Name = pt.Name ?? pt.Alias!,
                Icon = "icon-box",
                Description = $"Merchello product type '{pt.Name ?? pt.Alias}'"
            })
            .ToList();
    }

    public override string FormatForLlm(AISerializedEntity entity)
    {
        var sb = new StringBuilder();
        sb.AppendLine(MerchelloEntityFormatHelper.FormatEntityCore(entity, "Merchello Product", "options", "variants"));

        if (entity.Data.ValueKind == JsonValueKind.Object)
        {
            AppendOptions(sb, entity.Data);
            AppendVariants(sb, entity.Data);
        }

        return MerchelloAIOutputSanitizer.WrapMarkdown(sb.ToString().TrimEnd());
    }

    private static void AppendOptions(StringBuilder sb, JsonElement data)
    {
        if (!data.TryGetProperty("options", out var options) || options.ValueKind != JsonValueKind.Array || options.GetArrayLength() == 0)
        {
            return;
        }

        sb.AppendLine();
        sb.AppendLine("### Product Options");
        foreach (var opt in options.EnumerateArray())
        {
            var optName = MerchelloEntityFormatHelper.TryGetString(opt, "name") ?? "Option";
            var isVariant = opt.TryGetProperty("isVariant", out var iv) && iv.ValueKind == JsonValueKind.True;
            var kind = isVariant ? "Variant option" : "Add-on option";

            var valueNames = new List<string>();
            if (opt.TryGetProperty("values", out var values) && values.ValueKind == JsonValueKind.Array)
            {
                foreach (var v in values.EnumerateArray())
                {
                    var vName = MerchelloEntityFormatHelper.TryGetString(v, "name");
                    if (!string.IsNullOrWhiteSpace(vName))
                    {
                        valueNames.Add(vName);
                    }
                }
            }

            sb.AppendLine($"- **{optName}** ({kind}): {(valueNames.Count > 0 ? string.Join(", ", valueNames) : "(no values)")}");
        }
    }

    private static void AppendVariants(StringBuilder sb, JsonElement data)
    {
        if (!data.TryGetProperty("variants", out var variants) || variants.ValueKind != JsonValueKind.Array || variants.GetArrayLength() == 0)
        {
            return;
        }

        sb.AppendLine();
        sb.AppendLine("### Variants");
        foreach (var v in variants.EnumerateArray())
        {
            var vName = MerchelloEntityFormatHelper.TryGetString(v, "name") ?? "Default";
            var sku = MerchelloEntityFormatHelper.TryGetString(v, "sku") ?? "N/A";
            var price = v.TryGetProperty("price", out var p) ? p.GetRawText() : "0";
            var stock = v.TryGetProperty("totalStock", out var s) ? s.GetRawText() : "0";
            var stockStatus = MerchelloEntityFormatHelper.TryGetString(v, "stockStatus") ?? "Unknown";
            var isDefault = v.TryGetProperty("default", out var d) && d.ValueKind == JsonValueKind.True;

            sb.AppendLine($"- **{vName}**{(isDefault ? " (Default)" : string.Empty)} | SKU: `{sku}` | Price: {price} | Stock: {stock} ({stockStatus})");
        }
    }
}
