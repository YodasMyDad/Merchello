namespace Merchello.AI.Constants;

/// <summary>
/// Constants for the Umbraco.AI integration in Merchello.
/// </summary>
public static class MerchelloAIConstants
{
    public const string ToolDomain = "Merchello";

    public const string KnowledgeSetId = "merchello";

    /// <summary>
    /// Tool scope IDs matching frontend localization keys (<c>uaiToolScope_{id}Label</c> / <c>Description</c>).
    /// </summary>
    public static class ToolScopes
    {
        public const string CatalogRead = "merchello-catalog-read";
        public const string OrdersRead = "merchello-orders-read";
        public const string CustomersRead = "merchello-customers-read";
        public const string AnalyticsRead = "merchello-analytics-read";
        public const string DiscountsRead = "merchello-discounts-read";
    }

    /// <summary>
    /// Tool IDs using the <c>merchello_</c> prefix convention.
    /// </summary>
    public static class Tools
    {
        public const string GetStoreOverview = "merchello_get_store_overview";
        public const string GetSalesAnalytics = "merchello_get_sales_analytics";
        public const string SearchProducts = "merchello_search_products";
        public const string GetProduct = "merchello_get_product";
        public const string GetStockAlerts = "merchello_get_stock_alerts";
        public const string SearchOrders = "merchello_search_orders";
        public const string GetOrder = "merchello_get_order";
        public const string SearchCustomers = "merchello_search_customers";
        public const string GetCustomer = "merchello_get_customer";
        public const string GetDiscounts = "merchello_get_discounts";
        public const string GetAbandonedCheckouts = "merchello_get_abandoned_checkouts";
    }
}
