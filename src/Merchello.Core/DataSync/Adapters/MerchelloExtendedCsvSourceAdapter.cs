using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Adapters;

public class MerchelloExtendedCsvSourceAdapter : ShopifyCsvSourceAdapter
{
    public new const string AdapterAlias = "merchello-extended-csv";

    private static readonly Dictionary<string, string> ExtendedProductMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Merchello:AddonOptionsJson"] = "ExtendedAddonOptionsJson",
        ["Merchello:OptionTypeMapJson"] = "ExtendedOptionTypeMapJson",
        ["Merchello:RootExtendedDataJson"] = "ExtendedRootExtendedDataJson"
    };

    public override string Alias => AdapterAlias;
    public override string DisplayName => "Merchello Extended CSV";
    public override string Description => "Shopify-compatible CSV with full Merchello fidelity columns (add-on options, UI option types, extended data, and multi-address JSON).";

    public override bool CanDetect(
        IReadOnlyList<string> headers,
        out DataSyncEntityType? detectedEntityType,
        out double confidence)
    {
        var hasMerchelloColumn = headers.Any(h => h.StartsWith("Merchello:", StringComparison.OrdinalIgnoreCase));
        if (!hasMerchelloColumn)
        {
            detectedEntityType = null;
            confidence = 0;
            return false;
        }

        if (base.CanDetect(headers, out detectedEntityType, out confidence))
        {
            confidence = 0.99;
            return true;
        }

        detectedEntityType = DataSyncEntityType.Products;
        confidence = 0.9;
        return true;
    }

    public override List<DataSyncColumnMappingDto> SuggestMappings(
        DataSyncEntityType entityType,
        IReadOnlyList<string> headers,
        IReadOnlyList<DataSyncTableRow> sampleRows)
    {
        var mappings = base.SuggestMappings(entityType, headers, sampleRows);
        if (entityType != DataSyncEntityType.Products)
        {
            return mappings;
        }

        var usedTargets = new HashSet<string>(
            mappings.Where(m => !string.IsNullOrWhiteSpace(m.TargetField)).Select(m => m.TargetField!),
            StringComparer.OrdinalIgnoreCase);

        foreach (var mapping in mappings)
        {
            if (mapping.TargetField == null &&
                ExtendedProductMap.TryGetValue(mapping.SourceHeader, out var extendedTarget) &&
                usedTargets.Add(extendedTarget))
            {
                mapping.TargetField = extendedTarget;
                mapping.Confidence = "exact";
            }
        }

        return mappings;
    }
}
