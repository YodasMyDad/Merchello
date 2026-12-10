using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Protocol;

/// <summary>
/// Canonical registry of Merchello MCP tool collections, interaction slices, and workflow modes
/// (enabling Umbraco-MCP-style context-window filtering via query params or HTTP headers).
/// </summary>
public static class McpToolCatalogMetadata
{
    public static class Collections
    {
        public const string Setup = "setup";
        public const string Providers = "providers";
        public const string Stores = "stores";
        public const string ConfigSync = "config-sync";
        public const string Catalog = "catalog";
        public const string DataSync = "datasync";
        public const string Localization = "localization";
        public const string Markets = "markets";
        public const string Discounts = "discounts";
        public const string Orders = "orders";
        public const string DraftOrders = "draft-orders";
        public const string Subscriptions = "subscriptions";
        public const string GiftCards = "gift-cards";
        public const string Customers = "customers";
        public const string Analytics = "analytics";
        public const string Proposals = "proposals";
    }

    public static class Slices
    {
        public const string Read = "read";
        public const string List = "list";
        public const string Search = "search";
        public const string Diagnostics = "diagnostics";
        public const string Stage = "stage";
    }

    public static IReadOnlyList<string> AllCollections { get; } =
    [
        Collections.Setup,
        Collections.Providers,
        Collections.Stores,
        Collections.ConfigSync,
        Collections.Catalog,
        Collections.DataSync,
        Collections.Localization,
        Collections.Markets,
        Collections.Discounts,
        Collections.Orders,
        Collections.DraftOrders,
        Collections.Subscriptions,
        Collections.GiftCards,
        Collections.Customers,
        Collections.Analytics,
        Collections.Proposals
    ];

    public static IReadOnlyList<string> AllSlices { get; } =
    [
        Slices.Read,
        Slices.List,
        Slices.Search,
        Slices.Diagnostics,
        Slices.Stage
    ];

    public static IReadOnlyList<McpToolModeDefinition> AllModes { get; } =
    [
        new(
            "onboarding",
            "Store setup, multi-store discovery, tax/shipping/warehouse configuration, providers, and staged proposal tracking.",
            [Collections.Setup, Collections.Providers, Collections.Stores, Collections.Proposals]),
        new(
            "catalog",
            "Products, variants, bundles, taxonomy, DataSync imports, localization translations, markets/price lists, and proposals.",
            [Collections.Catalog, Collections.DataSync, Collections.Localization, Collections.Markets, Collections.Proposals]),
        new(
            "operations",
            "Orders, B2B draft orders/quotes, subscriptions, gift cards, customers, and proposals.",
            [Collections.Orders, Collections.DraftOrders, Collections.Subscriptions, Collections.GiftCards, Collections.Customers, Collections.Proposals]),
        new(
            "marketing",
            "Discounts, upsells, markets/price lists, customer segments, sales analytics, and proposals.",
            [Collections.Discounts, Collections.Markets, Collections.Customers, Collections.Analytics, Collections.Proposals]),
        new(
            "localization",
            "Umbraco languages, product/collection translations, catalog lookup, markets, and proposals.",
            [Collections.Localization, Collections.Catalog, Collections.Markets, Collections.Proposals]),
        new(
            "devops",
            "Store setup, health checks, providers, multi-store configuration, zero-secret Config Sync export/diff, and proposals.",
            [Collections.Setup, Collections.Providers, Collections.Stores, Collections.ConfigSync, Collections.Proposals]),
        new(
            "readonly",
            "Strips all stage/mutation tools across every authorized collection while keeping read, list, search, and safe diagnostic tools.",
            [],
            ReadOnly: true)
    ];

    private static readonly Dictionary<string, McpToolModeDefinition> ModesByName =
        AllModes.ToDictionary(m => m.Name, StringComparer.OrdinalIgnoreCase);

    public static McpToolModeDefinition? GetMode(string? name) =>
        !string.IsNullOrWhiteSpace(name) && ModesByName.TryGetValue(name.Trim(), out var mode)
            ? mode
            : null;

    public static string DeriveTitle(string toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName))
        {
            return string.Empty;
        }

        var parts = toolName.Split('_', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            var token = parts[i].ToLowerInvariant();
            parts[i] = token switch
            {
                "datasync" => "DataSync",
                "mcp" => "MCP",
                "api" => "API",
                "autofix" => "Auto-Fix",
                _ => char.ToUpperInvariant(token[0]) + token[1..]
            };
        }

        return string.Join(' ', parts);
    }

    public static string DeriveCollection(string toolName, string requiredScope)
    {
        var lower = (toolName ?? string.Empty).Trim().ToLowerInvariant();

        if (lower.Contains("datasync") || lower == "stage_product_import")
        {
            return Collections.DataSync;
        }

        if (lower.Contains("translation") || lower == "list_languages")
        {
            return Collections.Localization;
        }

        if (lower.Contains("market") || lower.Contains("price_list"))
        {
            return Collections.Markets;
        }

        if (lower.Contains("subscription"))
        {
            return Collections.Subscriptions;
        }

        if (lower.Contains("gift_card"))
        {
            return Collections.GiftCards;
        }

        if (lower.Contains("draft_order"))
        {
            return Collections.DraftOrders;
        }

        if (lower.Contains("store_config"))
        {
            return Collections.ConfigSync;
        }

        if (lower == "list_stores")
        {
            return Collections.Stores;
        }

        if (lower.Contains("proposal"))
        {
            return Collections.Proposals;
        }

        return (requiredScope ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            McpScopes.SetupRead or McpScopes.SetupStage => Collections.Setup,
            McpScopes.ProvidersRead or McpScopes.ProvidersStage => Collections.Providers,
            McpScopes.CatalogRead or McpScopes.CatalogStage => Collections.Catalog,
            McpScopes.DiscountsRead or McpScopes.DiscountsStage => Collections.Discounts,
            McpScopes.OrdersRead or McpScopes.OrdersStage => Collections.Orders,
            McpScopes.CustomersRead => Collections.Customers,
            McpScopes.AnalyticsRead => Collections.Analytics,
            _ => Collections.Setup
        };
    }

    public static string DeriveSlice(string toolName, bool isStageTool)
    {
        var lower = (toolName ?? string.Empty).Trim().ToLowerInvariant();
        if (isStageTool ||
            lower.StartsWith("stage_", StringComparison.Ordinal) ||
            lower.StartsWith("patch_", StringComparison.Ordinal) ||
            lower.StartsWith("apply_", StringComparison.Ordinal))
        {
            return Slices.Stage;
        }

        if (lower.StartsWith("search_", StringComparison.Ordinal))
        {
            return Slices.Search;
        }

        if (lower.StartsWith("list_", StringComparison.Ordinal))
        {
            return Slices.List;
        }

        if (lower.StartsWith("run_", StringComparison.Ordinal) ||
            lower.StartsWith("test_", StringComparison.Ordinal) ||
            lower.StartsWith("simulate_", StringComparison.Ordinal) ||
            lower.StartsWith("preview_", StringComparison.Ordinal) ||
            lower == "get_health_check_details" ||
            lower == "get_checkout_payment_preview" ||
            lower == "get_stock_alerts")
        {
            return Slices.Diagnostics;
        }

        return Slices.Read;
    }
}
