using System.Text.Json;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Core.Protocols.UCP.Models;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// Integration tests for UCP v2026-08-25 Cart capability.
/// </summary>
[Collection("Integration Tests")]
public class UcpCartTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICommerceProtocolAdapter _adapter;
    private readonly ICheckoutService _checkoutService;
    private readonly LineItemFactory _lineItemFactory;

    public UcpCartTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.MockHttpContext.ClearSession();
        _adapter = fixture.GetService<ICommerceProtocolAdapter>();
        _checkoutService = fixture.GetService<ICheckoutService>();
        _lineItemFactory = fixture.GetService<LineItemFactory>();
    }

    [Fact]
    public async Task CreateCartAsync_ReturnsCreated_WithNoPaymentHandlers()
    {
        var product = await CreateTestProduct();
        var request = new UcpCreateCartRequestDto
        {
            Currency = "USD",
            LineItems =
            [
                new UcpLineItemRequestDto
                {
                    Item = new UcpItemInfoDto
                    {
                        Id = product.Id.ToString(),
                        Title = product.Name,
                        Price = 2500
                    },
                    Quantity = 2
                }
            ]
        };

        var response = await _adapter.CreateCartAsync(request, CreateTestAgentIdentity());

        response.ShouldNotBeNull();
        response.Success.ShouldBeTrue();
        response.StatusCode.ShouldBe(201);
        response.Data.ShouldNotBeNull();

        var json = SerializeToJsonElement(response.Data);
        json.TryGetProperty("ucp", out var ucpElement).ShouldBeTrue();
        if (ucpElement.TryGetProperty("payment_handlers", out var handlers))
        {
            handlers.ValueKind.ShouldBe(JsonValueKind.Null);
        }

        json.TryGetProperty("line_items", out var lineItems).ShouldBeTrue();
        lineItems.GetArrayLength().ShouldBe(1);
    }

    [Fact]
    public async Task GetCartAsync_ReturnsOk_ForValidCartId()
    {
        var product = await CreateTestProduct();
        var agent = CreateTestAgentIdentity();
        var createResponse = await _adapter.CreateCartAsync(
            new UcpCreateCartRequestDto
            {
                Currency = "USD",
                LineItems =
                [
                    new UcpLineItemRequestDto
                    {
                        Item = new UcpItemInfoDto
                        {
                            Id = product.Id.ToString(),
                            Title = product.Name,
                            Price = 1000
                        },
                        Quantity = 1
                    }
                ]
            },
            agent);

        var cartId = ExtractId(createResponse.Data);

        // Clear session to verify stateless durability
        _fixture.MockHttpContext.ClearSession();

        var response = await _adapter.GetCartAsync(cartId, agent);

        response.Success.ShouldBeTrue();
        response.StatusCode.ShouldBe(200);

        var json = SerializeToJsonElement(response.Data);
        json.TryGetProperty("id", out var idElement).ShouldBeTrue();
        idElement.GetString().ShouldBe(cartId);
    }

    [Fact]
    public async Task GetCartAsync_ReturnsNotFound_ForInvalidId()
    {
        var response = await _adapter.GetCartAsync(Guid.NewGuid().ToString(), CreateTestAgentIdentity());

        response.Success.ShouldBeFalse();
        response.StatusCode.ShouldBe(404);
    }

    [Fact]
    public async Task UpdateCartAsync_AppliesLineItemChanges()
    {
        var product = await CreateTestProduct();
        var agent = CreateTestAgentIdentity();
        var createResponse = await _adapter.CreateCartAsync(
            new UcpCreateCartRequestDto
            {
                Currency = "USD",
                LineItems =
                [
                    new UcpLineItemRequestDto
                    {
                        Item = new UcpItemInfoDto
                        {
                            Id = product.Id.ToString(),
                            Title = product.Name,
                            Price = 1000
                        },
                        Quantity = 1
                    }
                ]
            },
            agent);

        var cartId = ExtractId(createResponse.Data);
        var lineItemId = ExtractFirstLineItemId(createResponse.Data);

        var updateRequest = new UcpUpdateCartRequestDto
        {
            LineItems =
            [
                new UcpLineItemRequestDto
                {
                    Id = lineItemId,
                    Item = new UcpItemInfoDto
                    {
                        Id = product.Id.ToString(),
                        Title = product.Name,
                        Price = 1000
                    },
                    Quantity = 3
                }
            ]
        };

        var response = await _adapter.UpdateCartAsync(cartId, updateRequest, agent);

        response.Success.ShouldBeTrue();
        response.StatusCode.ShouldBe(200);

        var json = SerializeToJsonElement(response.Data);
        json.TryGetProperty("line_items", out var lineItems).ShouldBeTrue();
        lineItems.GetArrayLength().ShouldBe(1);
        lineItems[0].GetProperty("quantity").GetInt32().ShouldBe(3);
    }

    [Fact]
    public async Task CancelCartAsync_DeletesAndReturnsFinalCartState()
    {
        var product = await CreateTestProduct();
        var agent = CreateTestAgentIdentity();
        var createResponse = await _adapter.CreateCartAsync(
            new UcpCreateCartRequestDto
            {
                Currency = "USD",
                LineItems =
                [
                    new UcpLineItemRequestDto
                    {
                        Item = new UcpItemInfoDto
                        {
                            Id = product.Id.ToString(),
                            Title = product.Name,
                            Price = 500
                        },
                        Quantity = 1
                    }
                ]
            },
            agent);

        var cartId = ExtractId(createResponse.Data);

        var response = await _adapter.CancelCartAsync(cartId, agent);

        response.Success.ShouldBeTrue();
        response.StatusCode.ShouldBe(200);

        // Per UCP v2026-08-25 cart/index.md: cancel_cart returns final pre-deletion Cart state
        var json = SerializeToJsonElement(response.Data);
        json.GetProperty("id").GetString().ShouldBe(cartId);
        json.GetProperty("currency").GetString().ShouldBe("USD");
        json.GetProperty("line_items").GetArrayLength().ShouldBe(1);
        json.TryGetProperty("totals", out _).ShouldBeTrue();

        // Subsequent GET returns 404
        var getResponse = await _adapter.GetCartAsync(cartId, agent);
        getResponse.Success.ShouldBeFalse();
        getResponse.StatusCode.ShouldBe(404);
    }

    [Fact]
    public async Task CreateSessionAsync_WithCartId_ConvertsCartToCheckoutIdempotently()
    {
        var product = await CreateTestProduct();
        var agent = CreateTestAgentIdentity();
        var cartResponse = await _adapter.CreateCartAsync(
            new UcpCreateCartRequestDto
            {
                Currency = "USD",
                LineItems =
                [
                    new UcpLineItemRequestDto
                    {
                        Item = new UcpItemInfoDto
                        {
                            Id = product.Id.ToString(),
                            Title = product.Name,
                            Price = 2000
                        },
                        Quantity = 1
                    }
                ]
            },
            agent);

        cartResponse.Success.ShouldBeTrue();
        var cartId = ExtractId(cartResponse.Data);

        var checkoutRequest = new UcpCreateSessionRequestDto { CartId = cartId };
        var response = await _adapter.CreateSessionAsync(checkoutRequest, agent);

        response.Success.ShouldBeTrue();
        response.StatusCode.ShouldBe(201);

        var sessionId = ExtractId(response.Data);
        sessionId.ShouldBe(cartId);

        var json = SerializeToJsonElement(response.Data);
        json.TryGetProperty("ucp", out var ucpElement).ShouldBeTrue();
        ucpElement.TryGetProperty("payment_handlers", out var handlers).ShouldBeTrue();
        handlers.ValueKind.ShouldBe(JsonValueKind.Object);

        // Second call with same cart_id returns existing active checkout idempotently
        var secondResponse = await _adapter.CreateSessionAsync(checkoutRequest, agent);
        secondResponse.Success.ShouldBeTrue();
        ExtractId(secondResponse.Data).ShouldBe(sessionId);
    }

    [Fact]
    public async Task Manifest_IncludesCartCapability_WhenEnabled()
    {
        var manifest = await _adapter.GenerateManifestAsync() as UcpManifest;

        manifest.ShouldNotBeNull();
        manifest!.Ucp.Capabilities.ContainsKey(UcpCapabilityNames.Cart).ShouldBeTrue();

        var cartCapability = manifest.Ucp.Capabilities[UcpCapabilityNames.Cart].First();
        cartCapability.Version.ShouldBe(ProtocolVersions.CurrentUcpVersion);
        cartCapability.Spec.ShouldNotBeNull();
        cartCapability.Spec!.ShouldContain("cart");
    }

    [Fact]
    public async Task GetCartAsync_DifferentAgent_ReturnsForbiddenOrNotFound()
    {
        var product = await CreateTestProduct();
        var ownerAgent = CreateTestAgentIdentity();
        var otherAgent = CreateTestAgentIdentity();

        var createResponse = await _adapter.CreateCartAsync(
            new UcpCreateCartRequestDto
            {
                Currency = "USD",
                LineItems =
                [
                    new UcpLineItemRequestDto
                    {
                        Item = new UcpItemInfoDto
                        {
                            Id = product.Id.ToString(),
                            Title = product.Name,
                            Price = 1000
                        },
                        Quantity = 1
                    }
                ]
            },
            ownerAgent);

        createResponse.Success.ShouldBeTrue();
        var cartId = ExtractId(createResponse.Data);

        var getResponse = await _adapter.GetCartAsync(cartId, otherAgent);
        getResponse.Success.ShouldBeFalse();
        getResponse.StatusCode.ShouldBeOneOf(403, 404);
    }

    private async Task<Product> CreateTestProduct()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20);
        var productType = dataBuilder.CreateProductType("Physical", "physical");
        var supplier = dataBuilder.CreateSupplier("Test Supplier", "TEST");
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse", "GB", supplier);
        var productRoot = dataBuilder.CreateProductRoot("Cart Test Product", taxGroup, productType);
        var product = dataBuilder.CreateProduct($"CART-{Guid.NewGuid():N}"[..12], productRoot, 25.00m);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        return product;
    }

    private static AgentIdentity CreateTestAgentIdentity()
    {
        return new AgentIdentity
        {
            AgentId = Guid.NewGuid().ToString(),
            Protocol = ProtocolAliases.Ucp,
            ProfileUri = "https://test-agent.example.com/profile",
            ProtocolVersion = ProtocolVersions.CurrentUcpVersion,
            Capabilities =
            [
                UcpCapabilityNames.Checkout,
                UcpCapabilityNames.Cart,
                UcpCapabilityNames.Order
            ],
            CapabilityVersions = new Dictionary<string, IReadOnlyList<string>>
            {
                [UcpCapabilityNames.Checkout] = [ProtocolVersions.CurrentUcpVersion],
                [UcpCapabilityNames.Cart] = [ProtocolVersions.CurrentUcpVersion],
                [UcpCapabilityNames.Order] = [ProtocolVersions.CurrentUcpVersion]
            }
        };
    }

    private static string ExtractId(object? responseData)
    {
        if (responseData == null) return string.Empty;
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(responseData));
        return json.RootElement.TryGetProperty("id", out var id) ? id.GetString() ?? string.Empty : string.Empty;
    }

    private static string ExtractFirstLineItemId(object? responseData)
    {
        if (responseData == null) return string.Empty;
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(responseData));
        if (json.RootElement.TryGetProperty("line_items", out var items) && items.GetArrayLength() > 0)
        {
            return items[0].TryGetProperty("id", out var id) ? id.GetString() ?? string.Empty : string.Empty;
        }
        return string.Empty;
    }

    private static JsonElement SerializeToJsonElement(object? data)
    {
        var jsonString = JsonSerializer.Serialize(data);
        return JsonDocument.Parse(jsonString).RootElement;
    }
}
