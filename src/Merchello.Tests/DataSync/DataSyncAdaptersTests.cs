using System.Net;
using System.Text;
using Merchello.Core.DataSync.Adapters;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

public class DataSyncAdaptersTests
{
    [Fact]
    public void ShopifyCsvSourceAdapter_DetectsAllFourShopifyExportTypesAndMapsPluralBarcodes()
    {
        var adapter = new ShopifyCsvSourceAdapter();

        // Products (including 2026 Variant Barcodes plural + packed dims + metafields)
        string[] productHeaders =
        [
            "Handle", "Title", "Body (HTML)", "Variant SKU", "Variant Barcodes", "Variant Price",
            "Variant Packed Length", "Included / United Kingdom", "Color (product.metafields.shopify.color-pattern)"
        ];
        adapter.CanDetect(productHeaders, out var prodEntity, out var prodConf).ShouldBeTrue();
        prodEntity.ShouldBe(DataSyncEntityType.Products);
        prodConf.ShouldBeGreaterThan(0.9);

        var prodMappings = adapter.SuggestMappings(DataSyncEntityType.Products, productHeaders, []);
        prodMappings.Single(m => m.SourceHeader == "Variant Barcodes").TargetField.ShouldBe("VariantBarcode");
        prodMappings.Single(m => m.SourceHeader == "Variant Packed Length").TargetField.ShouldBe("VariantPackedLength");

        // Inventory
        string[] invHeaders = ["Handle", "SKU", "Location", "Available (not editable)", "On hand (current)"];
        adapter.CanDetect(invHeaders, out var invEntity, out _).ShouldBeTrue();
        invEntity.ShouldBe(DataSyncEntityType.Inventory);

        // Customers
        string[] custHeaders = ["Customer ID", "First Name", "Last Name", "Email", "Accepts Email Marketing", "Accepts WhatsApp Marketing"];
        adapter.CanDetect(custHeaders, out var custEntity, out _).ShouldBeTrue();
        custEntity.ShouldBe(DataSyncEntityType.Customers);
        var custMappings = adapter.SuggestMappings(DataSyncEntityType.Customers, custHeaders, []);
        custMappings.Single(m => m.SourceHeader == "Accepts WhatsApp Marketing").TargetField.ShouldBe("AcceptsWhatsAppMarketing");

        // Orders
        string[] orderHeaders = ["Name", "Email", "Financial Status", "Fulfillment Status", "Lineitem quantity", "Lineitem name", "Payment References"];
        adapter.CanDetect(orderHeaders, out var orderEntity, out _).ShouldBeTrue();
        orderEntity.ShouldBe(DataSyncEntityType.Orders);
    }

    [Fact]
    public void GenericCsvSourceAdapter_MapsArbitraryPlatformColumnsViaSynonyms()
    {
        var adapter = new GenericCsvSourceAdapter();
        string[] headers = ["slug", "product_name", "sku", "regular_price", "ean13", "stock_quantity"];
        var mappings = adapter.SuggestMappings(DataSyncEntityType.Products, headers, []);

        mappings.Single(m => m.SourceHeader == "slug").TargetField.ShouldBe("Handle");
        mappings.Single(m => m.SourceHeader == "product_name").TargetField.ShouldBe("Title");
        mappings.Single(m => m.SourceHeader == "sku").TargetField.ShouldBe("VariantSku");
        mappings.Single(m => m.SourceHeader == "regular_price").TargetField.ShouldBe("VariantPrice");
        mappings.Single(m => m.SourceHeader == "ean13").TargetField.ShouldBe("VariantBarcode");
        mappings.Single(m => m.SourceHeader == "stock_quantity").TargetField.ShouldBe("VariantInventoryQty");
    }

    [Fact]
    public async Task ShopifyAdminApiSourceAdapter_PullsOrdersWithTrackingFromGraphQl()
    {
        const string graphQlResponse = """
        {
          "data": {
            "orders": {
              "pageInfo": { "hasNextPage": false, "endCursor": null },
              "nodes": [
                {
                  "id": "gid://shopify/Order/99001",
                  "name": "JITS-9001",
                  "email": "test.buyer@example.com",
                  "phone": "+447700900123",
                  "createdAt": "2025-05-01T12:00:00Z",
                  "cancelledAt": null,
                  "displayFinancialStatus": "PAID",
                  "displayFulfillmentStatus": "FULFILLED",
                  "currencyCode": "USD",
                  "note": "Handle with care",
                  "tags": ["vip"],
                  "sourceName": "web",
                  "discountCodes": [],
                  "taxesIncluded": true,
                  "subtotalPriceSet": { "shopMoney": { "amount": "65.00" } },
                  "totalShippingPriceSet": { "shopMoney": { "amount": "10.00" } },
                  "totalTaxSet": { "shopMoney": { "amount": "0.00" } },
                  "totalDiscountsSet": { "shopMoney": { "amount": "0.00" } },
                  "totalPriceSet": { "shopMoney": { "amount": "75.00" } },
                  "totalRefundedSet": { "shopMoney": { "amount": "0.00" } },
                  "totalOutstandingSet": { "shopMoney": { "amount": "0.00" } },
                  "shippingLine": { "title": "Tracked Express" },
                  "billingAddress": { "name": "Test Buyer", "address1": "1 High St", "city": "London", "countryCodeV2": "GB", "zip": "SW1A 1AA" },
                  "shippingAddress": { "name": "Test Buyer", "address1": "1 High St", "city": "London", "countryCodeV2": "GB", "zip": "SW1A 1AA" },
                  "transactions": [{ "gateway": "shopify_payments", "kind": "SALE", "status": "SUCCESS", "processedAt": "2025-05-01T12:00:05Z", "authorizationCode": "AUTH-1" }],
                  "fulfillments": [{ "createdAt": "2025-05-02T09:00:00Z", "status": "SUCCESS", "trackingInfo": [{ "number": "RM123456GB", "company": "Royal Mail", "url": "https://track.example.com/RM123456GB" }] }],
                  "lineItems": {
                    "nodes": [
                      {
                        "name": "Ryujin Black Belt - A2",
                        "sku": "RYU-A2",
                        "quantity": 1,
                        "taxable": true,
                        "requiresShipping": true,
                        "fulfillmentStatus": "FULFILLED",
                        "originalUnitPriceSet": { "shopMoney": { "amount": "65.00" } },
                        "totalDiscountSet": { "shopMoney": { "amount": "0.00" } }
                      }
                    ]
                  }
                }
              ]
            }
          }
        }
        """;

        var query = string.Empty;
        var handler = new StubHttpHandler(request =>
        {
            query = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(graphQlResponse, Encoding.UTF8, "application/json")
            };
        });

        var clientFactory = new Mock<IHttpClientFactory>();
        clientFactory.Setup(f => f.CreateClient(ShopifyAdminApiSourceAdapter.HttpClientName))
            .Returns(new HttpClient(handler));

        var adapter = new ShopifyAdminApiSourceAdapter(clientFactory.Object, NullLogger<ShopifyAdminApiSourceAdapter>.Instance);
        var doc = await adapter.PullFromApiAsync(new ShopifyGraphQlPullRequestDto
        {
            StoreDomain = "example-store.myshopify.com",
            AccessToken = "shpat_test_token_never_persisted",
            EntityType = DataSyncEntityType.Orders
        });

        doc.ShouldNotBeNull();
        doc!.Rows.Count.ShouldBe(1);
        doc.Rows[0]["Name"].ShouldBe("JITS-9001");
        query.ShouldContain("taxesIncluded");
        doc.Rows[0]["Taxes included"].ShouldBe("true");
        adapter.SuggestMappings(DataSyncEntityType.Orders, doc.Headers, doc.Rows)
            .Single(m => m.SourceHeader == "Taxes included").TargetField.ShouldBe("TaxesIncluded");
        doc.Rows[0]["Tracking Number"].ShouldBe("RM123456GB");
        doc.Rows[0]["Tracking Company"].ShouldBe("Royal Mail");
        doc.Rows[0]["Tracking URL"].ShouldBe("https://track.example.com/RM123456GB");
    }

    [Fact]
    public void ShopifyAdminApiSourceAdapter_RejectsLocalhostAndPrivateIpDomains()
    {
        Should.Throw<InvalidOperationException>(() => ShopifyAdminApiSourceAdapter.BuildValidatedEndpoint("localhost"));
        Should.Throw<InvalidOperationException>(() => ShopifyAdminApiSourceAdapter.BuildValidatedEndpoint("127.0.0.1"));
        Should.Throw<InvalidOperationException>(() => ShopifyAdminApiSourceAdapter.BuildValidatedEndpoint("169.254.169.254"));
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
