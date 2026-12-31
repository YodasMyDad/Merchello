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

/// <summary>
/// A token without permission for a field must not lead to a column of blank cells, which could clear the values of the store.
/// </summary>
public class ShopifyApiPullPermissionTests
{
    private const string NoMorePages = "\"pageInfo\":{\"hasNextPage\":false,\"endCursor\":null}";

    [Fact]
    public async Task Products_WithoutPermissionForTheCost_HaveNoCostColumn()
    {
        var document = await PullAsync(DataSyncEntityType.Products, Products("null", "7"));

        document.Headers.ShouldNotContain("Cost per item");
        document.Headers.ShouldContain("Variant SKU");
        document.Rows.Single()["Variant Inventory Qty"].ShouldBe("7");
    }

    [Fact]
    public async Task Products_WhereSomeHaveACost_KeepTheColumn()
    {
        var document = await PullAsync(DataSyncEntityType.Products, Products("""{"amount":"4.50"}""", "7"));

        document.Headers.ShouldContain("Cost per item");
        document.Rows.Single()["Cost per item"].ShouldBe("4.50");
    }

    [Fact]
    public async Task AFieldThatShopifyRefusesWithAnError_IsLeftOut_AndTheRestIsImported()
    {
        var document = await PullAsync(DataSyncEntityType.Products, Products("null", "null", $$$"""
            [{{{Denied("inventoryItem", "unitCost")}}},{{{Denied("inventoryQuantity")}}}]
            """));

        document.Headers.ShouldNotContain("Cost per item");
        document.Headers.ShouldNotContain("Variant Inventory Qty");
        document.Rows.Single()["Variant Price"].ShouldBe("12.00");
    }

    [Fact]
    public async Task AnErrorThatIsNotAboutAnOptionalField_StillStopsThePull()
    {
        await Should.ThrowAsync<InvalidOperationException>(() => PullAsync(DataSyncEntityType.Products, Products("null", "1", $"[{Denied("sku")}]")));
        await Should.ThrowAsync<InvalidOperationException>(() => PullAsync(
            DataSyncEntityType.Products,
            Products("null", "1", $$$"""[{{{Denied("unitCost")}}},{"message":"Internal error"}]""")));
    }

    [Fact]
    public async Task Customers_WithoutPermissionForPersonalFields_HaveOnlyTheColumnsThatShopifyAnswered()
    {
        var document = await PullAsync(DataSyncEntityType.Customers, $$$"""
            {"data":{"customers":{ {{{NoMorePages}}},"nodes":[
              {"id":"gid://shopify/Customer/5","email":"a@example.test","firstName":null,"lastName":null,"phone":null,"taxExempt":true,
               "note":null,"tags":[],"emailMarketingConsent":{"marketingState":"SUBSCRIBED"},"smsMarketingConsent":null,"defaultAddress":null,"addresses":[] } ] } } }
            """);

        document.Headers.ShouldBe(["Customer ID", "Email", "Accepts Email Marketing", "Tax Exempt", "Tags"], ignoreOrder: true);
    }

    [Fact]
    public async Task Inventory_WithoutCustomsDetails_HasNoColumnsForThem()
    {
        var document = await PullAsync(DataSyncEntityType.Inventory, $$$"""
            {"data":{"productVariants":{ {{{NoMorePages}}},"nodes":[
              {"sku":"A","product":{"handle":"a","title":"A"},"selectedOptions":[],
               "inventoryItem":{"id":"gid://shopify/InventoryItem/1","harmonizedSystemCode":null,"countryCodeOfOrigin":null,
                 "inventoryLevels":{ {{{NoMorePages}}},"nodes":[{"location":{"name":"Main"},"quantities":[{"name":"on_hand","quantity":9} ] } ] } } } ] } } }
            """);

        document.Headers.ShouldBe(["Handle", "Title", "SKU", "Location", "On hand (current)"], ignoreOrder: true);
        document.Rows.Single()["On hand (current)"].ShouldBe("9");
    }

    private static string Denied(params string[] field) =>
        $$$"""
        {"message":"Access denied for {{{field[^1]}}} field.","path":["products","nodes",0,"variants","nodes",0,{{{string.Join(",", field.Select(f => $"\"{f}\""))}}}],"extensions":{"code":"ACCESS_DENIED"} }
        """;

    private static string Products(string unitCost, string quantity, string errors = "[]") =>
        $$$"""
        {"errors":{{{errors}}},"data":{"products":{ {{{NoMorePages}}},"nodes":[
          {"id":"gid://shopify/Product/1","handle":"a","title":"A","descriptionHtml":"","vendor":"V","productType":"T","status":"ACTIVE","tags":[],
           "variants":{ {{{NoMorePages}}},"nodes":[
             {"sku":"A-1","price":"12.00","taxable":true,"inventoryQuantity":{{{quantity}}},"selectedOptions":[],
              "inventoryItem":{"tracked":true,"requiresShipping":true,"unitCost":{{{unitCost}}} } } ] } } ] } } }
        """;

    private static async Task<DataSyncTableDocument> PullAsync(DataSyncEntityType entityType, string response)
    {
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(f => f.CreateClient(ShopifyAdminApiSourceAdapter.HttpClientName)).Returns(() => new HttpClient(new StubHandler(response)));
        var document = await new ShopifyAdminApiSourceAdapter(clients.Object, NullLogger<ShopifyAdminApiSourceAdapter>.Instance)
            .PullFromApiAsync(new ShopifyGraphQlPullRequestDto
            {
                StoreDomain = "example-store.myshopify.com",
                AccessToken = "test-token",
                EntityType = entityType
            });
        return document.ShouldNotBeNull();
    }

    private sealed class StubHandler(string response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "application/json") });
    }
}
