using Merchello.Core.Mcp.Models;
using Merchello.Tests.Http;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Mcp.Review;

/// <summary>
/// The services leave out a record they do not find and still report success, so a proposal that names one is refused.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class McpProposalReferenceTests(MerchelloHttpFixture site)
{
    private const string Currency = "EUR";
    private static readonly Dictionary<string, (McpActionKind Kind, Func<Records, Guid, object> Arguments)> Cases = new()
    {
        ["new product, tax group"] = (McpActionKind.CreateProduct, (_, id) => new { rootName = Unique(), price = 1m, taxGroupId = id }),
        ["new product, product type"] = (McpActionKind.CreateProduct, (_, id) => new { rootName = Unique(), price = 1m, productTypeId = id }),
        ["new product, warehouse"] = (McpActionKind.CreateProduct, (_, id) => new { rootName = Unique(), price = 1m, warehouseIds = new[] { id } }),
        ["new product, collection"] = (McpActionKind.CreateProduct, (_, id) => new { rootName = Unique(), price = 1m, collectionIds = new[] { id } }),
        ["product"] = (McpActionKind.UpdateProduct, (_, id) => new { productRootId = id, rootUpdates = new { pageTitle = "x" } }),
        ["product, tax group"] = (McpActionKind.UpdateProduct, (r, id) => new { productRootId = r.RootId, rootUpdates = new { taxGroupId = id } }),
        ["product, product type"] = (McpActionKind.UpdateProduct, (r, id) => new { productRootId = r.RootId, rootUpdates = new { productTypeId = id } }),
        ["product, collection"] = (McpActionKind.UpdateProduct, (r, id) => new { productRootId = r.RootId, rootUpdates = new { collectionIds = new[] { id } } }),
        ["product, warehouse"] = (McpActionKind.UpdateProduct, (r, id) => new { productRootId = r.RootId, rootUpdates = new { warehouseIds = new[] { r.WarehouseId, id } } }),
        ["product, variant"] = (McpActionKind.UpdateProduct, (r, id) => new { productRootId = r.RootId, variantUpdates = new[] { new { variantId = id, price = 2m } } }),
        ["product, stock warehouse"] = (McpActionKind.UpdateProduct, (r, id) => new { productRootId = r.RootId, variantUpdates = new[] { new { variantId = r.ProductId, stockUpdates = new[] { new { warehouseId = id, stock = 2 } } } } }),
        ["many products, tax group"] = (McpActionKind.BulkCatalogUpdate, (r, id) => new { productIds = new[] { r.ProductId }, taxGroupId = id }),
        ["many products, warehouse"] = (McpActionKind.BulkCatalogUpdate, (r, id) => new { productIds = new[] { r.ProductId }, stockAdjustment = new { warehouseId = id, mode = "set", quantity = 3 } }),
        ["many products, collection"] = (McpActionKind.BulkCatalogUpdate, (r, id) => new { productIds = new[] { r.ProductId }, addCollectionIds = new[] { id } }),
        ["tax group"] = (McpActionKind.TaxSetup, (_, id) => new { taxGroups = new[] { new { id, taxPercentage = 5m } } }),
        ["tax, shipping override"] = (McpActionKind.TaxSetup, (_, id) => new { shippingTaxOverrides = new[] { new { countryCode = "DE", shippingTaxGroupId = id } } }),
        ["tax, shipping tax group"] = (McpActionKind.TaxSetup, (_, id) => new { manualProviderSettings = new { isShippingTaxable = true, shippingTaxGroupId = id } }),
        ["warehouse"] = (McpActionKind.WarehouseAndShippingSetup, (_, id) => new { warehouse = new { id, name = "x" } }),
        ["warehouse, supplier"] = (McpActionKind.WarehouseAndShippingSetup, (r, id) => new { warehouse = new { id = r.WarehouseId, supplierId = id } }),
        ["shipping option"] = (McpActionKind.WarehouseAndShippingSetup, (r, id) => new { warehouseId = r.WarehouseId, shippingOptions = new[] { new { id, name = "x" } } }),
        ["email"] = (McpActionKind.EmailConfiguration, (_, id) => new { id, name = "x" }),
        ["discount"] = (McpActionKind.Discount, (_, id) => new { id, name = "x" }),
        ["discount, product"] = (McpActionKind.Discount, (_, id) => Discount("SpecificProducts", id)),
        ["discount, collection"] = (McpActionKind.Discount, (_, id) => Discount("Collections", id)),
        ["discount, filter"] = (McpActionKind.Discount, (_, id) => Discount("ProductFilters", id)),
        ["discount, product type"] = (McpActionKind.Discount, (_, id) => Discount("ProductTypes", id)),
        ["discount, supplier"] = (McpActionKind.Discount, (_, id) => Discount("Suppliers", id)),
        ["discount, warehouse"] = (McpActionKind.Discount, (_, id) => Discount("Warehouses", id)),
        ["discount, shipping option"] = (McpActionKind.Discount, (_, id) => new
        {
            name = Unique(), method = "Automatic", category = "FreeShipping", valueType = "Free", value = 0,
            freeShippingConfig = new { countryScope = "AllCountries", allowedShippingOptionIds = new[] { id } }
        }),
        ["upsell"] = (McpActionKind.UpsellRule, (_, id) => new { id, heading = "x" }),
        ["upsell, trigger"] = (McpActionKind.UpsellRule, (r, id) => Upsell(id, r.RootId)),
        ["upsell, recommendation"] = (McpActionKind.UpsellRule, (r, id) => Upsell(r.RootId, id)),
        ["collection"] = (McpActionKind.ManageCollection, (_, id) => new { id, name = "x" }),
        ["product type"] = (McpActionKind.ManageProductType, (_, id) => new { id, name = "x" }),
        ["filter group"] = (McpActionKind.ManageFilterGroup, (_, id) => new { id, name = "x" }),
        ["market"] = (McpActionKind.ManageMarket, (_, id) => new { id, name = "x" }),
        ["price list"] = (McpActionKind.ManagePriceList, (_, id) => new { id, name = "x" }),
        ["price list, product"] = (McpActionKind.ManagePriceList, (_, id) => new { name = Unique(), currencyCode = Currency, entries = new[] { new { productId = id, price = 3m } } }),
        ["price list, market"] = (McpActionKind.ManagePriceList, (_, id) => PriceList(new { assignmentType = "Market", marketId = id })),
        ["price list, customer segment"] = (McpActionKind.ManagePriceList, (_, id) => PriceList(new { assignmentType = "CustomerSegment", customerSegmentId = id })),
        ["price list, member group"] = (McpActionKind.ManagePriceList, (_, id) => PriceList(new { assignmentType = "MemberGroup", memberGroupKey = id, memberGroupName = "Trade" })),
        ["bundle"] = (McpActionKind.ProductBundle, (_, id) => new { productId = id, isBundle = false }),
        ["bundle, component"] = (McpActionKind.ProductBundle, (r, id) => new { productId = r.ProductId, isBundle = true, components = new[] { new { componentProductId = id, quantity = 1 } } }),
        ["translation, product"] = (McpActionKind.ProductTranslation, (_, id) => new { productRootId = id, culture = "fr-FR", rootName = "x" }),
        ["draft order, product"] = (McpActionKind.CreateDraftOrder, (_, id) => new { customerEmail = "a@example.com", lineItems = new[] { new { productId = id, name = "x", quantity = 1, unitPrice = 1m } } }),
        ["draft order, customer"] = (McpActionKind.CreateDraftOrder, (_, id) => new { customerId = id, customerEmail = "a@example.com", lineItems = new[] { new { name = "x", quantity = 1, unitPrice = 1m } } }),
        ["manual order, tax group"] = (McpActionKind.CreateManualOrder, (_, id) => new
        {
            billingAddress = new { name = "Ann", addressOne = "5 High Street", townCity = "York", postalCode = "YO1 1AA", countryCode = "GB", email = "a@example.com" },
            customItems = new[] { new { name = "x", price = 1m, quantity = 1, taxGroupId = id } }
        }),
        ["gift card, customer"] = (McpActionKind.IssueGiftCard, (_, id) => new { initialBalance = 5, currencyCode = "GBP", issuedToCustomerId = id }),
        ["order note, invoice"] = (McpActionKind.AddOrderNote, (_, id) => new { invoiceId = id, text = "x" }),
        ["supplier fulfilment, order"] = (McpActionKind.ReleaseSupplierFulfilment, (_, id) => new { orderId = id })
    };

    private readonly McpProposalReviewHost _host = new(site);

    public static TheoryData<string> CaseNames => new(Cases.Keys);

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ARecordThatDoesNotExist_IsRefusedWhenStaging(string name)
    {
        await _host.AllowMoreWarehousesAsync();
        var records = await RecordsAsync();
        var (kind, arguments) = Cases[name];

        var reason = await _host.RefusedAsync(kind, arguments(records, Guid.NewGuid()));

        // The reason has to be about the record. Anything else would mean that the case itself is not valid.
        (reason.Contains("not found") || reason.Contains("does not belong to")).ShouldBeTrue(reason);
    }

    [Fact]
    public async Task AnUnknownProductInABulkUpdate_IsNamedAsSkipped()
    {
        var records = await RecordsAsync();
        var missing = Guid.NewGuid();

        var proposal = await _host.StageAsync(McpActionKind.BulkCatalogUpdate, new { productIds = new[] { records.ProductId, missing }, availableForPurchase = false });

        proposal.Preview!.Skipped.ShouldContain(s => s.Contains(missing.ToString("D")));
        proposal.Preview.AffectedCount.ShouldBe(1);
    }

    [Fact]
    public async Task ARecordOfTheWrongKind_IsRefused()
    {
        var records = await RecordsAsync();

        var reason = await _host.RefusedAsync(McpActionKind.UpdateProduct, new { productRootId = records.RootId, rootUpdates = new { taxGroupId = records.WarehouseId } });

        reason.ShouldContain(records.WarehouseId.ToString("D"));
    }

    [Fact]
    public async Task ARecordOfAnotherStore_IsRefused()
    {
        var secondStoreId = await _host.SecondStoreAsync();
        var name = Unique();
        _host.StoreId = secondStoreId;
        await _host.ChangeAsync(McpActionKind.ManageMarket, new { name, currencyCode = Currency, countryCodes = new[] { "IE" } });
        var marketId = await _host.QueryAsync(db => db.Markets.Where(m => m.Name == name).Select(m => m.Id).SingleAsync());
        await _host.StageAsync(McpActionKind.ManagePriceList, PriceList(new { assignmentType = "Market", marketId }));

        _host.StoreId = null;

        (await _host.RefusedAsync(McpActionKind.ManagePriceList, PriceList(new { assignmentType = "Market", marketId })))
            .ShouldContain(marketId.ToString("D"));
    }

    [Fact]
    public async Task ARecordThatIsDeletedLater_StopsTheApproval()
    {
        var records = await RecordsAsync();
        Guid collectionId = default;
        await _host.SeedAsync(data => collectionId = data.CreateProductCollection(Unique()).Id);
        var staged = await _host.StageAsync(McpActionKind.BulkCatalogUpdate, new
        {
            productIds = new[] { records.ProductId },
            availableForPurchase = false,
            addCollectionIds = new[] { collectionId }
        });
        await _host.QueryAsync(db => db.ProductCollections.Where(c => c.Id == collectionId).ExecuteDeleteAsync());

        var result = await _host.ApplyAsync(staged);

        result.Succeeded.ShouldBeFalse();
        result.ErrorMessage!.ShouldContain(collectionId.ToString("D"));
        (await _host.QueryAsync(db => db.Products.Where(p => p.Id == records.ProductId).Select(p => p.AvailableForPurchase).SingleAsync())).ShouldBeTrue();
    }

    private async Task<Records> RecordsAsync()
    {
        Records records = null!;
        await _host.SeedAsync(data =>
        {
            var warehouse = data.CreateWarehouse(Unique(), "GB");
            var root = data.CreateProductRoot(Unique());
            var product = data.CreateProduct("Only", root, 10m);
            product.Sku = Unique();
            data.AddWarehouseToProductRoot(root, warehouse);
            data.CreateProductWarehouse(product, warehouse, 5);
            records = new Records(root.Id, product.Id, warehouse.Id);
        });
        return records;
    }

    private static object Discount(string targetType, Guid id) => new
    {
        name = Unique(),
        method = "Automatic",
        category = "AmountOffProducts",
        valueType = "Percentage",
        value = 10,
        targetRules = new[] { new { targetType, targetIds = new[] { id } } }
    };

    private static object Upsell(Guid triggerId, Guid recommendationId) => new
    {
        name = Unique(),
        heading = "x",
        triggerRules = new[] { new { triggerType = "SpecificProducts", triggerIds = new[] { triggerId } } },
        recommendationRules = new[] { new { recommendationType = "SpecificProducts", recommendationIds = new[] { recommendationId } } }
    };

    private static object PriceList(object assignment) => new { name = Unique(), currencyCode = Currency, assignments = new[] { assignment } };

    private static string Unique() => $"Reference {Guid.NewGuid().ToString("N")[..12]}";

    private sealed record Records(Guid RootId, Guid ProductId, Guid WarehouseId);
}
