namespace Merchello.AI.Constants;

/// <summary>
/// Constants for the Umbraco.AI integration in Merchello.
/// </summary>
public static class MerchelloAIConstants
{
    public const string ToolDomain = "Merchello";

    public const string KnowledgeSetId = "merchello";

    /// <summary>
    /// Tool scope IDs matching frontend localization keys (<c>uaiToolScope_{camelCaseId}Label</c> / <c>Description</c>).
    /// Umbraco.AI converts kebab-case IDs (e.g. <c>merchello-catalog-read</c>) to camelCase
    /// (<c>merchelloCatalogRead</c>) before looking up localization terms.
    /// </summary>
    public static class ToolScopes
    {
        public const string CatalogRead = "merchello-catalog-read";
        public const string OrdersRead = "merchello-orders-read";
        public const string CustomersRead = "merchello-customers-read";
        public const string AnalyticsRead = "merchello-analytics-read";
        public const string DiscountsRead = "merchello-discounts-read";
        public const string SetupRead = "merchello-setup-read";
        public const string SetupStage = "merchello-setup-stage";
    }

    /// <summary>
    /// Native Umbraco.AI Context Resource Type IDs for grounding AI prompts and Copilot with live Merchello data.
    /// </summary>
    public static class ContextResourceTypes
    {
        public const string MerchelloStore = "merchello-store";
        public const string MerchelloProduct = "merchello-product";
        public const string MerchelloCollection = "merchello-collection";
    }

    /// <summary>
    /// Backoffice Property Editor UI aliases used by Merchello AI Context Resource Type settings forms.
    /// Registered passively by <c>src/Merchello/Client</c> with zero npm dependency on Umbraco.AI.
    /// </summary>
    public static class EditorUiAliases
    {
        public const string StorePicker = "Merchello.PropertyEditorUi.StorePicker";
        public const string ProductRootPicker = "Merchello.PropertyEditorUi.ProductRootPicker";
        public const string CollectionPicker = "Merchello.PropertyEditorUi.CollectionPicker";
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
        public const string GetSetupStatus = "merchello_get_setup_status";
        public const string GetHealthChecks = "merchello_get_health_checks";
        public const string GetProvidersOverview = "merchello_get_providers_overview";
        public const string GetDataSyncOverview = "merchello_get_datasync_overview";
        public const string StageStoreSetup = "merchello_stage_store_setup";
        public const string StageProductImport = "merchello_stage_product_import";
        public const string StageProviderHandoff = "merchello_stage_provider_handoff";
        public const string GetGiftCard = "merchello_get_gift_card";
        public const string SearchGiftCards = "merchello_search_gift_cards";
        public const string GetDraftOrder = "merchello_get_draft_order";
        public const string SearchDraftOrders = "merchello_search_draft_orders";
        public const string ListStores = "merchello_list_stores";
        public const string ListMarkets = "merchello_list_markets";
        public const string SearchSubscriptions = "merchello_search_subscriptions";
        public const string GetSubscription = "merchello_get_subscription";
        public const string SearchReturns = "merchello_search_returns";
        public const string GetReturn = "merchello_get_return";
    }
}
