using System.Text.Json.Nodes;

namespace Merchello.Core.Mcp.Proposals;

/// <summary>
/// Checks that every record a proposal names exists and may be used in the active store. The services leave out what
/// they do not find, so without this check the reviewer would approve a change that never happens.
/// </summary>
internal static class McpProposalReferenceChecker
{
    private static readonly Dictionary<string, McpProposalRecordKind[]> KindsByProperty = new(StringComparer.OrdinalIgnoreCase)
    {
        ["productId"] = [McpProposalRecordKind.Variant],
        ["variantId"] = [McpProposalRecordKind.Variant],
        ["componentProductId"] = [McpProposalRecordKind.Variant],
        ["productRootId"] = [McpProposalRecordKind.Product],
        ["warehouseId"] = [McpProposalRecordKind.Warehouse],
        ["warehouseIds"] = [McpProposalRecordKind.Warehouse],
        ["supplierId"] = [McpProposalRecordKind.Supplier],
        ["taxGroupId"] = [McpProposalRecordKind.TaxGroup],
        ["shippingTaxGroupId"] = [McpProposalRecordKind.TaxGroup],
        ["productTypeId"] = [McpProposalRecordKind.ProductType],
        ["collectionIds"] = [McpProposalRecordKind.Collection],
        ["shippingOptionId"] = [McpProposalRecordKind.ShippingOption],
        ["selectedShippingOptionId"] = [McpProposalRecordKind.ShippingOption],
        ["allowedShippingOptionIds"] = [McpProposalRecordKind.ShippingOption],
        ["extractFilterIds"] = [McpProposalRecordKind.Filter],
        ["matchFilterIds"] = [McpProposalRecordKind.Filter],
        ["marketId"] = [McpProposalRecordKind.Market],
        ["customerSegmentId"] = [McpProposalRecordKind.CustomerSegment],
        ["customerId"] = [McpProposalRecordKind.Customer],
        ["issuedToCustomerId"] = [McpProposalRecordKind.Customer],
        ["invoiceId"] = [McpProposalRecordKind.Invoice],
        ["orderId"] = [McpProposalRecordKind.Order],
        ["memberGroupKey"] = [McpProposalRecordKind.MemberGroup],
        ["mediaKey"] = [McpProposalRecordKind.Media]
    };

    // What these lists hold depends on the type next to them
    private static readonly Dictionary<string, string> TypeOfList = new(StringComparer.OrdinalIgnoreCase)
    {
        ["targetIds"] = "targetType",
        ["buyTargetIds"] = "buyTargetType",
        ["getTargetIds"] = "getTargetType",
        ["triggerIds"] = "triggerType",
        ["recommendationIds"] = "recommendationType"
    };

    private static readonly Dictionary<string, McpProposalRecordKind[]> KindsByType = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SpecificProducts"] = [McpProposalRecordKind.Product, McpProposalRecordKind.Variant],
        ["Collections"] = [McpProposalRecordKind.Collection],
        ["ProductFilters"] = [McpProposalRecordKind.Filter],
        ["ProductTypes"] = [McpProposalRecordKind.ProductType],
        ["Suppliers"] = [McpProposalRecordKind.Supplier],
        ["Warehouses"] = [McpProposalRecordKind.Warehouse]
    };

    // Parts of a record that only its handler can look up, and does
    private static readonly HashSet<string> CheckedByHandler = new(StringComparer.OrdinalIgnoreCase)
    {
        "configurationId", "productOptionId", "productOptionValueId"
    };

    /// <summary>
    /// Returns what is wrong with the first record that cannot be used, or <see langword="null"/>.
    /// </summary>
    /// <param name="payload">The proposal payload.</param>
    /// <param name="state">The current values.</param>
    /// <param name="records">The records found for the identifiers in both.</param>
    /// <param name="umbracoAvailable">Whether <paramref name="records"/> includes member groups and media.</param>
    public static string? FindProblem(
        JsonObject payload,
        McpProposalState state,
        IReadOnlyDictionary<Guid, McpProposalRecord> records,
        bool umbracoAvailable)
    {
        var currentIds = new HashSet<Guid>();
        CollectIds(state.Current, currentIds);
        return CheckObject(payload, string.Empty);

        string? CheckObject(JsonObject source, string path)
        {
            foreach (var (name, value) in source)
            {
                var childPath = path.Length == 0 ? name : $"{path}.{name}";
                if (state.DictionaryPaths.Contains(childPath))
                {
                    continue;
                }

                var problem = value switch
                {
                    JsonObject child => CheckObject(child, childPath),
                    JsonArray items => CheckItems(items, source, name, childPath),
                    _ => CheckId(value, source, name, childPath, isListItem: false)
                };
                if (problem != null)
                {
                    return problem;
                }
            }

            return null;
        }

        string? CheckItems(JsonArray items, JsonObject parent, string name, string path)
        {
            for (var i = 0; i < items.Count; i++)
            {
                var problem = items[i] is JsonObject child
                    ? CheckObject(child, $"{path}[{i}]")
                    : CheckId(items[i], parent, name, path, isListItem: true);
                if (problem != null)
                {
                    return problem;
                }
            }

            return null;
        }

        string? CheckId(JsonNode? value, JsonObject parent, string name, string path, bool isListItem)
        {
            if (value is not JsonValue || !IsIdName(name) || !Guid.TryParse(value.ToString(), out var id) || CheckedByHandler.Contains(name))
            {
                return null;
            }

            if (name.Equals("id", StringComparison.OrdinalIgnoreCase))
            {
                return currentIds.Contains(id) ? null : $"The record '{id:D}' ({path}) was not found.";
            }

            // A list is sent complete, so what is in it already may stay, also when that record was deleted since
            if (isListItem && currentIds.Contains(id) && !records.ContainsKey(id))
            {
                return null;
            }

            var kinds = KindsOf(parent, name);
            if (kinds == null)
            {
                return $"The value '{id:D}' of {path} cannot be checked, so it cannot be used.";
            }

            if (!umbracoAvailable && kinds.All(k => k is McpProposalRecordKind.MemberGroup or McpProposalRecordKind.Media))
            {
                return null;
            }

            return records.TryGetValue(id, out var record) && kinds.Contains(record.Kind)
                ? null
                : $"{Describe(kinds[0])} '{id:D}' ({path}) was not found or is not available in the active store.";
        }
    }

    private static McpProposalRecordKind[]? KindsOf(JsonObject parent, string name)
    {
        if (TypeOfList.TryGetValue(name, out var typeName))
        {
            return KindsByType.GetValueOrDefault(McpProposalJson.GetProperty(parent, typeName)?.ToString() ?? string.Empty);
        }

        return KindsByProperty.GetValueOrDefault(name);
    }

    private static bool IsIdName(string name) =>
        name.EndsWith("Id", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith("Ids", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith("Key", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith("Keys", StringComparison.OrdinalIgnoreCase);

    private static string Describe(McpProposalRecordKind kind) => kind switch
    {
        McpProposalRecordKind.ProductType => "Product type",
        McpProposalRecordKind.TaxGroup => "Tax group",
        McpProposalRecordKind.FilterGroup => "Filter group",
        McpProposalRecordKind.ShippingOption => "Shipping option",
        McpProposalRecordKind.CustomerSegment => "Customer segment",
        McpProposalRecordKind.MemberGroup => "Member group",
        _ => kind.ToString()
    };

    private static void CollectIds(JsonNode? node, HashSet<Guid> ids)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (_, child) in obj)
                {
                    CollectIds(child, ids);
                }
                break;
            case JsonArray array:
                foreach (var child in array)
                {
                    CollectIds(child, ids);
                }
                break;
            case JsonValue value when Guid.TryParse(value.ToString(), out var id):
                ids.Add(id);
                break;
        }
    }
}
