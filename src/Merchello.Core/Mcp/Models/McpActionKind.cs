namespace Merchello.Core.Mcp.Models;

/// <summary>
/// Closed allow-list of guarded write action kinds that can be staged as <see cref="McpActionProposal"/> records.
/// Permanently forbidden operations (refunds, payment capture/void, order deletion, GDPR erasure,
/// bulk customer PII export, product hard-delete, RBAC/user changes, appsettings mutation) are never included.
/// </summary>
public enum McpActionKind
{
    StoreSetup = 10,
    UpdateStoreSettings = 20,
    TaxSetup = 30,
    WarehouseAndShippingSetup = 40,
    ProviderHandoff = 50,
    EmailConfiguration = 60,
    Discount = 70,
    UpsellRule = 80,
    CreateProduct = 90,
    UpdateProduct = 100,
    BulkCatalogUpdate = 110,
    ManageCollection = 120,
    ManageProductType = 130,
    ManageFilterGroup = 140,
    CreateManualOrder = 150,
    AddOrderNote = 160,
    ReleaseSupplierFulfilment = 170,
    ProductTranslation = 180,
    ManageMarket = 190,
    ManagePriceList = 200,
    ProductBundle = 210,
    CreateDraftOrder = 220,
    IssueGiftCard = 230
}
