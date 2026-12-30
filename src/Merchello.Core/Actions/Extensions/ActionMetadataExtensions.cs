using Merchello.Core.Actions.Models;
using Merchello.Core.Authorization;

namespace Merchello.Core.Actions.Extensions;

public static class ActionMetadataExtensions
{
    /// <summary>
    /// The permission that is needed to run the action: its own, or else the one of the page it is on. The Backoffice and
    /// automations both ask for it.
    /// </summary>
    public static string GetRequiredPermission(this ActionMetadata metadata) =>
        !string.IsNullOrWhiteSpace(metadata.RequiredPermission)
            ? metadata.RequiredPermission
            : GetDefaultPermission(metadata.Category, metadata.Behavior);

    private static string GetDefaultPermission(ActionCategory category, ActionBehavior behavior) =>
        (category, behavior) switch
        {
            (ActionCategory.Customer, ActionBehavior.Download) => MerchelloPermissions.Customers.Export,
            (ActionCategory.Customer, ActionBehavior.Sidebar) => MerchelloPermissions.Customers.Read,
            (ActionCategory.Customer, _) => MerchelloPermissions.Customers.Write,
            (ActionCategory.Order or ActionCategory.Invoice, ActionBehavior.Download or ActionBehavior.Sidebar) => MerchelloPermissions.Orders.Read,
            (ActionCategory.Order or ActionCategory.Invoice, _) => MerchelloPermissions.Orders.Write,
            (ActionCategory.Product or ActionCategory.ProductRoot, ActionBehavior.Download or ActionBehavior.Sidebar) => MerchelloPermissions.Catalog.Read,
            (ActionCategory.Product or ActionCategory.ProductRoot, _) => MerchelloPermissions.Catalog.Write,
            (ActionCategory.Warehouse or ActionCategory.Supplier, ActionBehavior.Download or ActionBehavior.Sidebar) => MerchelloPermissions.Settings.Read,
            _ => MerchelloPermissions.Settings.Write
        };
}
