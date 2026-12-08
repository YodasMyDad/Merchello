using Merchello.Core.Authorization;

namespace Merchello.Core.Mcp.Security;

/// <summary>
/// Canonical registry of supported MCP scopes and their live Umbraco <see cref="MerchelloPermissions"/> mapping.
/// Deliberately excludes high-risk capabilities (payments:refund, orders:delete, customers:export,
/// customers:erase, catalog:delete, rbac:manage).
/// </summary>
public static class McpScopes
{
    public const string McpRead = "mcp:read";
    public const string SetupRead = "setup:read";
    public const string SetupStage = "setup:stage";
    public const string ProvidersRead = "providers:read";
    public const string ProvidersStage = "providers:stage";
    public const string CatalogRead = "catalog:read";
    public const string CatalogStage = "catalog:stage";
    public const string DiscountsRead = "discounts:read";
    public const string DiscountsStage = "discounts:stage";
    public const string OrdersRead = "orders:read";
    public const string OrdersStage = "orders:stage";
    public const string CustomersRead = "customers:read";
    public const string AnalyticsRead = "analytics:read";

    public static IReadOnlyList<McpScopeDefinition> All { get; } =
    [
        new(
            McpRead,
            "Base MCP handshake and capability discovery.",
            IsWriteScope: false,
            RequiredPermissions: []),
        new(
            SetupRead,
            "Read store setup status, configuration, tax, warehouses, shipping options, emails, webhooks, and health checks.",
            IsWriteScope: false,
            RequiredPermissions: [MerchelloPermissions.Settings.Read]),
        new(
            SetupStage,
            "Stage store setup, store settings, tax, warehouse/shipping, and email configuration proposals for human review.",
            IsWriteScope: true,
            RequiredPermissions: [MerchelloPermissions.Settings.Write]),
        new(
            ProvidersRead,
            "Inspect available and configured providers (with sensitive values masked) and checkout payment preview.",
            IsWriteScope: false,
            RequiredPermissions: [MerchelloPermissions.Settings.Read, MerchelloPermissions.Providers.Manage],
            MatchAnyPermission: true),
        new(
            ProvidersStage,
            "Stage zero-secret provider handoffs and run safe test-mode payment provider diagnostics.",
            IsWriteScope: true,
            RequiredPermissions: [MerchelloPermissions.Providers.Manage]),
        new(
            CatalogRead,
            "Search and inspect products, variants, stock alerts, collections, types, filters, feeds, and DataSync sessions.",
            IsWriteScope: false,
            RequiredPermissions: [MerchelloPermissions.Catalog.Read]),
        new(
            CatalogStage,
            "Stage product imports (DataSync), product edits, bulk catalog updates, and taxonomy proposals for human review.",
            IsWriteScope: true,
            RequiredPermissions: [MerchelloPermissions.Catalog.Write]),
        new(
            DiscountsRead,
            "Inspect discount codes, automatic discounts, and upsell rules.",
            IsWriteScope: false,
            RequiredPermissions: [MerchelloPermissions.Discounts.Read]),
        new(
            DiscountsStage,
            "Stage discount and upsell rule proposals for human review.",
            IsWriteScope: true,
            RequiredPermissions: [MerchelloPermissions.Discounts.Write]),
        new(
            OrdersRead,
            "Search and inspect orders, invoices, and abandoned checkouts (PII-minimized).",
            IsWriteScope: false,
            RequiredPermissions: [MerchelloPermissions.Orders.Read]),
        new(
            OrdersStage,
            "Stage manual draft orders, internal order notes, and Supplier Direct fulfilment releases for human review.",
            IsWriteScope: true,
            RequiredPermissions: [MerchelloPermissions.Orders.Write]),
        new(
            CustomersRead,
            "Search and inspect customer profiles and segments (PII-minimized; excludes bulk exports).",
            IsWriteScope: false,
            RequiredPermissions: [MerchelloPermissions.Customers.Read]),
        new(
            AnalyticsRead,
            "Read sales analytics, KPIs, and dashboard metrics.",
            IsWriteScope: false,
            RequiredPermissions: [MerchelloPermissions.Reports.Read])
    ];

    private static readonly Dictionary<string, McpScopeDefinition> ByName =
        All.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<string> AllNames { get; } = All.Select(s => s.Name).ToArray();

    public static IReadOnlyList<string> ReadOnlyNames { get; } =
        All.Where(s => !s.IsWriteScope).Select(s => s.Name).ToArray();

    public static IReadOnlyList<string> WriteNames { get; } =
        All.Where(s => s.IsWriteScope).Select(s => s.Name).ToArray();

    public static bool IsValid(string? scope) =>
        !string.IsNullOrWhiteSpace(scope) && ByName.ContainsKey(scope.Trim());

    public static bool IsWriteScope(string? scope) =>
        !string.IsNullOrWhiteSpace(scope) &&
        ByName.TryGetValue(scope.Trim(), out var def) &&
        def.IsWriteScope;

    public static McpScopeDefinition? GetDefinition(string? scope) =>
        !string.IsNullOrWhiteSpace(scope) && ByName.TryGetValue(scope.Trim(), out var def)
            ? def
            : null;

    /// <summary>
    /// Returns the Umbraco <see cref="MerchelloPermissions"/> verbs associated with the given MCP scope.
    /// Empty for <see cref="McpRead"/> (which requires only <see cref="Constants.Sections.Merchello"/> access).
    /// </summary>
    public static IReadOnlyList<string> MapScopeToRequiredPermissions(string scope) =>
        GetDefinition(scope)?.RequiredPermissions ?? [];

    /// <summary>
    /// Evaluates whether an Umbraco user with the supplied section access and live permissions can hold/grant
    /// <paramref name="scope"/>.
    /// </summary>
    public static bool CanUserHoldScope(
        string scope,
        bool hasMerchelloSectionAccess,
        IReadOnlySet<string> livePermissions)
    {
        if (!hasMerchelloSectionAccess)
        {
            return false;
        }

        var definition = GetDefinition(scope);
        if (definition == null)
        {
            return false;
        }

        if (definition.RequiredPermissions.Count == 0)
        {
            return true;
        }

        return definition.MatchAnyPermission
            ? definition.RequiredPermissions.Any(livePermissions.Contains)
            : definition.RequiredPermissions.All(livePermissions.Contains);
    }

    /// <summary>
    /// Normalizes a space-separated or collection scope input into canonical distinct scope names,
    /// returning any unknown scopes separately.
    /// </summary>
    public static (IReadOnlyList<string> ValidScopes, IReadOnlyList<string> InvalidScopes) ParseAndValidate(
        IEnumerable<string>? rawScopes)
    {
        var valid = new List<string>();
        var invalid = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (rawScopes == null)
        {
            return (valid, invalid);
        }

        foreach (var raw in rawScopes)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            foreach (var part in raw.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!seen.Add(part))
                {
                    continue;
                }

                var def = GetDefinition(part);
                if (def != null)
                {
                    valid.Add(def.Name);
                }
                else
                {
                    invalid.Add(part);
                }
            }
        }

        return (valid, invalid);
    }
}
