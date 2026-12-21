using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.Core.DataSync.Adapters;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

[Collection("Integration Tests")]
public class Phase20MigrationFixesTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public Phase20MigrationFixesTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
    }

    // =========================================================================
    // 1. Shopify GraphQL Nested Cursor Pagination (>100 variants, >30 media,
    //    >10 collections, >10 inventory levels, >100 order line items,
    //    multi-fulfillment & historical FX)
    // =========================================================================

    [Fact]
    public async Task ShopifyAdminApiSourceAdapter_PaginatesNestedProductVariantsMediaAndCollections_BeyondInitialLimits()
    {
        var requestLog = new List<string>();
        var handler = new StubHttpHandler(req =>
        {
            var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            requestLog.Add(body);
            using var reqDoc = JsonDocument.Parse(body);
            var query = reqDoc.RootElement.GetProperty("query").GetString() ?? string.Empty;
            var hasVars = reqDoc.RootElement.TryGetProperty("variables", out var varsEl);
            var after = hasVars && varsEl.TryGetProperty("cursor", out var a) && a.ValueKind == JsonValueKind.String
                ? a.GetString()
                : null;

            string json;
            if (query.Contains("products(first:"))
            {
                var colNodes = Enumerable.Range(1, 10)
                    .Select(i => new { title = $"Collection {i}" }).ToArray();
                var mediaNodes = Enumerable.Range(1, 30)
                    .Select(i => new { image = new { url = $"https://cdn.shopify.com/img-{i}.jpg", altText = $"Alt {i}" } }).ToArray();
                var varNodes = Enumerable.Range(1, 100)
                    .Select(i => new
                    {
                        sku = $"BIG-SKU-{i:D3}",
                        barcode = $"5060000{i:D6}",
                        price = (10m + i).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture),
                        compareAtPrice = (string?)null,
                        taxable = true,
                        inventoryQuantity = i,
                        selectedOptions = new[] { new { name = "Variant", value = $"Opt-{i:D3}" } },
                        image = (object?)null,
                        inventoryItem = new
                        {
                            tracked = true,
                            requiresShipping = true,
                            unitCost = new { amount = "5.00" },
                            harmonizedSystemCode = "621710",
                            measurement = new { weight = new { value = 0.5m, unit = "KILOGRAMS" } }
                        }
                    }).ToArray();

                json = JsonSerializer.Serialize(new
                {
                    data = new
                    {
                        products = new
                        {
                            pageInfo = new { hasNextPage = false, endCursor = (string?)null },
                            nodes = new[]
                            {
                                new
                                {
                                    id = "gid://shopify/Product/7001",
                                    handle = "mega-variant-product",
                                    title = "Mega Variant Product",
                                    descriptionHtml = "<p>Big catalog item</p>",
                                    vendor = "MegaBrand",
                                    productType = "Apparel",
                                    status = "DRAFT",
                                    tags = new[] { "large", "paginated" },
                                    seo = new { title = "Mega SEO", description = "Desc" },
                                    collections = new { pageInfo = new { hasNextPage = true, endCursor = "col_p1" }, nodes = colNodes },
                                    media = new { pageInfo = new { hasNextPage = true, endCursor = "med_p1" }, nodes = mediaNodes },
                                    variants = new { pageInfo = new { hasNextPage = true, endCursor = "var_p1" }, nodes = varNodes }
                                }
                            }
                        }
                    }
                });
            }
            else if (query.Contains("collections(first:"))
            {
                after.ShouldBe("col_p1");
                var page2Cols = Enumerable.Range(11, 5).Select(i => new { title = $"Collection {i}" }).ToArray();
                json = JsonSerializer.Serialize(new
                {
                    data = new
                    {
                        product = new
                        {
                            collections = new { pageInfo = new { hasNextPage = false, endCursor = (string?)null }, nodes = page2Cols }
                        }
                    }
                });
            }
            else if (query.Contains("media(first:"))
            {
                after.ShouldBe("med_p1");
                var page2Media = Enumerable.Range(31, 5)
                    .Select(i => new { image = new { url = $"https://cdn.shopify.com/img-{i}.jpg", altText = $"Alt {i}" } }).ToArray();
                json = JsonSerializer.Serialize(new
                {
                    data = new
                    {
                        product = new
                        {
                            media = new { pageInfo = new { hasNextPage = false, endCursor = (string?)null }, nodes = page2Media }
                        }
                    }
                });
            }
            else if (query.Contains("variants(first:"))
            {
                after.ShouldBe("var_p1");
                var page2Vars = Enumerable.Range(101, 25)
                    .Select(i => new
                    {
                        sku = $"BIG-SKU-{i:D3}",
                        barcode = $"5060000{i:D6}",
                        price = (10m + i).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture),
                        compareAtPrice = (string?)null,
                        taxable = true,
                        inventoryQuantity = i,
                        selectedOptions = new[] { new { name = "Variant", value = $"Opt-{i:D3}" } },
                        image = (object?)null,
                        inventoryItem = new
                        {
                            tracked = true,
                            requiresShipping = true,
                            unitCost = new { amount = "5.00" },
                            harmonizedSystemCode = "621710",
                            measurement = new { weight = new { value = 0.5m, unit = "KILOGRAMS" } }
                        }
                    }).ToArray();
                json = JsonSerializer.Serialize(new
                {
                    data = new
                    {
                        product = new
                        {
                            variants = new { pageInfo = new { hasNextPage = false, endCursor = (string?)null }, nodes = page2Vars }
                        }
                    }
                });
            }
            else
            {
                throw new InvalidOperationException($"Unexpected GraphQL query: {query}");
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        var adapter = CreateShopifyAdapter(handler);
        var doc = await adapter.PullFromApiAsync(new ShopifyGraphQlPullRequestDto
        {
            StoreDomain = "mega-store.myshopify.com",
            AccessToken = "shpat_test_token",
            EntityType = DataSyncEntityType.Products,
            IncludeArchived = true
        });

        doc.ShouldNotBeNull();
        doc!.Rows.Count.ShouldBe(125); // All 125 variants across 2 pages!
        doc.Rows[0]["Status"].ShouldBe("draft");
        doc.Rows[0]["Published"].ShouldBe("false");

        // All 15 collections present on the primary row
        var collections = (doc.Rows[0]["Collection"] ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        collections.Length.ShouldBe(15);
        collections.ShouldContain("Collection 15");

        // All 35 media URLs emitted across rows 0..34
        var emittedImages = doc.Rows.Select(r => r["Image Src"]).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        emittedImages.Count.ShouldBe(35);
        emittedImages.ShouldContain("https://cdn.shopify.com/img-35.jpg");

        // Verify variant 125 from page 2
        doc.Rows[124]["Variant SKU"].ShouldBe("BIG-SKU-125");
        doc.Rows[124]["Option1 Value"].ShouldBe("Opt-125");
        requestLog.Count.ShouldBe(4); // 1 root products page + 3 nested cursor follow-ups
    }

    [Fact]
    public async Task ShopifyAdminApiSourceAdapter_PaginatesNestedInventoryLevels_BeyondTenLocations()
    {
        var handler = new StubHttpHandler(req =>
        {
            var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using var reqDoc = JsonDocument.Parse(body);
            var query = reqDoc.RootElement.GetProperty("query").GetString() ?? string.Empty;

            string json;
            if (query.Contains("productVariants(first:"))
            {
                var levels1 = Enumerable.Range(1, 10).Select(i => new
                {
                    location = new { name = $"Warehouse {i}" },
                    quantities = new[]
                    {
                        new { name = "available", quantity = i * 2 },
                        new { name = "on_hand", quantity = i * 2 + 1 },
                        new { name = "committed", quantity = 1 }
                    }
                }).ToArray();

                json = JsonSerializer.Serialize(new
                {
                    data = new
                    {
                        productVariants = new
                        {
                            pageInfo = new { hasNextPage = false, endCursor = (string?)null },
                            nodes = new[]
                            {
                                new
                                {
                                    sku = "MULTI-LOC-SKU",
                                    product = new { handle = "multi-loc-prod", title = "Multi Loc Prod" },
                                    inventoryItem = new
                                    {
                                        id = "gid://shopify/InventoryItem/55001",
                                        harmonizedSystemCode = "621710",
                                        inventoryLevels = new
                                        {
                                            pageInfo = new { hasNextPage = true, endCursor = "inv_p1" },
                                            nodes = levels1
                                        }
                                    }
                                }
                            }
                        }
                    }
                });
            }
            else if (query.Contains("inventoryItem(id:"))
            {
                var levels2 = Enumerable.Range(11, 4).Select(i => new
                {
                    location = new { name = $"Warehouse {i}" },
                    quantities = new[]
                    {
                        new { name = "available", quantity = i * 2 },
                        new { name = "on_hand", quantity = i * 2 },
                        new { name = "committed", quantity = 0 }
                    }
                }).ToArray();

                json = JsonSerializer.Serialize(new
                {
                    data = new
                    {
                        inventoryItem = new
                        {
                            inventoryLevels = new
                            {
                                pageInfo = new { hasNextPage = false, endCursor = (string?)null },
                                nodes = levels2
                            }
                        }
                    }
                });
            }
            else
            {
                throw new InvalidOperationException($"Unexpected query: {query}");
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        var adapter = CreateShopifyAdapter(handler);
        var doc = await adapter.PullFromApiAsync(new ShopifyGraphQlPullRequestDto
        {
            StoreDomain = "inv-store.myshopify.com",
            AccessToken = "shpat_test_token",
            EntityType = DataSyncEntityType.Inventory
        });

        doc.ShouldNotBeNull();
        doc!.Rows.Count.ShouldBe(14);
        doc.Rows.Select(r => r["Location"]).ShouldContain("Warehouse 14");
        doc.Rows.Single(r => r["Location"] == "Warehouse 14")["Available (not editable)"].ShouldBe("28");
    }

    [Fact]
    public async Task ShopifyAdminApiSourceAdapter_PaginatesNestedOrderLineItems_MultiFulfillmentsAndHistoricalFx()
    {
        var handler = new StubHttpHandler(req =>
        {
            var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using var reqDoc = JsonDocument.Parse(body);
            var query = reqDoc.RootElement.GetProperty("query").GetString() ?? string.Empty;

            string json;
            if (query.Contains("orders(first:"))
            {
                var items1 = Enumerable.Range(1, 100).Select(i => new
                {
                    name = $"Line Item {i:D3}",
                    sku = $"ORD-SKU-{i:D3}",
                    quantity = 1,
                    taxable = true,
                    requiresShipping = true,
                    fulfillmentStatus = "FULFILLED",
                    originalUnitPriceSet = new { shopMoney = new { amount = "1.00" }, presentmentMoney = new { amount = "0.92" } },
                    totalDiscountSet = new { shopMoney = new { amount = "0.00" }, presentmentMoney = new { amount = "0.00" } }
                }).ToArray();

                json = JsonSerializer.Serialize(new
                {
                    data = new
                    {
                        orders = new
                        {
                            pageInfo = new { hasNextPage = false, endCursor = (string?)null },
                            nodes = new[]
                            {
                                new
                                {
                                    id = "gid://shopify/Order/88001",
                                    name = "ORD-MULTI-FX",
                                    email = "fx.buyer@example.com",
                                    phone = "+33100000001",
                                    createdAt = "2024-03-10T10:00:00Z",
                                    cancelledAt = (string?)null,
                                    displayFinancialStatus = "PAID",
                                    displayFulfillmentStatus = "FULFILLED",
                                    currencyCode = "USD",
                                    presentmentCurrencyCode = "EUR",
                                    note = "Multi parcel",
                                    tags = new[] { "eu-order" },
                                    sourceName = "web",
                                    discountCodes = Array.Empty<string>(),
                                    subtotalPriceSet = new { shopMoney = new { amount = "120.00", currencyCode = "USD" }, presentmentMoney = new { amount = "110.40", currencyCode = "EUR" } },
                                    totalShippingPriceSet = new { shopMoney = new { amount = "5.00", currencyCode = "USD" }, presentmentMoney = new { amount = "4.60", currencyCode = "EUR" } },
                                    totalTaxSet = new { shopMoney = new { amount = "0.00", currencyCode = "USD" }, presentmentMoney = new { amount = "0.00", currencyCode = "EUR" } },
                                    totalDiscountsSet = new { shopMoney = new { amount = "0.00", currencyCode = "USD" }, presentmentMoney = new { amount = "0.00", currencyCode = "EUR" } },
                                    totalPriceSet = new { shopMoney = new { amount = "125.00", currencyCode = "USD" }, presentmentMoney = new { amount = "115.00", currencyCode = "EUR" } },
                                    totalRefundedSet = new { shopMoney = new { amount = "0.00", currencyCode = "USD" }, presentmentMoney = new { amount = "0.00", currencyCode = "EUR" } },
                                    totalOutstandingSet = new { shopMoney = new { amount = "0.00", currencyCode = "USD" }, presentmentMoney = new { amount = "0.00", currencyCode = "EUR" } },
                                    shippingLine = new { title = "DHL Express" },
                                    billingAddress = new { name = "Marie Dupont", address1 = "1 Rue Test", city = "Paris", countryCodeV2 = "FR", zip = "75001" },
                                    shippingAddress = new { name = "Marie Dupont", address1 = "1 Rue Test", city = "Paris", countryCodeV2 = "FR", zip = "75001" },
                                    transactions = new[] { new { gateway = "stripe", kind = "SALE", status = "SUCCESS", processedAt = "2024-03-10T10:00:05Z", authorizationCode = "CH-1" } },
                                    fulfillments = new object[]
                                    {
                                        new
                                        {
                                            id = "gid://shopify/Fulfillment/1",
                                            createdAt = "2024-03-11T08:00:00Z",
                                            status = "SUCCESS",
                                            trackingInfo = new[] { new { number = "DHL-001", company = "DHL", url = "https://track.dhl/001" } },
                                            fulfillmentLineItems = new
                                            {
                                                pageInfo = new { hasNextPage = false, endCursor = (string?)null },
                                                nodes = new[] { new { quantity = 60, lineItem = new { sku = "ORD-SKU-001", name = "Line Item 001" } } }
                                            }
                                        },
                                        new
                                        {
                                            id = "gid://shopify/Fulfillment/2",
                                            createdAt = "2024-03-12T09:00:00Z",
                                            status = "CANCELLED",
                                            trackingInfo = new[] { new { number = "VOID-999", company = "DHL", url = "" } },
                                            fulfillmentLineItems = new { pageInfo = new { hasNextPage = false, endCursor = (string?)null }, nodes = Array.Empty<object>() }
                                        },
                                        new
                                        {
                                            id = "gid://shopify/Fulfillment/3",
                                            createdAt = "2024-03-13T10:00:00Z",
                                            status = "SUCCESS",
                                            trackingInfo = new[] { new { number = "UPS-002", company = "UPS", url = "https://track.ups/002" } },
                                            fulfillmentLineItems = new
                                            {
                                                pageInfo = new { hasNextPage = false, endCursor = (string?)null },
                                                nodes = new[] { new { quantity = 60, lineItem = new { sku = "ORD-SKU-120", name = "Line Item 120" } } }
                                            }
                                        }
                                    },
                                    lineItems = new { pageInfo = new { hasNextPage = true, endCursor = "li_p1" }, nodes = items1 }
                                }
                            }
                        }
                    }
                });
            }
            else if (query.Contains("order(id:"))
            {
                var items2 = Enumerable.Range(101, 20).Select(i => new
                {
                    name = $"Line Item {i:D3}",
                    sku = $"ORD-SKU-{i:D3}",
                    quantity = 1,
                    taxable = true,
                    requiresShipping = true,
                    fulfillmentStatus = "FULFILLED",
                    originalUnitPriceSet = new { shopMoney = new { amount = "1.00" }, presentmentMoney = new { amount = "0.92" } },
                    totalDiscountSet = new { shopMoney = new { amount = "0.00" }, presentmentMoney = new { amount = "0.00" } }
                }).ToArray();

                json = JsonSerializer.Serialize(new
                {
                    data = new
                    {
                        order = new
                        {
                            lineItems = new { pageInfo = new { hasNextPage = false, endCursor = (string?)null }, nodes = items2 }
                        }
                    }
                });
            }
            else
            {
                throw new InvalidOperationException($"Unexpected query: {query}");
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        var adapter = CreateShopifyAdapter(handler);
        var doc = await adapter.PullFromApiAsync(new ShopifyGraphQlPullRequestDto
        {
            StoreDomain = "ord-store.myshopify.com",
            AccessToken = "shpat_test_token",
            EntityType = DataSyncEntityType.Orders
        });

        doc.ShouldNotBeNull();
        doc!.Rows.Count.ShouldBe(120); // All 120 line items across 2 pages!
        doc.Rows[119]["Lineitem sku"].ShouldBe("ORD-SKU-120");

        // Presentment currency + historical FX columns emitted
        var head = doc.Rows[0];
        head["Currency"].ShouldBe("EUR");
        head["Total"].ShouldBe("115.00");
        head["Shop Currency"].ShouldBe("USD");
        head["Shop Total"].ShouldBe("125.00");
        decimal.Parse(head["Exchange Rate"]!, System.Globalization.CultureInfo.InvariantCulture)
            .ShouldBe(Math.Round(125m / 115m, 8));

        // Multi-fulfillment JSON contains 2 active fulfillments and excludes CANCELLED fulfillment
        var fulfillments = JsonSerializer.Deserialize<List<DataSyncFulfillmentEntry>>(
            head["Merchello:FulfillmentsJson"]!,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        fulfillments.ShouldNotBeNull();
        fulfillments!.Count.ShouldBe(2);
        fulfillments.Select(f => f.TrackingNumber).ShouldBe(["DHL-001", "UPS-002"]);
        fulfillments.ShouldNotContain(f => f.TrackingNumber == "VOID-999");
    }

    // =========================================================================
    // 2. ProductStatus (Draft/Active/Archived) Import + Export Round-Trip
    // =========================================================================

    [Fact]
    public async Task ProductImportAndExport_PreservesDraftActiveAndArchivedStatus()
    {
        _fixture.ResetDatabase();
        var (warehouse, taxGroup) = await SeedCatalogPrereqsAsync();
        var dataSyncService = _fixture.GetService<IDataSyncService>();
        var productService = _fixture.GetService<IProductService>();

        const string csv =
            "Handle,Title,Status,Published,Variant SKU,Variant Price\n" +
            "status-active,Active Tee,active,true,ST-ACT-1,25.00\n" +
            "status-draft,Draft Tee,draft,false,ST-DRF-1,25.00\n" +
            "status-archived,Archived Tee,archived,false,ST-ARC-1,25.00\n";

        var session = (await UploadCsvAsync(dataSyncService, "status-products.csv", csv)).ResultObject!;
        var opts = session.Options;
        opts.DefaultTaxGroupId = taxGroup.Id;
        opts.DefaultWarehouseId = warehouse.Id;
        await dataSyncService.UpdateSessionAsync(session.Id, new UpdateDataSyncSessionDto { Options = opts });

        var run = await CommitAndProcessAsync(dataSyncService, session.Id);
        run.Status.ShouldBe(DataSyncRunStatus.Completed);
        run.ItemsCreated.ShouldBe(3);

        (await productService.GetByRootUrlAsync("products/status-active"))!.Status.ShouldBe(ProductStatus.Active);
        (await productService.GetByRootUrlAsync("products/status-draft"))!.Status.ShouldBe(ProductStatus.Draft);
        (await productService.GetByRootUrlAsync("products/status-archived"))!.Status.ShouldBe(ProductStatus.Archived);

        // Update Draft -> Archived via re-import
        const string updateCsv =
            "Handle,Title,Status,Published,Variant SKU,Variant Price\n" +
            "status-draft,Draft Tee,archived,false,ST-DRF-1,25.00\n";
        var updSession = (await UploadCsvAsync(dataSyncService, "status-update.csv", updateCsv)).ResultObject!;
        var updOpts = updSession.Options;
        updOpts.DefaultTaxGroupId = taxGroup.Id;
        updOpts.DefaultWarehouseId = warehouse.Id;
        await dataSyncService.UpdateSessionAsync(updSession.Id, new UpdateDataSyncSessionDto { Options = updOpts });
        var updRun = await CommitAndProcessAsync(dataSyncService, updSession.Id);
        updRun.ItemsUpdated.ShouldBe(1);
        (await productService.GetByRootUrlAsync("products/status-draft"))!.Status.ShouldBe(ProductStatus.Archived);

        // Export CSV and confirm Status column preserves active + archived
        var exportRun = (await dataSyncService.StartExportAsync(new StartDataSyncExportDto
        {
            EntityType = DataSyncEntityType.Products,
            SourceAdapterAlias = "shopify-csv"
        }, "test-user", "Test Admin")).ResultObject!;
        (await dataSyncService.TryProcessNextQueuedRunAsync()).ShouldBeTrue();
        var processedExport = await dataSyncService.GetRunAsync(exportRun.Id);
        processedExport.ShouldNotBeNull();
        processedExport!.Status.ShouldBe(DataSyncRunStatus.Completed);

        var artifact = await dataSyncService.OpenRunArtifactAsync(exportRun.Id, "export");
        artifact.ShouldNotBeNull();
        await using var stream = artifact!.Value.Stream;
        using var reader = new StreamReader(stream);
        var exportedCsv = await reader.ReadToEndAsync();
        exportedCsv.ShouldContain("status-active");
        exportedCsv.ShouldContain(",active,");
        exportedCsv.ShouldContain(",archived,");
    }

    // =========================================================================
    // 3. Digital Products With Variants Fix
    // =========================================================================

    [Fact]
    public async Task ProductImport_DigitalWithVariants_ImportsAllVariantsCleanlyWithWarning_WhileSingleVariantStaysDigital()
    {
        _fixture.ResetDatabase();
        var (warehouse, taxGroup) = await SeedCatalogPrereqsAsync();
        var dataSyncService = _fixture.GetService<IDataSyncService>();
        var productService = _fixture.GetService<IProductService>();

        const string csv =
            "Handle,Title,Option1 Name,Option1 Value,Variant SKU,Variant Price,Variant Requires Shipping\n" +
            "ebook-editions,Course Ebook,Edition,PDF,EB-PDF,19.00,false\n" +
            "ebook-editions,,Edition,EPUB,EB-EPUB,24.00,false\n" +
            "single-guide,Single Guide,,,GUIDE-1,9.99,false\n";

        var session = (await UploadCsvAsync(dataSyncService, "digital-variants.csv", csv)).ResultObject!;
        session.Validation!.Issues.Any(i => i.Code == "digital_product_with_variants_imported_as_standard" && i.Severity == DataSyncIssueSeverity.Warning)
            .ShouldBeTrue();

        var opts = session.Options;
        opts.DefaultTaxGroupId = taxGroup.Id;
        opts.DefaultWarehouseId = warehouse.Id;
        await dataSyncService.UpdateSessionAsync(session.Id, new UpdateDataSyncSessionDto { Options = opts });

        var run = await CommitAndProcessAsync(dataSyncService, session.Id);
        run.Status.ShouldBe(DataSyncRunStatus.CompletedWithErrors); // Non-fatal warning emitted for digital-with-variants
        run.ItemsCreated.ShouldBe(2);
        run.ErrorCount.ShouldBe(0);
        run.WarningCount.ShouldBeGreaterThan(0);

        var multiRoot = await productService.GetByRootUrlAsync("products/ebook-editions");
        multiRoot.ShouldNotBeNull();
        multiRoot!.IsDigitalProduct.ShouldBeFalse();
        multiRoot.Products.Count.ShouldBe(2);
        multiRoot.Products.Select(p => p.Sku).OrderBy(s => s).ShouldBe(["EB-EPUB", "EB-PDF"]);
        multiRoot.ExtendedData.TryGetValue("Shopify:RequiresShipping", out var reqShip).ShouldBeTrue();
        reqShip.UnwrapJsonElement().ShouldBe(false);

        // Single-variant digital product still imports as IsDigitalProduct = true
        var singleRoot = await productService.GetByRootUrlAsync("products/single-guide");
        singleRoot.ShouldNotBeNull();
        singleRoot!.IsDigitalProduct.ShouldBeTrue();
        singleRoot.Products.Count.ShouldBe(1);
    }

    // =========================================================================
    // 4. Markets Pricing (`Price / *` + `Compare At Price / *`) -> PriceListEntry
    // =========================================================================

    [Fact]
    public async Task ProductImport_MarketsPricingColumns_UpsertsPriceListEntries_AutoCreatesForMarket_WarnsUnknown_AndRevertsCleanly()
    {
        _fixture.ResetDatabase();
        var (warehouse, taxGroup) = await SeedCatalogPrereqsAsync();
        var marketService = _fixture.GetService<IMarketService>();
        var priceListService = _fixture.GetService<IPriceListService>();
        var dataSyncService = _fixture.GetService<IDataSyncService>();

        // Seed 1 existing PriceList ("EU Wholesale" in EUR) and 1 Market without a PriceList ("United Kingdom" in GBP)
        var existingPriceList = (await priceListService.CreatePriceListAsync(new CreatePriceListDto
        {
            Name = "EU Wholesale",
            CurrencyCode = "EUR",
            IsActive = true
        })).ResultObject!;

        var ukMarket = (await marketService.CreateMarketAsync(new CreateMarketDto
        {
            Name = "United Kingdom",
            CurrencyCode = "GBP",
            CountryCodes = ["GB"],
            IsActive = true
        })).ResultObject!;

        const string csv =
            "Handle,Title,Variant SKU,Variant Price,Price / EU Wholesale,Compare At Price / EU Wholesale,Price / United Kingdom,Compare At Price / United Kingdom,Price / Mars\n" +
            "markets-hoodie,Markets Hoodie,MKT-HOOD-1,50.00,45.50,55.00,39.99,49.99,99.00\n";

        var session = (await UploadCsvAsync(dataSyncService, "markets-products.csv", csv)).ResultObject!;
        var opts = session.Options;
        opts.DefaultTaxGroupId = taxGroup.Id;
        opts.DefaultWarehouseId = warehouse.Id;
        await dataSyncService.UpdateSessionAsync(session.Id, new UpdateDataSyncSessionDto { Options = opts });

        var run = await CommitAndProcessAsync(dataSyncService, session.Id);
        run.Status.ShouldBe(DataSyncRunStatus.CompletedWithErrors); // Non-fatal warning emitted for unknown "Mars" market
        run.ErrorCount.ShouldBe(0);
        run.WarningCount.ShouldBeGreaterThan(0);
        run.ItemsCreated.ShouldBe(1);

        // Verify warning emitted for unknown market "Mars"
        var issues = await dataSyncService.GetRunIssuesAsync(new DataSyncIssueQueryParameters { RunId = run.Id });
        issues.Items.Any(i => i.Code == "market_price_list_not_found" && i.Message.Contains("Mars"))
            .ShouldBeTrue();

        await using (var db = _fixture.CreateDbContext())
        {
            var variant = await db.Products.AsNoTracking().SingleAsync(p => p.Sku == "MKT-HOOD-1");

            // Existing EU Wholesale PriceList got exact entry
            var euEntry = await db.PriceListEntries.AsNoTracking()
                .SingleAsync(e => e.PriceListId == existingPriceList.Id && e.ProductId == variant.Id);
            euEntry.Price.ShouldBe(45.50m);
            euEntry.CompareAtPrice.ShouldBe(55.00m);

            // Auto-created UK PriceList assigned to ukMarket got exact entry
            var ukPriceList = await db.PriceLists.AsNoTracking()
                .Include(pl => pl.Assignments)
                .SingleAsync(pl => pl.Name == "United Kingdom Prices");
            ukPriceList.CurrencyCode.ShouldBe("GBP");
            ukPriceList.Assignments.Any(a => a.MarketId == ukMarket.Id).ShouldBeTrue();

            var ukEntry = await db.PriceListEntries.AsNoTracking()
                .SingleAsync(e => e.PriceListId == ukPriceList.Id && e.ProductId == variant.Id);
            ukEntry.Price.ShouldBe(39.99m);
            ukEntry.CompareAtPrice.ShouldBe(49.99m);
        }

        // Revert run: auto-created UK PriceList & product removed; pre-existing EU Wholesale PriceList preserved
        var revert = await dataSyncService.RevertRunAsync(run.Id);
        revert.Success.ShouldBeTrue();

        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Products.AsNoTracking().AnyAsync(p => p.Sku == "MKT-HOOD-1")).ShouldBeFalse();
            (await db.PriceLists.AsNoTracking().AnyAsync(pl => pl.Name == "United Kingdom Prices")).ShouldBeFalse();
            (await db.PriceLists.AsNoTracking().AnyAsync(pl => pl.Id == existingPriceList.Id)).ShouldBeTrue();
        }
    }

    // =========================================================================
    // 5. Inventory Packed Dimensions Preserve Existing Weight & Secondary Boxes
    // =========================================================================

    [Fact]
    public async Task InventoryImport_PackedDimensions_PreservesVariantWeightSecondaryPackagesAndRootFallbackWeight()
    {
        _fixture.ResetDatabase();
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main Warehouse");
        var taxGroup = builder.CreateTaxGroup("Standard VAT", 20m);
        var root = builder.CreateProductRoot("Weighted Widget", taxGroup);
        root.DefaultPackageConfigurations =
        [
            new ProductPackage { Weight = 2.25m, LengthCm = 20m, WidthCm = 15m, HeightCm = 10m }
        ];
        builder.AddWarehouseToProductRoot(root, warehouse);

        var varWithPkg = builder.CreateProduct("Weighted Widget - A", root, 30m);
        varWithPkg.Sku = "WGT-A";
        varWithPkg.PackageConfigurations =
        [
            new ProductPackage { Weight = 1.75m, LengthCm = 10m, WidthCm = 10m, HeightCm = 10m },
            new ProductPackage { Weight = 0.50m, LengthCm = 5m, WidthCm = 5m, HeightCm = 5m }
        ];
        builder.CreateProductWarehouse(varWithPkg, warehouse, stock: 5);

        var varInheritsRoot = builder.CreateProduct("Weighted Widget - B", root, 30m);
        varInheritsRoot.Sku = "WGT-B";
        varInheritsRoot.PackageConfigurations = [];
        builder.CreateProductWarehouse(varInheritsRoot, warehouse, stock: 5);
        await builder.SaveChangesAsync();

        var dataSyncService = _fixture.GetService<IDataSyncService>();
        const string invCsv =
            "Handle,SKU,Location,Available (not editable),On hand (current),Committed (not editable),Packed Length,Packed Width,Packed Height,Packed Dimension Unit\n" +
            "weighted-widget,WGT-A,Main Warehouse,12,12,0,40,25,15,cm\n" +
            "weighted-widget,WGT-B,Main Warehouse,8,8,0,30,20,12,cm\n";

        var session = (await UploadCsvAsync(dataSyncService, "inventory-dims.csv", invCsv)).ResultObject!;
        var run = await CommitAndProcessAsync(dataSyncService, session.Id);
        run.Status.ShouldBe(DataSyncRunStatus.Completed);
        run.ItemsUpdated.ShouldBe(2);

        await using var db = _fixture.CreateDbContext();
        var reloadedA = await db.Products.AsNoTracking().SingleAsync(p => p.Sku == "WGT-A");
        reloadedA.PackageConfigurations.Count.ShouldBe(2);
        reloadedA.PackageConfigurations[0].Weight.ShouldBe(1.75m); // Weight preserved!
        reloadedA.PackageConfigurations[0].LengthCm.ShouldBe(40m);
        reloadedA.PackageConfigurations[0].WidthCm.ShouldBe(25m);
        reloadedA.PackageConfigurations[0].HeightCm.ShouldBe(15m);
        reloadedA.PackageConfigurations[1].Weight.ShouldBe(0.50m); // Secondary package preserved!
        reloadedA.PackageConfigurations[1].LengthCm.ShouldBe(5m);

        var reloadedB = await db.Products.AsNoTracking().SingleAsync(p => p.Sku == "WGT-B");
        reloadedB.PackageConfigurations.Count.ShouldBe(1);
        reloadedB.PackageConfigurations[0].Weight.ShouldBe(2.25m); // Inherited from ProductRoot default!
        reloadedB.PackageConfigurations[0].LengthCm.ShouldBe(30m);
        reloadedB.PackageConfigurations[0].WidthCm.ShouldBe(20m);
        reloadedB.PackageConfigurations[0].HeightCm.ShouldBe(12m);
    }

    // =========================================================================
    // 6. Multi-Fulfillment / Multi-Tracking Orders + Resync + Historical FX
    // =========================================================================

    [Fact]
    public async Task OrderImportAndResync_MultiFulfillmentAndMultiTracking_CreatesMultipleShipmentsAndAddsNewOnResync()
    {
        _fixture.ResetDatabase();
        var (warehouse, _) = await SeedCatalogPrereqsAsync();
        var dataSyncService = _fixture.GetService<IDataSyncService>();

        var initialFulfillmentsJson = JsonSerializer.Serialize(new[]
        {
            new DataSyncFulfillmentEntry
            {
                ExternalId = "gid://shopify/Fulfillment/101",
                TrackingNumber = "TRK-BOX-1",
                TrackingCompany = "DHL",
                TrackingUrl = "https://track.dhl/1",
                FulfilledAtUtc = new DateTime(2025, 1, 10, 9, 0, 0, DateTimeKind.Utc),
                Items = [new DataSyncFulfillmentLineItem { Sku = "ITEM-1", Name = "Widget One", Quantity = 1 }]
            },
            new DataSyncFulfillmentEntry
            {
                ExternalId = "gid://shopify/Fulfillment/102",
                TrackingNumber = "TRK-BOX-2",
                TrackingCompany = "UPS",
                TrackingUrl = "https://track.ups/2",
                FulfilledAtUtc = new DateTime(2025, 1, 11, 11, 0, 0, DateTimeKind.Utc),
                Items = [new DataSyncFulfillmentLineItem { Sku = "ITEM-2", Name = "Widget Two", Quantity = 1 }]
            }
        });
        var csvFulfillments = initialFulfillmentsJson.Replace("\"", "\"\"");

        var csv =
            "Name,Email,Created at,Financial Status,Fulfillment Status,Currency,Subtotal,Shipping,Taxes,Total,Lineitem quantity,Lineitem name,Lineitem price,Lineitem sku,Tracking Number,Tracking Company,Merchello:FulfillmentsJson,Billing Name,Billing Address1,Billing City,Billing Country,Billing Zip\n" +
            $"#MULTI-1,multi@example.com,2025-01-09T10:00:00Z,paid,partial,USD,100.00,10.00,0.00,110.00,1,Widget One,40.00,ITEM-1,TRK-BOX-1,DHL,\"{csvFulfillments}\",Jane Multi,1 Main St,Austin,US,78701\n" +
            $"#MULTI-1,multi@example.com,2025-01-09T10:00:00Z,paid,partial,USD,,,,,1,Widget Two,60.00,ITEM-2,,,,,Jane Multi,1 Main St,Austin,US,78701\n" +
            "#MULTI-DELIM,multi@example.com,2025-01-09T11:00:00Z,paid,fulfilled,USD,50.00,0.00,0.00,50.00,2,Widget One,25.00,ITEM-1,DELIM-A;DELIM-B,FedEx,,Jane Multi,1 Main St,Austin,US,78701\n";

        var session = (await UploadCsvAsync(dataSyncService, "multi-fulfillment-orders.csv", csv)).ResultObject!;
        var opts = session.Options;
        opts.DefaultWarehouseId = warehouse.Id;
        await dataSyncService.UpdateSessionAsync(session.Id, new UpdateDataSyncSessionDto { Options = opts });

        var run = await CommitAndProcessAsync(dataSyncService, session.Id);
        run.Status.ShouldBe(DataSyncRunStatus.Completed);
        run.ItemsCreated.ShouldBe(2);

        await using (var db = _fixture.CreateDbContext())
        {
            var inv1 = await db.Invoices
                .Include(i => i.Orders!).ThenInclude(o => o.Shipments)
                .SingleAsync(i => i.InvoiceNumber == "#MULTI-1");
            var shipments1 = inv1.Orders!.Single().Shipments!;
            shipments1.Count.ShouldBe(2);
            shipments1.Select(s => s.TrackingNumber).OrderBy(t => t).ShouldBe(["TRK-BOX-1", "TRK-BOX-2"]);
            shipments1.Single(s => s.TrackingNumber == "TRK-BOX-1").Carrier.ShouldBe("DHL");
            shipments1.Single(s => s.TrackingNumber == "TRK-BOX-2").Carrier.ShouldBe("UPS");

            var inv2 = await db.Invoices
                .Include(i => i.Orders!).ThenInclude(o => o.Shipments)
                .SingleAsync(i => i.InvoiceNumber == "#MULTI-DELIM");
            inv2.Orders!.Single().Shipments!.Select(s => s.TrackingNumber).OrderBy(t => t)
                .ShouldBe(["DELIM-A", "DELIM-B"]);
        }

        // Resync #MULTI-1 with a 3rd newly arrived fulfillment -> appends 3rd shipment cleanly
        var resyncFulfillmentsJson = JsonSerializer.Serialize(new[]
        {
            new DataSyncFulfillmentEntry { TrackingNumber = "TRK-BOX-1", TrackingCompany = "DHL" },
            new DataSyncFulfillmentEntry { TrackingNumber = "TRK-BOX-2", TrackingCompany = "UPS" },
            new DataSyncFulfillmentEntry
            {
                TrackingNumber = "TRK-BOX-3",
                TrackingCompany = "Royal Mail",
                TrackingUrl = "https://track.rm/3",
                FulfilledAtUtc = new DateTime(2025, 1, 12, 12, 0, 0, DateTimeKind.Utc)
            }
        }).Replace("\"", "\"\"");

        var resyncCsv =
            "Name,Email,Created at,Financial Status,Fulfillment Status,Currency,Subtotal,Shipping,Taxes,Total,Lineitem quantity,Lineitem name,Lineitem price,Lineitem sku,Tracking Number,Tracking Company,Merchello:FulfillmentsJson,Billing Name,Billing Address1,Billing City,Billing Country,Billing Zip\n" +
            $"#MULTI-1,multi@example.com,2025-01-09T10:00:00Z,paid,fulfilled,USD,100.00,10.00,0.00,110.00,1,Widget One,40.00,ITEM-1,TRK-BOX-1,DHL,\"{resyncFulfillmentsJson}\",Jane Multi,1 Main St,Austin,US,78701\n" +
            $"#MULTI-1,multi@example.com,2025-01-09T10:00:00Z,paid,fulfilled,USD,,,,,1,Widget Two,60.00,ITEM-2,,,,,Jane Multi,1 Main St,Austin,US,78701\n";

        var resyncSession = (await UploadCsvAsync(dataSyncService, "multi-fulfillment-resync.csv", resyncCsv)).ResultObject!;
        var resyncOpts = resyncSession.Options;
        resyncOpts.DefaultWarehouseId = warehouse.Id;
        resyncOpts.UpdateMode = DataSyncUpdateMode.CreateAndUpdate;
        await dataSyncService.UpdateSessionAsync(resyncSession.Id, new UpdateDataSyncSessionDto { Options = resyncOpts });

        var resyncRun = await CommitAndProcessAsync(dataSyncService, resyncSession.Id);
        resyncRun.Status.ShouldBe(DataSyncRunStatus.Completed);
        resyncRun.ItemsUpdated.ShouldBe(1);

        await using (var db = _fixture.CreateDbContext())
        {
            var inv1 = await db.Invoices
                .Include(i => i.Orders!).ThenInclude(o => o.Shipments)
                .SingleAsync(i => i.InvoiceNumber == "#MULTI-1");
            inv1.Orders!.Single().Shipments!.Select(s => s.TrackingNumber).OrderBy(t => t)
                .ShouldBe(["TRK-BOX-1", "TRK-BOX-2", "TRK-BOX-3"]);
        }
    }

    [Fact]
    public async Task OrderImport_HistoricalFxRate_OverridesLiveRate_AndWorksEvenWhenLiveRateUnavailable()
    {
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        var (warehouse, _) = await SeedCatalogPrereqsAsync();
        var runtime = await _fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync();
        var storeCurrency = runtime.Merchello.StoreCurrencyCode;
        var foreignCurrency = storeCurrency.Equals("EUR", StringComparison.OrdinalIgnoreCase) ? "GBP" : "EUR";

        // Deliberately set live rate completely unavailable (or wildly different) to prove historical FX wins!
        _fixture.SetExchangeRateUnavailable(foreignCurrency, storeCurrency);

        var dataSyncService = _fixture.GetService<IDataSyncService>();
        var csv =
            "Name,Email,Created at,Financial Status,Fulfillment Status,Currency,Exchange Rate,Shop Currency,Shop Total,Subtotal,Shipping,Taxes,Total,Lineitem quantity,Lineitem name,Lineitem price,Billing Name,Billing Address1,Billing City,Billing Country,Billing Zip\n" +
            $"#HIST-FX-1,fx@example.com,2023-08-15T10:00:00Z,paid,fulfilled,{foreignCurrency},1.085,{storeCurrency},108.50,100.00,0.00,0.00,100.00,1,Vintage Jacket,100.00,Jean FX,5 Rue FX,Lyon,FR,69001\n" +
            $"#HIST-FX-RATIO,fx@example.com,2023-08-16T10:00:00Z,paid,fulfilled,{foreignCurrency},,{storeCurrency},222.00,200.00,0.00,0.00,200.00,1,Vintage Coat,200.00,Jean FX,5 Rue FX,Lyon,FR,69001\n";

        var session = (await UploadCsvAsync(dataSyncService, "historical-fx-orders.csv", csv)).ResultObject!;
        var opts = session.Options;
        opts.DefaultWarehouseId = warehouse.Id;
        await dataSyncService.UpdateSessionAsync(session.Id, new UpdateDataSyncSessionDto { Options = opts });

        var run = await CommitAndProcessAsync(dataSyncService, session.Id);
        run.Status.ShouldBe(DataSyncRunStatus.Completed);
        run.ItemsCreated.ShouldBe(2);
        run.ErrorCount.ShouldBe(0);

        await using var db = _fixture.CreateDbContext();
        var inv1 = await db.Invoices.AsNoTracking().SingleAsync(i => i.InvoiceNumber == "#HIST-FX-1");
        inv1.CurrencyCode.ShouldBe(foreignCurrency);
        inv1.StoreCurrencyCode.ShouldBe(storeCurrency);
        inv1.PricingExchangeRate.ShouldBe(1.085m);
        inv1.PricingExchangeRateSource.ShouldBe("historical-import");
        inv1.Total.ShouldBe(100.00m);
        inv1.TotalInStoreCurrency.ShouldBe(108.50m);

        var inv2 = await db.Invoices.AsNoTracking().SingleAsync(i => i.InvoiceNumber == "#HIST-FX-RATIO");
        inv2.PricingExchangeRate.ShouldBe(1.11m);
        inv2.PricingExchangeRateSource.ShouldBe("historical-import");
        inv2.Total.ShouldBe(200.00m);
        inv2.TotalInStoreCurrency.ShouldBe(222.00m);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private async Task<(Core.Warehouses.Models.Warehouse Warehouse, Core.Accounting.Models.TaxGroup TaxGroup)> SeedCatalogPrereqsAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main Warehouse");
        var taxGroup = builder.CreateTaxGroup("Standard VAT", 20m);
        await builder.SaveChangesAsync();
        return (warehouse, taxGroup);
    }

    private static ShopifyAdminApiSourceAdapter CreateShopifyAdapter(HttpMessageHandler handler)
    {
        var clientFactory = new Mock<IHttpClientFactory>();
        clientFactory.Setup(f => f.CreateClient(ShopifyAdminApiSourceAdapter.HttpClientName))
            .Returns(new HttpClient(handler));
        return new ShopifyAdminApiSourceAdapter(clientFactory.Object, NullLogger<ShopifyAdminApiSourceAdapter>.Instance);
    }

    private static async Task<Core.Shared.Models.CrudResult<DataSyncSessionDto>> UploadCsvAsync(
        IDataSyncService service,
        string fileName,
        string csv)
    {
        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        return await service.CreateSessionFromUploadAsync(new CreateDataSyncUploadSessionParameters
        {
            FileName = fileName,
            Content = ms
        });
    }

    private static async Task<DataSyncRunDto> CommitAndProcessAsync(IDataSyncService service, Guid sessionId)
    {
        var commit = await service.CommitSessionAsync(sessionId, "test-user", "Test Admin");
        commit.Success.ShouldBeTrue(string.Join("; ", commit.Messages.Select(m => m.Message)));
        var queuedRunId = commit.ResultObject!.Id;

        var processed = await service.TryProcessNextQueuedRunAsync();
        processed.ShouldBeTrue();

        return (await service.GetRunAsync(queuedRunId))!;
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
