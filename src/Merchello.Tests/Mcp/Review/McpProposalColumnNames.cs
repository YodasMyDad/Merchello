namespace Merchello.Tests.Mcp.Review;

/// <summary>
/// How columns appear in the list of changes when they have another name there, and the columns whose value follows from
/// the listed ones. Every entry in <see cref="Derived"/> is a value the reviewer is not told, so each needs a reason.
/// </summary>
internal static class McpProposalColumnNames
{
    private static readonly Dictionary<string, string[]> OtherNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["merchelloOrders.Status"] = ["FulfilmentSubmission"],
        ["merchelloProducts.BundleFulfilmentMode"] = ["FulfilmentMode"],
        ["merchelloProductWarehouse.Stock"] = ["Stock", "InitialStock", "StockAdded"],
        ["merchelloStores.DefaultWarehouseId"] = ["DefaultWarehouse"],
        ["merchelloInvoices.BillingName"] = ["Name"],
        ["merchelloInvoices.BillingCountryCode"] = ["CountryCode"],
        ["merchelloInvoices.ShippingCountryCode"] = ["CountryCode"],
        ["merchelloInvoices.SubTotal"] = ["EstimatedTotal"],
        ["merchelloInvoices.AdjustedSubTotal"] = ["EstimatedTotal"],
        ["merchelloInvoices.Tax"] = ["EstimatedTotal"],
        ["merchelloInvoices.Total"] = ["EstimatedTotal"],
        ["merchelloInvoices.CurrencyCode"] = ["EstimatedTotal"],
        ["merchelloLineItems.Amount"] = ["Price"],
        ["merchelloGiftCards.CurrentBalance"] = ["InitialBalance"],
        ["merchelloGiftCardTransactions.Amount"] = ["InitialBalance"],
        ["merchelloGiftCardTransactions.BalanceAfter"] = ["InitialBalance"]
    };

    private static readonly HashSet<string> Derived = new(StringComparer.OrdinalIgnoreCase)
    {
        // Made from the listed name, or the next number
        "merchelloProductTypes.Alias",
        "merchelloProductCollections.Slug",
        "merchelloPriceLists.Alias",
        "merchelloMarkets.Alias",
        "merchelloProductRoots.RootUrl",
        "merchelloProducts.Url",
        "merchelloGiftCards.Code",
        "merchelloDraftOrders.DraftNumber",
        "merchelloInvoices.InvoiceNumber",

        // The only state a new record can start in
        "merchelloProductCollections.CollectionType",
        "merchelloProductCollections.DefaultSortOrder",
        "merchelloProductCollections.RuleMatchMode",
        "merchelloProducts.ShippingRestrictionMode",
        "merchelloProducts.BundleFulfilmentMode",
        "merchelloShippingOptions.IsEnabled",
        "merchelloShippingOptions.ProviderKey",
        "merchelloDiscounts.RewardType",
        "merchelloDraftOrders.Status",
        "merchelloCustomers.MarketingOptInLevel",
        "merchelloLineItems.LineItemType",
        "merchelloOrders.Status",
        "merchelloOrders.FulfillmentType",

        // Used only together with the store's own email text, which a proposal cannot set
        "merchelloEmailConfigurations.IncludeOrderSummary",

        // The moment of approval, when no start date is listed
        "merchelloDiscounts.StartsAt",
        "merchelloUpsellRules.StartsAt",
        "merchelloGiftCards.ActivationDate",

        // The internal key of a variant: the ids of its listed option values
        "merchelloProducts.VariantOptionsKey",

        // The position after the existing ones
        "merchelloProductRootCollections.SortOrder",
        "merchelloProviderConfigurations.SortOrder",
        "merchelloProductFilters.SortOrder",

        // Follows from ActivateImmediately, which is listed
        "merchelloGiftCards.Status",
        "merchelloGiftCardTransactions.TransactionType",
        "merchelloGiftCardTransactions.Description",

        // The currency of the store, for reports
        "merchelloDraftOrders.StoreCurrencyCode",

        // Calculated from the listed lines, tax group, currency and address. The note on the line names the warehouse.
        "merchelloDraftOrderLineItems.TaxRate",
        "merchelloDraftOrderLineItems.WarehouseId",
        "merchelloDraftOrders.CurrencySymbol",
        "merchelloDraftOrders.SubTotal",
        "merchelloDraftOrders.Tax",
        "merchelloDraftOrders.Total",

        // What the tax of the draft order was calculated for: the address and the shipping tax of the store
        "merchelloDraftOrders.ExtendedData.CountryCode",
        "merchelloDraftOrders.ExtendedData.RegionCode",
        "merchelloDraftOrders.ExtendedData.ShippingPricesIncludeTax",
        "merchelloDraftOrders.ExtendedData.ShippingTaxRate",

        // Where the tax and the rate of a line came from. The warning of the save tells staff when it is an estimate.
        "merchelloDraftOrders.ExtendedData.IsTaxEstimated",
        "merchelloDraftOrders.ExtendedData.IsTaxUnknown",
        "merchelloDraftOrderLineItems.ExtendedData.TaxRateSource",
        "merchelloDraftOrderLineItems.ExtendedData.TypedTaxRate",
        "merchelloInvoices.CurrencySymbol",

        // From the listed tax group
        "merchelloLineItems.IsTaxable",
        "merchelloLineItems.TaxRate",

        // Stored as a number, listed by its name
        "merchelloShippingOptions.PostcodeRulesJson.Action",

        // The hand-over of an order to its supplier. The one listed row says that this happens.
        "merchelloOrders.ExtendedData.Fulfilment:SeenBeforeSent",
        "merchelloOrders.ExtendedData.Fulfilment:SupplierEmail",
        "merchelloOrders.ExtendedData.Fulfilment:DeliveryMethod",
        "merchelloOrders.FulfilmentProviderConfigurationId",
        "merchelloOrders.FulfilmentProviderReference",
        "merchelloOrders.FulfilmentSubmittedAt",
        "merchelloShipments.Address",
        "merchelloShipments.LineItems",
        "merchelloShipments.ShipmentType",
        "merchelloShipments.Status",
        "merchelloShipments.WarehouseId",

        // Where the order came from, for reports and the timeline. A warning says which warehouse and shipping option it gets.
        "merchelloInvoices.Channel",
        "merchelloInvoices.Source",
        "merchelloOrders.ShippingOptionId",
        "merchelloOrders.WarehouseId",

        // The new order that the listed line belongs to
        "merchelloLineItems.OrderId",

        // The note on the warehouse says that the contact details of the store are copied. The country follows from its code.
        "merchelloWarehouses.Address.Company",
        "merchelloWarehouses.Address.Email",
        "merchelloWarehouses.Address.Phone",
        "merchelloWarehouses.Address.Country",

        // SetupCompleted is listed
        "merchelloStores.SetupCompletedUtc",

        // Made by the site itself with the first order
        "merchelloStores.OrderStatusSigningSecret"
    };

    public static IReadOnlyList<string> ShownAs(DatabaseChange change) =>
        OtherNames.GetValueOrDefault($"{change.Table}.{change.Column}") ?? [];

    // The site's own notes on an order. A note of a person has to be listed.
    private static readonly string[] SiteNotes =
    [
        "Manual order created", "Order status changed from Pending to Processing", "Shipment created with", "Supplier order queued via"
    ];

    // The order in the list of warehouses, which the note on that list explains
    private const string WarehousePriority = "merchelloProductRootWarehouse.PriorityOrder";

    // An existing value that changes is never derived: the reviewer has to see what is lost.
    public static bool IsDerived(DatabaseChange change) =>
        $"{change.Table}.{change.Column}" is var name &&
        (name == WarehousePriority ||
         (name == "merchelloInvoices.Notes.Description" && SiteNotes.Any(n => change.NewText?.StartsWith(n, StringComparison.Ordinal) == true)) ||
         (Derived.Contains(name) && (change.Kind == "insert" || change.OldText is null or "")));
}
