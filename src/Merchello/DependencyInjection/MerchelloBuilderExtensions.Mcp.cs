using Merchello.Core.Mcp.Factories;
using Merchello.Core.Mcp.Prompts;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Mcp.Proposals.Handlers;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Resources;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Mcp.Tools.Read;
using Merchello.Core.Mcp.Tools.Stage;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core.DependencyInjection;

namespace Merchello.DependencyInjection;

internal static partial class MerchelloBuilderExtensions
{
    internal static IUmbracoBuilder AddMerchelloMcp(this IUmbracoBuilder builder)
    {
        // Factories (Singletons)
        builder.Services.AddSingleton<McpOAuthClientFactory>();
        builder.Services.AddSingleton<McpOAuthAuthorizeRequestFactory>();
        builder.Services.AddSingleton<McpOAuthAuthorizationCodeFactory>();
        builder.Services.AddSingleton<McpOAuthGrantFactory>();
        builder.Services.AddSingleton<McpApiKeyFactory>();
        builder.Services.AddSingleton<McpActionProposalFactory>();

        // Core Services & Protocol Dispatcher
        builder.Services.AddSingleton<IMcpIpHasher, McpIpHasher>();
        builder.Services.AddScoped<IMcpAuditService, McpAuditService>();
        builder.Services.AddScoped<IMcpApiKeyService, McpApiKeyService>();
        builder.Services.AddScoped<IMcpOAuthService, McpOAuthService>();
        builder.Services.AddScoped<IMcpRequestAuthenticator, McpRequestAuthenticator>();
        builder.Services.AddScoped<IMcpOverviewService, McpOverviewService>();
        builder.Services.AddScoped<IMcpMaintenanceService, McpMaintenanceService>();
        builder.Services.AddScoped<IMcpProviderInspectorService, McpProviderInspectorService>();
        builder.Services.AddScoped<IMcpProposalService, McpProposalService>();
        builder.Services.AddSingleton<IMcpPromptProvider, McpPromptProvider>();
        builder.Services.AddScoped<IMcpResourceProvider, McpResourceProvider>();
        builder.Services.AddScoped<IMcpToolRegistry, McpToolRegistry>();
        builder.Services.AddScoped<IMcpJsonRpcDispatcher, McpJsonRpcDispatcher>();

        // Phase 3: Read-Only & Diagnostic Tools
        // Setup, Settings & Health
        builder.Services.AddScoped<IMcpTool, GetSetupStatusMcpTool>();
        builder.Services.AddScoped<IMcpTool, GetStoreSettingsMcpTool>();
        builder.Services.AddScoped<IMcpTool, ListHealthChecksMcpTool>();
        builder.Services.AddScoped<IMcpTool, RunHealthCheckMcpTool>();
        builder.Services.AddScoped<IMcpTool, GetHealthCheckDetailsMcpTool>();
        builder.Services.AddScoped<IMcpTool, GetCountriesAndCurrenciesMcpTool>();

        // Providers & Safe Diagnostics
        builder.Services.AddScoped<IMcpTool, ListAvailableProvidersMcpTool>();
        builder.Services.AddScoped<IMcpTool, ListConfiguredProvidersMcpTool>();
        builder.Services.AddScoped<IMcpTool, GetProviderConfigurationFieldsMcpTool>();
        builder.Services.AddScoped<IMcpTool, GetCheckoutPaymentPreviewMcpTool>();
        builder.Services.AddScoped<IMcpTool, TestPaymentProviderMcpTool>();
        builder.Services.AddScoped<IMcpTool, SimulatePaymentWebhookMcpTool>();

        // Catalog, Inventory & Feeds
        builder.Services.AddScoped<IMcpTool, SearchProductsMcpTool>();
        builder.Services.AddScoped<IMcpTool, GetProductMcpTool>();
        builder.Services.AddScoped<IMcpTool, GetStockAlertsMcpTool>();
        builder.Services.AddScoped<IMcpTool, ListProductTypesMcpTool>();
        builder.Services.AddScoped<IMcpTool, ListCollectionsMcpTool>();
        builder.Services.AddScoped<IMcpTool, ListFilterGroupsMcpTool>();
        builder.Services.AddScoped<IMcpTool, ListProductFeedsMcpTool>();

        // DataSync / Imports
        builder.Services.AddScoped<IMcpTool, GetDataSyncOverviewMcpTool>();
        builder.Services.AddScoped<IMcpTool, ListDataSyncAdaptersMcpTool>();
        builder.Services.AddScoped<IMcpTool, GetDataSyncSessionMcpTool>();
        builder.Services.AddScoped<IMcpTool, GetDataSyncSessionGridMcpTool>();
        builder.Services.AddScoped<IMcpTool, ListDataSyncRunsMcpTool>();
        builder.Services.AddScoped<IMcpTool, GetDataSyncRunIssuesMcpTool>();

        // Tax, Warehouses, Suppliers & Shipping
        builder.Services.AddScoped<IMcpTool, ListTaxGroupsMcpTool>();
        builder.Services.AddScoped<IMcpTool, ListShippingTaxOverridesMcpTool>();
        builder.Services.AddScoped<IMcpTool, ListWarehousesMcpTool>();
        builder.Services.AddScoped<IMcpTool, ListSuppliersMcpTool>();
        builder.Services.AddScoped<IMcpTool, ListShippingOptionsMcpTool>();

        // Analytics, Orders, Customers, Discounts, Upsells, Emails & Webhooks
        builder.Services.AddScoped<IMcpTool, GetSalesAnalyticsMcpTool>();
        builder.Services.AddScoped<IMcpTool, GetDashboardStatsMcpTool>();
        builder.Services.AddScoped<IMcpTool, SearchOrdersMcpTool>();
        builder.Services.AddScoped<IMcpTool, GetOrderMcpTool>();
        builder.Services.AddScoped<IMcpTool, GetAbandonedCheckoutsMcpTool>();
        builder.Services.AddScoped<IMcpTool, SearchCustomersMcpTool>();
        builder.Services.AddScoped<IMcpTool, GetCustomerMcpTool>();
        builder.Services.AddScoped<IMcpTool, ListCustomerSegmentsMcpTool>();
        builder.Services.AddScoped<IMcpTool, ListDiscountsMcpTool>();
        builder.Services.AddScoped<IMcpTool, ListUpsellsMcpTool>();
        builder.Services.AddScoped<IMcpTool, ListEmailConfigurationsMcpTool>();
        builder.Services.AddScoped<IMcpTool, ListEmailTopicsAndTemplatesMcpTool>();
        builder.Services.AddScoped<IMcpTool, ListWebhooksMcpTool>();

        // Multi-Store, Introspection, Proposals, Markets, Localization, Bundles, Subscriptions, Gift Cards, Draft Orders & Config Sync
        builder.Services.AddScoped<IMcpTool, ListStoresMcpTool>();
        builder.Services.AddScoped<IMcpTool, ListToolCollectionsMcpTool>();
        builder.Services.AddScoped<IMcpTool, ListProposalsMcpTool>();
        builder.Services.AddScoped<IMcpTool, GetProposalMcpTool>();
        builder.Services.AddScoped<IMcpTool, ListMarketsMcpTool>();
        builder.Services.AddScoped<IMcpTool, ListPriceListsMcpTool>();
        builder.Services.AddScoped<IMcpTool, GetPriceListMcpTool>();
        builder.Services.AddScoped<IMcpTool, ListLanguagesMcpTool>();
        builder.Services.AddScoped<IMcpTool, GetProductTranslationsMcpTool>();
        builder.Services.AddScoped<IMcpTool, GetCollectionTranslationMcpTool>();
        builder.Services.AddScoped<IMcpTool, GetProductBundleMcpTool>();
        builder.Services.AddScoped<IMcpTool, SearchSubscriptionsMcpTool>();
        builder.Services.AddScoped<IMcpTool, GetSubscriptionMcpTool>();
        builder.Services.AddScoped<IMcpTool, GetSubscriptionMetricsMcpTool>();
        builder.Services.AddScoped<IMcpTool, SearchGiftCardsMcpTool>();
        builder.Services.AddScoped<IMcpTool, GetGiftCardMcpTool>();
        builder.Services.AddScoped<IMcpTool, SearchDraftOrdersMcpTool>();
        builder.Services.AddScoped<IMcpTool, GetDraftOrderMcpTool>();
        builder.Services.AddScoped<IMcpTool, ExportStoreConfigMcpTool>();
        builder.Services.AddScoped<IMcpTool, PreviewStoreConfigDiffMcpTool>();
        builder.Services.AddScoped<IMcpTool, ListCustomOrderStatusesMcpTool>();
        builder.Services.AddScoped<IMcpTool, ListDocumentTemplatesMcpTool>();

        // Phase 5: Proposal Handlers & Guided Setup / Zero-Secret Provider Handoff Tools
        builder.Services.AddScoped<IMcpProposalHandler, StoreSetupProposalHandler>();
        builder.Services.AddScoped<IMcpProposalHandler, UpdateStoreSettingsProposalHandler>();
        builder.Services.AddScoped<IMcpProposalHandler, TaxSetupProposalHandler>();
        builder.Services.AddScoped<IMcpProposalHandler, WarehouseAndShippingSetupProposalHandler>();
        builder.Services.AddScoped<IMcpProposalHandler, ProviderHandoffProposalHandler>();
        builder.Services.AddScoped<IMcpProposalHandler, EmailConfigurationProposalHandler>();
        builder.Services.AddScoped<IMcpProposalHandler, DiscountProposalHandler>();
        builder.Services.AddScoped<IMcpProposalHandler, UpsellRuleProposalHandler>();

        builder.Services.AddScoped<IMcpTool, StageStoreSetupMcpTool>();
        builder.Services.AddScoped<IMcpTool, StageUpdateStoreSettingsMcpTool>();
        builder.Services.AddScoped<IMcpTool, StageTaxSetupMcpTool>();
        builder.Services.AddScoped<IMcpTool, StageWarehouseAndShippingSetupMcpTool>();
        builder.Services.AddScoped<IMcpTool, StageProviderHandoffMcpTool>();
        builder.Services.AddScoped<IMcpTool, StageEmailConfigurationMcpTool>();
        builder.Services.AddScoped<IMcpTool, StageDiscountMcpTool>();
        builder.Services.AddScoped<IMcpTool, StageUpsellRuleMcpTool>();

        // Phase 6: DataSync Import Staging, Catalog Staging & Safe Order Staging
        builder.Services.AddScoped<IMcpProposalHandler, CreateProductProposalHandler>();
        builder.Services.AddScoped<IMcpProposalHandler, UpdateProductProposalHandler>();
        builder.Services.AddScoped<IMcpProposalHandler, BulkCatalogUpdateProposalHandler>();
        builder.Services.AddScoped<IMcpProposalHandler, ManageCollectionProposalHandler>();
        builder.Services.AddScoped<IMcpProposalHandler, ManageProductTypeProposalHandler>();
        builder.Services.AddScoped<IMcpProposalHandler, ManageFilterGroupProposalHandler>();
        builder.Services.AddScoped<IMcpProposalHandler, CreateManualOrderProposalHandler>();
        builder.Services.AddScoped<IMcpProposalHandler, AddOrderNoteProposalHandler>();
        builder.Services.AddScoped<IMcpProposalHandler, ReleaseSupplierFulfilmentProposalHandler>();
        builder.Services.AddScoped<IMcpProposalHandler, ProductTranslationProposalHandler>();
        builder.Services.AddScoped<IMcpProposalHandler, ManageMarketProposalHandler>();
        builder.Services.AddScoped<IMcpProposalHandler, ManagePriceListProposalHandler>();
        builder.Services.AddScoped<IMcpProposalHandler, ProductBundleProposalHandler>();
        builder.Services.AddScoped<IMcpProposalHandler, CreateDraftOrderProposalHandler>();
        builder.Services.AddScoped<IMcpProposalHandler, IssueGiftCardProposalHandler>();

        builder.Services.AddScoped<IMcpTool, StageProductImportMcpTool>();
        builder.Services.AddScoped<IMcpTool, PatchDataSyncSessionMcpTool>();
        builder.Services.AddScoped<IMcpTool, ApplyDataSyncAutoFixMcpTool>();
        builder.Services.AddScoped<IMcpTool, StageCreateProductMcpTool>();
        builder.Services.AddScoped<IMcpTool, StageUpdateProductMcpTool>();
        builder.Services.AddScoped<IMcpTool, StageBulkCatalogUpdateMcpTool>();
        builder.Services.AddScoped<IMcpTool, StageManageCollectionMcpTool>();
        builder.Services.AddScoped<IMcpTool, StageManageProductTypeMcpTool>();
        builder.Services.AddScoped<IMcpTool, StageManageFilterGroupMcpTool>();
        builder.Services.AddScoped<IMcpTool, StageCreateManualOrderMcpTool>();
        builder.Services.AddScoped<IMcpTool, StageAddOrderNoteMcpTool>();
        builder.Services.AddScoped<IMcpTool, StageReleaseSupplierFulfilmentMcpTool>();
        builder.Services.AddScoped<IMcpTool, StageProductTranslationMcpTool>();
        builder.Services.AddScoped<IMcpTool, StageManageMarketMcpTool>();
        builder.Services.AddScoped<IMcpTool, StageManagePriceListMcpTool>();
        builder.Services.AddScoped<IMcpTool, StageProductBundleMcpTool>();
        builder.Services.AddScoped<IMcpTool, StageCreateDraftOrderMcpTool>();
        builder.Services.AddScoped<IMcpTool, StageIssueGiftCardMcpTool>();

        return builder;
    }
}
