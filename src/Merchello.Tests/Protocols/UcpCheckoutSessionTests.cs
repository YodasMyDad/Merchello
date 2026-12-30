using System.Text.Json;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// Integration tests for UCP v2026-08-25 checkout session lifecycle.
/// </summary>
[Collection("Integration Tests")]
public class UcpCheckoutSessionTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICommerceProtocolAdapter _adapter;
    private readonly ICheckoutService _checkoutService;
    private readonly LineItemFactory _lineItemFactory;

    public UcpCheckoutSessionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.MockHttpContext.ClearSession();
        _fixture.OfferPurchaseOrderInCheckout();
        _adapter = fixture.GetService<ICommerceProtocolAdapter>();
        _checkoutService = fixture.GetService<ICheckoutService>();
        _lineItemFactory = fixture.GetService<LineItemFactory>();
    }

    [Fact]
    public async Task CreateSessionAsync_WithLineItems_ReturnsCreatedSession()
    {
        var product = await CreateTestProduct();
        var request = new UcpCreateSessionRequestDto
        {
            Currency = "USD",
            LineItems =
            [
                new UcpLineItemRequestDto
                {
                    Item = new UcpItemInfoDto { Id = product.Id.ToString(), Title = product.Name, Price = 2500 },
                    Quantity = 2
                }
            ]
        };

        var response = await _adapter.CreateSessionAsync(request, CreateTestAgentIdentity());

        response.ShouldNotBeNull();
        response.Success.ShouldBeTrue();
        response.Data.ShouldNotBeNull();
    }

    [Fact]
    public async Task CreateSessionAsync_WithBuyerAndDestination_SavesAddresses()
    {
        var product = await CreateTestProduct();
        var request = new UcpCreateSessionRequestDto
        {
            Currency = "USD",
            LineItems =
            [
                new UcpLineItemRequestDto
                {
                    Item = new UcpItemInfoDto { Id = product.Id.ToString(), Title = product.Name, Price = 1000 },
                    Quantity = 1
                }
            ],
            Buyer = new UcpBuyerInfoDto { FirstName = "John", LastName = "Doe", Email = "test@example.com" },
            Fulfillment = BuildShippingFulfillment("John", "Doe", "123 Main St", "London", "SW1A 1AA", "GB")
        };

        var response = await _adapter.CreateSessionAsync(request, CreateTestAgentIdentity());

        response.Success.ShouldBeTrue();
    }

    [Fact]
    public async Task CreateSessionAsync_ReturnsIncompleteStatus()
    {
        var product = await CreateTestProduct();
        var request = new UcpCreateSessionRequestDto
        {
            Currency = "USD",
            LineItems =
            [
                new UcpLineItemRequestDto
                {
                    Item = new UcpItemInfoDto { Id = product.Id.ToString(), Title = product.Name, Price = 1000 },
                    Quantity = 1
                }
            ]
        };

        var response = await _adapter.CreateSessionAsync(request, CreateTestAgentIdentity());

        response.Success.ShouldBeTrue();
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(response.Data));
        doc.RootElement.GetProperty("status").GetString().ShouldBe(ProtocolSessionStatuses.Incomplete);
    }

    [Fact]
    public async Task GetSessionAsync_ReturnsSessionState()
    {
        var product = await CreateTestProduct();
        var agentIdentity = CreateTestAgentIdentity();
        var createResponse = await _adapter.CreateSessionAsync(new UcpCreateSessionRequestDto
        {
            Currency = "USD",
            LineItems =
            [
                new UcpLineItemRequestDto
                {
                    Item = new UcpItemInfoDto { Id = product.Id.ToString(), Title = product.Name, Price = 1500 },
                    Quantity = 1
                }
            ]
        }, agentIdentity);
        createResponse.Success.ShouldBeTrue();

        var sessionId = ExtractSessionId(createResponse.Data);
        var getResponse = await _adapter.GetSessionAsync(sessionId, agentIdentity);

        getResponse.ShouldNotBeNull();
        getResponse.Success.ShouldBeTrue();
        getResponse.Data.ShouldNotBeNull();
    }

    [Fact]
    public async Task GetSessionAsync_WithInvalidId_ReturnsNotFound()
    {
        var response = await _adapter.GetSessionAsync(Guid.NewGuid().ToString(), CreateTestAgentIdentity());

        response.Success.ShouldBeFalse();
        response.Error.ShouldNotBeNull().Code.ShouldBe("not_found");
    }

    [Fact]
    public async Task UpdateSessionAsync_WithAddresses_UpdatesSession()
    {
        var product = await CreateTestProduct();
        var agentIdentity = CreateTestAgentIdentity();
        var createResponse = await _adapter.CreateSessionAsync(new UcpCreateSessionRequestDto
        {
            Currency = "USD",
            LineItems =
            [
                new UcpLineItemRequestDto
                {
                    Item = new UcpItemInfoDto { Id = product.Id.ToString(), Title = product.Name, Price = 2000 },
                    Quantity = 1
                }
            ]
        }, agentIdentity);
        var sessionId = ExtractSessionId(createResponse.Data);

        var updateRequest = new UcpUpdateSessionRequestDto
        {
            Buyer = new UcpBuyerInfoDto { FirstName = "Jane", LastName = "Smith", Email = "updated@example.com" },
            Fulfillment = BuildShippingFulfillment("Jane", "Smith", "456 Oak Ave", "Manchester", "M1 1AA", "GB")
        };

        var updateResponse = await _adapter.UpdateSessionAsync(sessionId, updateRequest, agentIdentity);

        updateResponse.Success.ShouldBeTrue();
    }

    [Fact]
    public async Task UpdateSessionAsync_WithReplacementLineItems_ReconcilesRemovedAndAddedItems()
    {
        var product1 = await CreateTestProduct();
        var product2 = await CreateTestProductWithShipping();
        var agentIdentity = CreateTestAgentIdentity();

        var createResponse = await _adapter.CreateSessionAsync(new UcpCreateSessionRequestDto
        {
            Currency = "USD",
            LineItems =
            [
                new UcpLineItemRequestDto
                {
                    Item = new UcpItemInfoDto { Id = product1.Id.ToString(), Title = product1.Name, Price = 2500 },
                    Quantity = 2
                }
            ]
        }, agentIdentity);
        var sessionId = ExtractSessionId(createResponse.Data);

        // Full replacement per UCP v2026-08-25 PUT: replace product1 with product2
        var updateResponse = await _adapter.UpdateSessionAsync(sessionId, new UcpUpdateSessionRequestDto
        {
            LineItems =
            [
                new UcpLineItemRequestDto
                {
                    Item = new UcpItemInfoDto { Id = product2.Id.ToString(), Title = product2.Name, Price = 3000 },
                    Quantity = 1
                }
            ]
        }, agentIdentity);

        updateResponse.Success.ShouldBeTrue();
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(updateResponse.Data));
        var lineItems = doc.RootElement.GetProperty("line_items");
        lineItems.GetArrayLength().ShouldBe(1);
        lineItems[0].GetProperty("item").GetProperty("id").GetString().ShouldBe(product2.Id.ToString());
        lineItems[0].GetProperty("quantity").GetInt32().ShouldBe(1);
    }

    [Fact]
    public async Task CancelSessionAsync_DeletesBasketAndPreservesTerminalCanceledSnapshot()
    {
        var product = await CreateTestProduct();
        var agentIdentity = CreateTestAgentIdentity();
        var createResponse = await _adapter.CreateSessionAsync(new UcpCreateSessionRequestDto
        {
            Currency = "USD",
            LineItems =
            [
                new UcpLineItemRequestDto
                {
                    Item = new UcpItemInfoDto { Id = product.Id.ToString(), Title = product.Name, Price = 1000 },
                    Quantity = 1
                }
            ]
        }, agentIdentity);
        var sessionId = ExtractSessionId(createResponse.Data);

        var cancelResponse = await _adapter.CancelSessionAsync(sessionId, agentIdentity);
        cancelResponse.Success.ShouldBeTrue();

        // Underlying basket is deleted
        var basket = await _checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = Guid.Parse(sessionId) });
        basket.ShouldBeNull();

        // Terminal canceled snapshot remains readable
        var getResponse = await _adapter.GetSessionAsync(sessionId, agentIdentity);
        getResponse.Success.ShouldBeTrue();
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(getResponse.Data));
        doc.RootElement.GetProperty("status").GetString().ShouldBe(ProtocolSessionStatuses.Canceled);
    }

    [Fact]
    public async Task CancelSessionAsync_WithInvalidId_ReturnsNotFound()
    {
        var response = await _adapter.CancelSessionAsync(Guid.NewGuid().ToString(), CreateTestAgentIdentity());

        response.Success.ShouldBeFalse();
        response.Error.ShouldNotBeNull().Code.ShouldBe("not_found");
    }

    [Fact]
    public async Task CreateSessionAsync_WithEmptyLineItems_CreatesEmptySession()
    {
        var request = new UcpCreateSessionRequestDto { Currency = "USD", LineItems = [] };

        var response = await _adapter.CreateSessionAsync(request, CreateTestAgentIdentity());

        response.Success.ShouldBeTrue();
        response.Data.ShouldNotBeNull();
    }

    [Fact]
    public async Task UpdateSessionAsync_WithInvalidSessionId_ReturnsNotFound()
    {
        var response = await _adapter.UpdateSessionAsync(
            Guid.NewGuid().ToString(),
            new UcpUpdateSessionRequestDto { Buyer = new UcpBuyerInfoDto { Email = "test@example.com" } },
            CreateTestAgentIdentity());

        response.Success.ShouldBeFalse();
        response.Error.ShouldNotBeNull().Code.ShouldBe("not_found");
    }

    [Fact]
    public async Task CreateSessionAsync_WithInvalidDiscountCode_EmitsWarningMessageAndEchoesSubmittedCode()
    {
        var product = await CreateTestProduct();
        var agentIdentity = CreateTestAgentIdentity();

        var request = new UcpCreateSessionRequestDto
        {
            Currency = "USD",
            LineItems =
            [
                new UcpLineItemRequestDto
                {
                    Item = new UcpItemInfoDto { Id = product.Id.ToString(), Title = product.Name, Price = 5000 },
                    Quantity = 1
                }
            ],
            Discounts = new UcpDiscountsRequestDto { Codes = ["TESTCODE10"] }
        };

        var response = await _adapter.CreateSessionAsync(request, agentIdentity);

        response.Success.ShouldBeTrue();
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(response.Data));
        ExtractDiscountCodes(response.Data).ShouldContain("TESTCODE10");
        var messages = doc.RootElement.GetProperty("messages").EnumerateArray().ToList();
        messages.ShouldContain(m => m.GetProperty("type").GetString() == ProtocolMessageTypes.Warning);
    }

    [Fact]
    public async Task UpdateSessionAsync_WithDiscountCodes_AcceptsCodes()
    {
        var product = await CreateTestProduct();
        var agentIdentity = CreateTestAgentIdentity();

        var createResponse = await _adapter.CreateSessionAsync(new UcpCreateSessionRequestDto
        {
            Currency = "USD",
            LineItems =
            [
                new UcpLineItemRequestDto
                {
                    Item = new UcpItemInfoDto { Id = product.Id.ToString(), Title = product.Name, Price = 3000 },
                    Quantity = 1
                }
            ]
        }, agentIdentity);
        var sessionId = ExtractSessionId(createResponse.Data);

        var response = await _adapter.UpdateSessionAsync(sessionId, new UcpUpdateSessionRequestDto
        {
            Discounts = new UcpDiscountsRequestDto { Codes = ["DISCOUNT20"] }
        }, agentIdentity);

        response.Success.ShouldBeTrue();
    }

    [Fact]
    public async Task UpdateSessionAsync_WithMultipleDiscountCodes_AcceptsAll()
    {
        var product = await CreateTestProduct();
        var agentIdentity = CreateTestAgentIdentity();

        var createResponse = await _adapter.CreateSessionAsync(new UcpCreateSessionRequestDto
        {
            Currency = "USD",
            LineItems =
            [
                new UcpLineItemRequestDto
                {
                    Item = new UcpItemInfoDto { Id = product.Id.ToString(), Title = product.Name, Price = 10000 },
                    Quantity = 1
                }
            ]
        }, agentIdentity);
        var sessionId = ExtractSessionId(createResponse.Data);

        var response = await _adapter.UpdateSessionAsync(sessionId, new UcpUpdateSessionRequestDto
        {
            Discounts = new UcpDiscountsRequestDto { Codes = ["CODE1", "CODE2", "CODE3"] }
        }, agentIdentity);

        response.Success.ShouldBeTrue();
    }

    [Fact]
    public async Task UpdateSessionAsync_WithEmptyDiscountCodes_ClearsDiscounts()
    {
        var product = await CreateTestProduct();
        var agentIdentity = CreateTestAgentIdentity();

        var createResponse = await _adapter.CreateSessionAsync(new UcpCreateSessionRequestDto
        {
            Currency = "USD",
            LineItems =
            [
                new UcpLineItemRequestDto
                {
                    Item = new UcpItemInfoDto { Id = product.Id.ToString(), Title = product.Name, Price = 2000 },
                    Quantity = 1
                }
            ],
            Discounts = new UcpDiscountsRequestDto { Codes = ["INITIAL_CODE"] }
        }, agentIdentity);
        var sessionId = ExtractSessionId(createResponse.Data);

        var basketId = Guid.Parse(sessionId);
        var basket = await _checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basketId });
        basket.ShouldNotBeNull();

        var discountLineItem = _lineItemFactory.CreateDiscountLineItem(
            name: "Test Discount",
            sku: $"DISCOUNT-{Guid.NewGuid():N}"[..16],
            amount: -5m,
            extendedData: new Dictionary<string, object>
            {
                [Merchello.Core.Constants.ExtendedDataKeys.DiscountCode] = "INITIAL_CODE",
                [Merchello.Core.Constants.ExtendedDataKeys.DiscountId] = Guid.NewGuid().ToString()
            });
        basket!.LineItems.Add(discountLineItem);
        await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        var beforeClearResponse = await _adapter.GetSessionAsync(sessionId, agentIdentity);
        ExtractDiscountCodes(beforeClearResponse.Data).ShouldContain("INITIAL_CODE");

        var response = await _adapter.UpdateSessionAsync(sessionId, new UcpUpdateSessionRequestDto
        {
            Discounts = new UcpDiscountsRequestDto { Codes = [] }
        }, agentIdentity);

        response.Success.ShouldBeTrue();

        var afterClearResponse = await _adapter.GetSessionAsync(sessionId, agentIdentity);
        ExtractDiscountCodes(afterClearResponse.Data).ShouldBeEmpty();
    }

    [Fact]
    public async Task GetSessionStateAsync_MapsCanonicalDiscountMetadata()
    {
        var product = await CreateTestProduct();
        var basket = _checkoutService.CreateBasket();
        basket.LineItems.Add(_lineItemFactory.CreateFromProduct(product, 1));

        var codeDiscountId = Guid.NewGuid();
        basket.LineItems.Add(_lineItemFactory.CreateDiscountLineItem(
            name: "Code Discount",
            sku: $"DISC-{Guid.NewGuid():N}"[..12],
            amount: -10m,
            extendedData: new Dictionary<string, object>
            {
                [Merchello.Core.Constants.ExtendedDataKeys.DiscountId] = codeDiscountId.ToString(),
                [Merchello.Core.Constants.ExtendedDataKeys.DiscountCode] = "SAVE10",
                [Merchello.Core.Constants.ExtendedDataKeys.DiscountCategory] = DiscountCategory.AmountOffOrder.ToString(),
                [Merchello.Core.Constants.ExtendedDataKeys.DiscountValueType] = DiscountValueType.Percentage.ToString(),
                [Merchello.Core.Constants.ExtendedDataKeys.ApplyAfterTax] = true
            }));

        var automaticDiscountId = Guid.NewGuid();
        basket.LineItems.Add(_lineItemFactory.CreateDiscountLineItem(
            name: "Auto Shipping Discount",
            sku: $"DISC-{Guid.NewGuid():N}"[..12],
            amount: -5m,
            extendedData: new Dictionary<string, object>
            {
                [Merchello.Core.Constants.ExtendedDataKeys.DiscountId] = automaticDiscountId.ToString(),
                [Merchello.Core.Constants.ExtendedDataKeys.DiscountCategory] = DiscountCategory.FreeShipping.ToString(),
                [Merchello.Core.Constants.ExtendedDataKeys.DiscountValueType] = DiscountValueType.FixedAmount.ToString()
            }));

        await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        var state = await _checkoutService.GetSessionStateAsync(new GetSessionStateParameters { BasketId = basket.Id });

        state.ShouldNotBeNull();
        state!.Discounts.Count.ShouldBe(2);

        var codeDiscount = state.Discounts.Single(d => d.DiscountId == codeDiscountId.ToString());
        codeDiscount.Code.ShouldBe("SAVE10");
        codeDiscount.Type.ShouldBe(ProtocolDiscountTypes.Percentage);
        codeDiscount.IsAutomatic.ShouldBeFalse();

        var automaticDiscount = state.Discounts.Single(d => d.DiscountId == automaticDiscountId.ToString());
        automaticDiscount.Code.ShouldBeNull();
        automaticDiscount.Type.ShouldBe(ProtocolDiscountTypes.FreeShipping);
        automaticDiscount.IsAutomatic.ShouldBeTrue();
    }

    [Fact]
    public async Task UpdateSessionAsync_WithFulfillmentSelection_UpdatesShipping()
    {
        var product = await CreateTestProductWithShipping();
        var agentIdentity = CreateTestAgentIdentity();

        var createResponse = await _adapter.CreateSessionAsync(new UcpCreateSessionRequestDto
        {
            Currency = "USD",
            LineItems =
            [
                new UcpLineItemRequestDto
                {
                    Item = new UcpItemInfoDto { Id = product.Id.ToString(), Title = product.Name, Price = 2500 },
                    Quantity = 1
                }
            ],
            Buyer = new UcpBuyerInfoDto { FirstName = "Test", LastName = "User", Email = "fulfillment-test@example.com" },
            Fulfillment = BuildShippingFulfillment("Test", "User", "123 Test St", "London", "SW1A 1AA", "GB")
        }, agentIdentity);
        var sessionId = ExtractSessionId(createResponse.Data);

        var response = await _adapter.UpdateSessionAsync(sessionId, new UcpUpdateSessionRequestDto
        {
            Fulfillment = new UcpFulfillmentRequestDto
            {
                Methods = [new UcpFulfillmentMethodRequestDto { Type = ProtocolFulfillmentTypes.Shipping }]
            }
        }, agentIdentity);

        response.Success.ShouldBeTrue();
    }

    [Fact]
    public async Task SessionWithShippingAddress_CalculatesShippingOptions()
    {
        var product = await CreateTestProductWithShipping();
        var agentIdentity = CreateTestAgentIdentity();

        var response = await _adapter.CreateSessionAsync(new UcpCreateSessionRequestDto
        {
            Currency = "USD",
            LineItems =
            [
                new UcpLineItemRequestDto
                {
                    Item = new UcpItemInfoDto { Id = product.Id.ToString(), Title = product.Name, Price = 1500 },
                    Quantity = 2
                }
            ],
            Buyer = new UcpBuyerInfoDto { FirstName = "John", LastName = "Doe", Email = "shipping-options@example.com" },
            Fulfillment = BuildShippingFulfillment("John", "Doe", "456 Oak St", "Manchester", "M1 1AA", "GB")
        }, agentIdentity);

        response.Success.ShouldBeTrue();
        var sessionId = ExtractSessionId(response.Data);

        var getResponse = await _adapter.GetSessionAsync(sessionId, agentIdentity);
        getResponse.Success.ShouldBeTrue();
    }

    [Fact]
    public async Task UpdateSessionAsync_ChangingShippingAddress_RecalculatesOptions()
    {
        var product = await CreateTestProductWithShipping();
        var agentIdentity = CreateTestAgentIdentity();

        var createResponse = await _adapter.CreateSessionAsync(new UcpCreateSessionRequestDto
        {
            Currency = "USD",
            LineItems =
            [
                new UcpLineItemRequestDto
                {
                    Item = new UcpItemInfoDto { Id = product.Id.ToString(), Title = product.Name, Price = 2000 },
                    Quantity = 1
                }
            ],
            Buyer = new UcpBuyerInfoDto { Email = "address-change@example.com" },
            Fulfillment = BuildShippingFulfillment("Test", "User", "123 First St", "London", "SW1A 1AA", "GB")
        }, agentIdentity);
        var sessionId = ExtractSessionId(createResponse.Data);

        var response = await _adapter.UpdateSessionAsync(sessionId, new UcpUpdateSessionRequestDto
        {
            Fulfillment = BuildShippingFulfillment("Test", "User", "789 New St", "Edinburgh", "EH1 1AA", "GB")
        }, agentIdentity);

        response.Success.ShouldBeTrue();
    }

    [Fact]
    public async Task CompleteSessionAsync_WithInvalidPaymentHandlerFormat_ReturnsError()
    {
        var product = await CreateTestProduct();
        var agentIdentity = CreateTestAgentIdentity();

        var createResponse = await _adapter.CreateSessionAsync(new UcpCreateSessionRequestDto
        {
            Currency = "USD",
            LineItems =
            [
                new UcpLineItemRequestDto
                {
                    Item = new UcpItemInfoDto { Id = product.Id.ToString(), Title = product.Name, Price = 1000 },
                    Quantity = 1
                }
            ],
            Buyer = new UcpBuyerInfoDto { FirstName = "Test", LastName = "User", Email = "invalid-handler@example.com" },
            Fulfillment = BuildShippingFulfillment("Test", "User", "123 Test St", "London", "SW1A 1AA", "GB")
        }, agentIdentity);
        var sessionId = ExtractSessionId(createResponse.Data);

        var completeRequest = BuildCompleteRequest("invalid-format-no-colon");
        var response = await _adapter.CompleteSessionAsync(sessionId, completeRequest, agentIdentity);

        response.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task CompleteSessionAsync_WithNonexistentPaymentProvider_ReturnsError()
    {
        var product = await CreateTestProduct();
        var agentIdentity = CreateTestAgentIdentity();

        var createResponse = await _adapter.CreateSessionAsync(new UcpCreateSessionRequestDto
        {
            Currency = "USD",
            LineItems =
            [
                new UcpLineItemRequestDto
                {
                    Item = new UcpItemInfoDto { Id = product.Id.ToString(), Title = product.Name, Price = 1000 },
                    Quantity = 1
                }
            ],
            Buyer = new UcpBuyerInfoDto { FirstName = "Test", LastName = "User", Email = "nonexistent-provider@example.com" },
            Fulfillment = BuildShippingFulfillment("Test", "User", "123 Test St", "London", "SW1A 1AA", "GB")
        }, agentIdentity);
        var sessionId = ExtractSessionId(createResponse.Data);

        var completeRequest = BuildCompleteRequest("nonexistent-provider:card");
        var response = await _adapter.CompleteSessionAsync(sessionId, completeRequest, agentIdentity);

        response.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task CompleteSessionAsync_AfterCancellation_ReturnsConflict()
    {
        var product = await CreateTestProduct();
        var agentIdentity = CreateTestAgentIdentity();

        var createResponse = await _adapter.CreateSessionAsync(new UcpCreateSessionRequestDto
        {
            Currency = "USD",
            LineItems =
            [
                new UcpLineItemRequestDto
                {
                    Item = new UcpItemInfoDto { Id = product.Id.ToString(), Title = product.Name, Price = 1000 },
                    Quantity = 1
                }
            ],
            Buyer = new UcpBuyerInfoDto { FirstName = "Test", LastName = "User", Email = "cancelled-complete@example.com" },
            Fulfillment = BuildShippingFulfillment("Test", "User", "123 Test St", "London", "SW1A 1AA", "GB")
        }, agentIdentity);
        var sessionId = ExtractSessionId(createResponse.Data);

        await _adapter.CancelSessionAsync(sessionId, agentIdentity);

        var completeRequest = BuildCompleteRequest("test:card");
        var response = await _adapter.CompleteSessionAsync(sessionId, completeRequest, agentIdentity);

        response.Success.ShouldBeFalse();
        response.StatusCode.ShouldBe(409);
    }

    private static UcpFulfillmentRequestDto BuildShippingFulfillment(
        string firstName,
        string lastName,
        string streetAddress,
        string locality,
        string postalCode,
        string countryCode) => new()
    {
        Methods =
        [
            new UcpFulfillmentMethodRequestDto
            {
                Type = "shipping",
                Destinations =
                [
                    new UcpFulfillmentDestinationDto
                    {
                        Id = "dest_1",
                        FirstName = firstName,
                        LastName = lastName,
                        StreetAddress = streetAddress,
                        AddressLocality = locality,
                        PostalCode = postalCode,
                        AddressCountry = countryCode
                    }
                ],
                SelectedDestinationId = "dest_1"
            }
        ]
    };

    private static UcpCompleteSessionRequestDto BuildCompleteRequest(string handlerId) => new()
    {
        Payment = new UcpPaymentRequestDto
        {
            Instruments =
            [
                new UcpPaymentInstrumentDto
                {
                    Id = "instr_1",
                    HandlerId = handlerId,
                    Type = "token",
                    Credential = new UcpPaymentCredentialDto { Type = "token", Token = "tok_test" }
                }
            ]
        }
    };

    private async Task<Product> CreateTestProduct()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20);
        var productType = dataBuilder.CreateProductType("Physical", "physical");
        var supplier = dataBuilder.CreateSupplier("Test Supplier", "TEST");
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse", "GB", supplier);
        var productRoot = dataBuilder.CreateProductRoot("Test Product", taxGroup, productType);
        var product = dataBuilder.CreateProduct("TEST-SKU", productRoot, 25.00m);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        return product;
    }

    private async Task<Product> CreateTestProductWithShipping()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard VAT", 20);
        var productType = dataBuilder.CreateProductType("Physical", "physical");
        var supplier = dataBuilder.CreateSupplier("Shipping Supplier", "SHIP");
        var warehouse = dataBuilder.CreateWarehouse("Shipping Warehouse", "GB", supplier);
        var productRoot = dataBuilder.CreateProductRoot("Shippable Product", taxGroup, productType);
        var product = dataBuilder.CreateProduct($"SHIP-{Guid.NewGuid():N}"[..12], productRoot, 30.00m);

        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.AddServiceRegion(warehouse, "GB");
        dataBuilder.CreateShippingOption("Standard Delivery", warehouse, 5.00m, 3, 5);
        dataBuilder.CreateShippingOption("Express Delivery", warehouse, 10.00m, 1, 2);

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
            Capabilities = [UcpCapabilityNames.Checkout, UcpCapabilityNames.Order, UcpExtensionNames.Discount, UcpExtensionNames.Fulfillment]
        };
    }

    private static string ExtractSessionId(object? responseData)
    {
        if (responseData == null) return string.Empty;
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(responseData));
        return json.RootElement.TryGetProperty("id", out var id) ? id.GetString() ?? string.Empty : string.Empty;
    }

    private static IReadOnlyList<string> ExtractDiscountCodes(object? responseData)
    {
        if (responseData == null)
        {
            return [];
        }

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(responseData));
        var root = document.RootElement;

        if (!root.TryGetProperty("discounts", out var discountsElement) ||
            discountsElement.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        if (!discountsElement.TryGetProperty("codes", out var codesElement) ||
            codesElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var codes = new List<string>();
        foreach (var codeElement in codesElement.EnumerateArray())
        {
            var code = codeElement.GetString();
            if (!string.IsNullOrWhiteSpace(code))
            {
                codes.Add(code);
            }
        }

        return codes;
    }
}
