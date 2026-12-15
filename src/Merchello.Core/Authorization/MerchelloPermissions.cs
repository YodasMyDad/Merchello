namespace Merchello.Core.Authorization;

/// <summary>
/// Canonical Merchello granular permission verbs stored in Umbraco User Groups
/// (<c>umbracoUserGroup2Permission</c>) and evaluated by <c>IMerchelloPermissionEvaluator</c>.
/// Naming follows Umbraco's <c>{Product}.{Domain}.{Action}</c> convention.
/// </summary>
public static class MerchelloPermissions
{
    /// <summary>
    /// Prefix shared by all Merchello granular permission verbs.
    /// </summary>
    public const string Prefix = "Merchello.";

    /// <summary>
    /// Entity type identifier registered with Umbraco's <c>entityUserPermission</c> and
    /// <c>userGranularPermission</c> backoffice extensions.
    /// </summary>
    public const string EntityType = "merchello";

    public static class Catalog
    {
        public const string Read = "Merchello.Catalog.Read";
        public const string Write = "Merchello.Catalog.Write";
        public const string Delete = "Merchello.Catalog.Delete";
    }

    public static class Orders
    {
        public const string Read = "Merchello.Orders.Read";
        public const string Write = "Merchello.Orders.Write";
        public const string Fulfil = "Merchello.Orders.Fulfil";
        public const string Delete = "Merchello.Orders.Delete";
    }

    public static class Payments
    {
        public const string Refund = "Merchello.Payments.Refund";
    }

    public static class Discounts
    {
        public const string Read = "Merchello.Discounts.Read";
        public const string Write = "Merchello.Discounts.Write";
    }

    public static class Customers
    {
        public const string Read = "Merchello.Customers.Read";
        public const string Write = "Merchello.Customers.Write";
        public const string Export = "Merchello.Customers.Export";
        public const string Erase = "Merchello.Customers.Erase";
    }

    public static class Reports
    {
        public const string Read = "Merchello.Reports.Read";
    }

    public static class Settings
    {
        public const string Read = "Merchello.Settings.Read";
        public const string Write = "Merchello.Settings.Write";
    }

    public static class Providers
    {
        public const string Manage = "Merchello.Providers.Manage";
    }

    public static class Reviews
    {
        public const string Read = "Merchello.Reviews.Read";
        public const string Write = "Merchello.Reviews.Write";
    }

    /// <summary>
    /// Complete ordered set of all 20 Merchello capability permission verbs.
    /// </summary>
    public static IReadOnlyList<string> All { get; } =
    [
        Catalog.Read,
        Catalog.Write,
        Catalog.Delete,
        Orders.Read,
        Orders.Write,
        Orders.Fulfil,
        Orders.Delete,
        Payments.Refund,
        Discounts.Read,
        Discounts.Write,
        Customers.Read,
        Customers.Write,
        Customers.Export,
        Customers.Erase,
        Reports.Read,
        Settings.Read,
        Settings.Write,
        Providers.Manage,
        Reviews.Read,
        Reviews.Write
    ];

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="permission"/> is a Merchello permission verb.
    /// </summary>
    public static bool IsMerchelloPermission(string? permission) =>
        !string.IsNullOrWhiteSpace(permission) &&
        permission.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);
}
