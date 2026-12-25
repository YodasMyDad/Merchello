using Merchello.Core.ApiKeys.Security;
using Merchello.Core.Authorization;
using Microsoft.AspNetCore.Authorization;
using OpenIddict.Validation.AspNetCore;

namespace Merchello.Authorization;

/// <summary>
/// Authorization policy names and registration for Merchello backoffice endpoints.
/// Mirrors Umbraco CMS and Umbraco.AI section authorization conventions while extending them
/// with granular role-based policies backed by Umbraco User Group permissions.
/// </summary>
public static class MerchelloAuthorizationPolicies
{
    /// <summary>
    /// Requires an authenticated backoffice user with access to <c>Merchello.Section</c>.
    /// Preserved unchanged for backwards compatibility and shared shell/reference endpoints.
    /// </summary>
    public const string SectionAccessMerchello = nameof(SectionAccessMerchello);

    // =====================================================
    // Primary Granular Capability Policies
    // =====================================================

    public const string CatalogRead = nameof(CatalogRead);
    public const string CatalogWrite = nameof(CatalogWrite);
    public const string CatalogDelete = nameof(CatalogDelete);

    public const string OrdersRead = nameof(OrdersRead);
    public const string OrdersWrite = nameof(OrdersWrite);
    public const string OrdersFulfil = nameof(OrdersFulfil);
    public const string OrdersDelete = nameof(OrdersDelete);

    public const string PaymentsRefund = nameof(PaymentsRefund);

    public const string DiscountsRead = nameof(DiscountsRead);
    public const string DiscountsWrite = nameof(DiscountsWrite);

    public const string GiftCardsManage = nameof(GiftCardsManage);
    public const string GiftCardsViewCodes = nameof(GiftCardsViewCodes);

    public const string CustomersRead = nameof(CustomersRead);
    public const string CustomersWrite = nameof(CustomersWrite);
    public const string CustomersExport = nameof(CustomersExport);
    public const string CustomersErase = nameof(CustomersErase);

    public const string ReportsRead = nameof(ReportsRead);

    public const string SettingsRead = nameof(SettingsRead);
    public const string SettingsWrite = nameof(SettingsWrite);

    public const string ProvidersManage = nameof(ProvidersManage);

    public const string ReviewsRead = nameof(ReviewsRead);
    public const string ReviewsWrite = nameof(ReviewsWrite);

    // =====================================================
    // Composite Cross-Domain Policies (AND / OR)
    // =====================================================

    /// <summary>
    /// Requires BOTH <c>Merchello.Orders.Read</c> AND <c>Merchello.Customers.Export</c>
    /// because order CSV exports contain customer PII (<c>BillingName</c>).
    /// </summary>
    public const string OrdersExport = nameof(OrdersExport);

    /// <summary>
    /// Requires BOTH <c>Merchello.Settings.Read</c> AND <c>Merchello.Customers.Export</c>
    /// because compliance audit trail exports can include customer emails and actor IP addresses.
    /// </summary>
    public const string AuditExport = nameof(AuditExport);

    public const string CatalogReadOrOrdersRead = nameof(CatalogReadOrOrdersRead);
    public const string OrdersReadOrReportsRead = nameof(OrdersReadOrReportsRead);
    public const string OrdersReadOrCustomersRead = nameof(OrdersReadOrCustomersRead);
    public const string OrdersWriteOrCustomersRead = nameof(OrdersWriteOrCustomersRead);
    public const string DiscountsReadOrReportsRead = nameof(DiscountsReadOrReportsRead);
    public const string CustomersReadOrDiscountsWrite = nameof(CustomersReadOrDiscountsWrite);
    public const string CustomersReadOrDiscountsWriteOrCatalogRead = nameof(CustomersReadOrDiscountsWriteOrCatalogRead);
    public const string SettingsReadOrProvidersManage = nameof(SettingsReadOrProvidersManage);
    public const string SettingsReadOrSettingsWriteOrProvidersManage = nameof(SettingsReadOrSettingsWriteOrProvidersManage);
    public const string SettingsReadOrCatalogReadOrOrdersRead = nameof(SettingsReadOrCatalogReadOrOrdersRead);
    public const string SettingsWriteOrCatalogWrite = nameof(SettingsWriteOrCatalogWrite);
    public const string ReportsReadOrSettingsRead = nameof(ReportsReadOrSettingsRead);

    /// <summary>
    /// Requires <c>Merchello.Section</c> access plus read permission for at least one searchable backoffice
    /// entity domain (Catalog, Orders, Customers, or Discounts). Exact per-domain filtering is enforced
    /// inside <c>BackofficeSearchApiController</c>.
    /// </summary>
    public const string BackofficeGlobalSearch = nameof(BackofficeGlobalSearch);

    /// <summary>
    /// Requires <c>Merchello.Section</c> access plus at least one Merchello granular capability verb.
    /// Used for MCP OAuth consent and proposal endpoints that enforce exact per-scope/per-proposal
    /// permissions against the authorizing user inside the service layer.
    /// </summary>
    public const string AnyMerchelloCapability = nameof(AnyMerchelloCapability);

    internal static void Register(AuthorizationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        // Base section access policy (supports Umbraco Backoffice OpenIddict and scoped M2M Admin API keys)
        options.AddPolicy(SectionAccessMerchello, policy =>
        {
            AddBackOfficeAuthenticationSchemes(policy);
            policy.Requirements.Add(new MerchelloSectionRequirement());
        });

        // Primary capability policies
        AddPermissionPolicy(options, CatalogRead, MerchelloPermissions.Catalog.Read);
        AddPermissionPolicy(options, CatalogWrite, MerchelloPermissions.Catalog.Write);
        AddPermissionPolicy(options, CatalogDelete, MerchelloPermissions.Catalog.Delete);

        AddPermissionPolicy(options, OrdersRead, MerchelloPermissions.Orders.Read);
        AddPermissionPolicy(options, OrdersWrite, MerchelloPermissions.Orders.Write);
        AddPermissionPolicy(options, OrdersFulfil, MerchelloPermissions.Orders.Fulfil);
        AddPermissionPolicy(options, OrdersDelete, MerchelloPermissions.Orders.Delete);

        AddPermissionPolicy(options, PaymentsRefund, MerchelloPermissions.Payments.Refund);

        AddPermissionPolicy(options, DiscountsRead, MerchelloPermissions.Discounts.Read);
        AddPermissionPolicy(options, DiscountsWrite, MerchelloPermissions.Discounts.Write);

        AddPermissionPolicy(options, GiftCardsManage, MerchelloPermissions.GiftCards.Manage);
        AddPermissionPolicy(options, GiftCardsViewCodes, MerchelloPermissions.GiftCards.ViewCodes);

        AddPermissionPolicy(options, CustomersRead, MerchelloPermissions.Customers.Read);
        AddPermissionPolicy(options, CustomersWrite, MerchelloPermissions.Customers.Write);
        AddPermissionPolicy(options, CustomersExport, MerchelloPermissions.Customers.Export);
        AddPermissionPolicy(options, CustomersErase, MerchelloPermissions.Customers.Erase);

        AddPermissionPolicy(options, ReportsRead, MerchelloPermissions.Reports.Read);

        AddPermissionPolicy(options, SettingsRead, MerchelloPermissions.Settings.Read);
        AddPermissionPolicy(options, SettingsWrite, MerchelloPermissions.Settings.Write);

        AddPermissionPolicy(options, ProvidersManage, MerchelloPermissions.Providers.Manage);

        AddPermissionPolicy(options, ReviewsRead, MerchelloPermissions.Reviews.Read);
        AddPermissionPolicy(options, ReviewsWrite, MerchelloPermissions.Reviews.Write);

        // Composite AND policies
        AddCompositePolicy(
            options,
            OrdersExport,
            [MerchelloPermissions.Orders.Read, MerchelloPermissions.Customers.Export],
            requireAll: true);

        AddCompositePolicy(
            options,
            AuditExport,
            [MerchelloPermissions.Settings.Read, MerchelloPermissions.Customers.Export],
            requireAll: true);

        // Composite OR policies for shared cross-domain pickers & lookups
        AddCompositePolicy(
            options,
            CatalogReadOrOrdersRead,
            [MerchelloPermissions.Catalog.Read, MerchelloPermissions.Orders.Read],
            requireAll: false);

        AddCompositePolicy(
            options,
            OrdersReadOrReportsRead,
            [MerchelloPermissions.Orders.Read, MerchelloPermissions.Reports.Read],
            requireAll: false);

        AddCompositePolicy(
            options,
            OrdersReadOrCustomersRead,
            [MerchelloPermissions.Orders.Read, MerchelloPermissions.Customers.Read],
            requireAll: false);

        AddCompositePolicy(
            options,
            OrdersWriteOrCustomersRead,
            [MerchelloPermissions.Orders.Write, MerchelloPermissions.Customers.Read],
            requireAll: false);

        AddCompositePolicy(
            options,
            DiscountsReadOrReportsRead,
            [MerchelloPermissions.Discounts.Read, MerchelloPermissions.Reports.Read],
            requireAll: false);

        AddCompositePolicy(
            options,
            CustomersReadOrDiscountsWrite,
            [MerchelloPermissions.Customers.Read, MerchelloPermissions.Discounts.Write],
            requireAll: false);

        AddCompositePolicy(
            options,
            CustomersReadOrDiscountsWriteOrCatalogRead,
            [MerchelloPermissions.Customers.Read, MerchelloPermissions.Discounts.Write, MerchelloPermissions.Catalog.Read],
            requireAll: false);

        AddCompositePolicy(
            options,
            SettingsReadOrProvidersManage,
            [MerchelloPermissions.Settings.Read, MerchelloPermissions.Providers.Manage],
            requireAll: false);

        AddCompositePolicy(
            options,
            SettingsReadOrSettingsWriteOrProvidersManage,
            [MerchelloPermissions.Settings.Read, MerchelloPermissions.Settings.Write, MerchelloPermissions.Providers.Manage],
            requireAll: false);

        AddCompositePolicy(
            options,
            SettingsReadOrCatalogReadOrOrdersRead,
            [MerchelloPermissions.Settings.Read, MerchelloPermissions.Catalog.Read, MerchelloPermissions.Orders.Read],
            requireAll: false);

        AddCompositePolicy(
            options,
            SettingsWriteOrCatalogWrite,
            [MerchelloPermissions.Settings.Write, MerchelloPermissions.Catalog.Write],
            requireAll: false);

        AddCompositePolicy(
            options,
            ReportsReadOrSettingsRead,
            [MerchelloPermissions.Reports.Read, MerchelloPermissions.Settings.Read],
            requireAll: false);

        AddCompositePolicy(
            options,
            BackofficeGlobalSearch,
            [
                MerchelloPermissions.Catalog.Read,
                MerchelloPermissions.Orders.Read,
                MerchelloPermissions.Customers.Read,
                MerchelloPermissions.Discounts.Read
            ],
            requireAll: false);

        AddCompositePolicy(
            options,
            AnyMerchelloCapability,
            MerchelloPermissions.All,
            requireAll: false);
    }

    private static void AddPermissionPolicy(AuthorizationOptions options, string policyName, string permission) =>
        AddCompositePolicy(options, policyName, [permission], requireAll: true);

    private static void AddCompositePolicy(
        AuthorizationOptions options,
        string policyName,
        IReadOnlyList<string> permissions,
        bool requireAll)
    {
        options.AddPolicy(policyName, policy =>
        {
            AddBackOfficeAuthenticationSchemes(policy);
            policy.Requirements.Add(new MerchelloPermissionRequirement(permissions, requireAll));
        });
    }

    private static void AddBackOfficeAuthenticationSchemes(AuthorizationPolicyBuilder policy) =>
        policy.AddAuthenticationSchemes(
            OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme,
            Umbraco.Cms.Core.Constants.Security.BackOfficeAuthenticationType,
            CommerceApiKeyAuthenticationDefaults.AuthenticationScheme);
}
