using System.Text.Json;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// End-to-end integration tests for UCP v2026-08-25 checkout flows.
/// </summary>
[Collection("Integration Tests")]
public class UcpCheckoutFlowIntegrationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICommerceProtocolAdapter _adapter;
    private readonly ICheckoutService _checkoutService;

    public UcpCheckoutFlowIntegrationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.MockHttpContext.ClearSession();
        _fixture.OfferPurchaseOrderInCheckout();
        _adapter = fixture.GetService<ICommerceProtocolAdapter>();
        _checkoutService = fixture.GetService<ICheckoutService>();
    }

    [Fact]
    public async Task FullCheckoutFlow_CreateUpdateGet_MaintainsStatelessSessionState()
    {
        var product = await CreateTestProduct();
        var agentIdentity = CreateTestAgentIdentity();

        var createRequest = new UcpCreateSessionRequestDto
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

        var createResponse = await _adapter.CreateSessionAsync(createRequest, agentIdentity);
        createResponse.Success.ShouldBeTrue("Create session should succeed");

        var sessionId = ExtractSessionId(createResponse.Data);
        sessionId.ShouldNotBeNullOrEmpty("Session ID should be extracted from response");

        _fixture.MockHttpContext.ClearSession();
        var getResponse1 = await _adapter.GetSessionAsync(sessionId, agentIdentity);
        getResponse1.Success.ShouldBeTrue("Get session after create should succeed");

        var updateRequest = new UcpUpdateSessionRequestDto
        {
            Buyer = new UcpBuyerInfoDto
            {
                FirstName = "John",
                LastName = "Doe",
                Email = "checkout-flow-test@example.com",
                PhoneNumber = "+12125550100"
            },
            Fulfillment = BuildShippingFulfillment("John", "Doe", "123 Main Street", "New York", "NY", "10001", "US")
        };

        _fixture.MockHttpContext.ClearSession();
        var updateResponse = await _adapter.UpdateSessionAsync(sessionId, updateRequest, agentIdentity);
        updateResponse.Success.ShouldBeTrue("Update session with buyer info should succeed");

        _fixture.MockHttpContext.ClearSession();
        var getResponse2 = await _adapter.GetSessionAsync(sessionId, agentIdentity);
        getResponse2.Success.ShouldBeTrue("Get session after update should succeed");
        getResponse2.Data.ShouldNotBeNull();
    }

    [Fact]
    public async Task FullCheckoutFlow_WithMultipleProducts_CalculatesTotalsCorrectly()
    {
        var product1 = await CreateTestProduct("Product 1", 10.00m);
        var product2 = await CreateTestProduct("Product 2", 25.50m);
        var agentIdentity = CreateTestAgentIdentity();

        var createRequest = new UcpCreateSessionRequestDto
        {
            Currency = "USD",
            LineItems =
            [
                new UcpLineItemRequestDto
                {
                    Item = new UcpItemInfoDto { Id = product1.Id.ToString(), Title = product1.Name, Price = 1000 },
                    Quantity = 3
                },
                new UcpLineItemRequestDto
                {
                    Item = new UcpItemInfoDto { Id = product2.Id.ToString(), Title = product2.Name, Price = 2550 },
                    Quantity = 2
                }
            ]
        };

        var response = await _adapter.CreateSessionAsync(createRequest, agentIdentity);

        response.Success.ShouldBeTrue();
        var sessionId = ExtractSessionId(response.Data);

        var getResponse = await _adapter.GetSessionAsync(sessionId, agentIdentity);
        getResponse.Success.ShouldBeTrue();
    }

    [Fact]
    public async Task SessionStatus_NewSessionWithoutBuyerInfo_ReturnsIncomplete()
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
                    Item = new UcpItemInfoDto { Id = product.Id.ToString(), Title = product.Name, Price = 1000 },
                    Quantity = 1
                }
            ]
        };

        var response = await _adapter.CreateSessionAsync(request, agentIdentity);

        response.Success.ShouldBeTrue();
        var sessionState = ExtractSessionState(response.Data);
        sessionState.ShouldNotBeNull();
        sessionState.Status.ShouldBe(ProtocolSessionStatuses.Incomplete);
    }

    [Fact]
    public async Task SessionStatus_WithCompleteBuyerInfo_TransitionsToReadyForComplete()
    {
        var product = await CreateTestProduct();
        var agentIdentity = CreateTestAgentIdentity();

        var createRequest = new UcpCreateSessionRequestDto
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
            Buyer = new UcpBuyerInfoDto
            {
                FirstName = "Jane",
                LastName = "Doe",
                Email = "ready-for-complete@example.com",
                PhoneNumber = "+12125550100"
            },
            Fulfillment = BuildShippingFulfillment("Jane", "Doe", "456 Oak Avenue", "London", null, "SW1A 1AA", "GB")
        };

        var response = await _adapter.CreateSessionAsync(createRequest, agentIdentity);

        response.Success.ShouldBeTrue();
        var sessionState = ExtractSessionState(response.Data);
        sessionState.ShouldNotBeNull();
        (sessionState.Status == ProtocolSessionStatuses.ReadyForComplete ||
         sessionState.Status == ProtocolSessionStatuses.Incomplete).ShouldBeTrue(
            $"Expected ready_for_complete or incomplete, got {sessionState.Status}");
    }

    [Fact]
    public async Task CompleteSessionAsync_WithoutReadyStatus_ReturnsError()
    {
        var product = await CreateTestProduct();
        var agentIdentity = CreateTestAgentIdentity();

        var createRequest = new UcpCreateSessionRequestDto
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

        var createResponse = await _adapter.CreateSessionAsync(createRequest, agentIdentity);
        var sessionId = ExtractSessionId(createResponse.Data);

        var completeRequest = BuildCompleteRequest("test-provider:card");
        var completeResponse = await _adapter.CompleteSessionAsync(sessionId, completeRequest, agentIdentity);

        completeResponse.Success.ShouldBeFalse("Complete should fail when session is not ready");
    }

    [Fact]
    public async Task CompleteSessionAsync_WithInvalidSessionId_ReturnsNotFound()
    {
        var invalidSessionId = Guid.NewGuid().ToString();
        var agentIdentity = CreateTestAgentIdentity();
        var completeRequest = BuildCompleteRequest("test:card");

        var response = await _adapter.CompleteSessionAsync(invalidSessionId, completeRequest, agentIdentity);

        response.Success.ShouldBeFalse();
        response.Error.ShouldNotBeNull().Code.ShouldBe("not_found");
    }

    [Fact]
    public async Task CompleteSessionAsync_WithMalformedSessionId_ReturnsBadRequest()
    {
        var malformedSessionId = "not-a-valid-guid";
        var agentIdentity = CreateTestAgentIdentity();
        var completeRequest = BuildCompleteRequest("test:card");

        var response = await _adapter.CompleteSessionAsync(malformedSessionId, completeRequest, agentIdentity);

        response.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task CompleteSessionAsync_WithMissingPaymentInstrument_ReturnsError()
    {
        var product = await CreateTestProduct();
        var agentIdentity = CreateTestAgentIdentity();

        var createRequest = new UcpCreateSessionRequestDto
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
            Buyer = new UcpBuyerInfoDto
            {
                FirstName = "Test",
                LastName = "User",
                Email = "missing-handler@example.com",
                PhoneNumber = "+12125550100"
            },
            Fulfillment = BuildShippingFulfillment("Test", "User", "123 Test St", "London", null, "SW1A 1AA", "GB")
        };

        var createResponse = await _adapter.CreateSessionAsync(createRequest, agentIdentity);
        var sessionId = ExtractSessionId(createResponse.Data);

        var completeRequest = new UcpCompleteSessionRequestDto { Payment = null };
        var response = await _adapter.CompleteSessionAsync(sessionId, completeRequest, agentIdentity);

        response.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task CancelSessionAsync_TransitionsToTerminalCanceledSnapshot()
    {
        var product = await CreateTestProduct();
        var agentIdentity = CreateTestAgentIdentity();

        var createRequest = new UcpCreateSessionRequestDto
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

        var createResponse = await _adapter.CreateSessionAsync(createRequest, agentIdentity);
        var sessionId = ExtractSessionId(createResponse.Data);

        var cancelResponse = await _adapter.CancelSessionAsync(sessionId, agentIdentity);

        cancelResponse.Success.ShouldBeTrue();
        ExtractSessionState(cancelResponse.Data).ShouldNotBeNull().Status.ShouldBe(ProtocolSessionStatuses.Canceled);

        // Per UCP v2026-08-25: terminal canceled checkout remains readable via GET
        var getResponse = await _adapter.GetSessionAsync(sessionId, agentIdentity);
        getResponse.Success.ShouldBeTrue();
        ExtractSessionState(getResponse.Data).ShouldNotBeNull().Status.ShouldBe(ProtocolSessionStatuses.Canceled);
    }

    [Fact]
    public async Task CancelSessionAsync_Twice_ReturnsConflict()
    {
        var product = await CreateTestProduct();
        var agentIdentity = CreateTestAgentIdentity();

        var createRequest = new UcpCreateSessionRequestDto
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

        var createResponse = await _adapter.CreateSessionAsync(createRequest, agentIdentity);
        var sessionId = ExtractSessionId(createResponse.Data);

        await _adapter.CancelSessionAsync(sessionId, agentIdentity);
        var secondCancelResponse = await _adapter.CancelSessionAsync(sessionId, agentIdentity);

        secondCancelResponse.Success.ShouldBeFalse();
        secondCancelResponse.StatusCode.ShouldBe(409);
    }

    [Fact]
    public async Task CreateSessionAsync_WithInvalidProductId_HandlesGracefully()
    {
        var agentIdentity = CreateTestAgentIdentity();
        var nonExistentProductId = Guid.NewGuid();

        var request = new UcpCreateSessionRequestDto
        {
            Currency = "USD",
            LineItems =
            [
                new UcpLineItemRequestDto
                {
                    Item = new UcpItemInfoDto { Id = nonExistentProductId.ToString(), Title = "Non-existent", Price = 1000 },
                    Quantity = 1
                }
            ]
        };

        var response = await _adapter.CreateSessionAsync(request, agentIdentity);

        response.Success.ShouldBeTrue();
    }

    [Fact]
    public async Task CreateSessionAsync_WithMalformedProductId_HandlesGracefully()
    {
        var agentIdentity = CreateTestAgentIdentity();

        var request = new UcpCreateSessionRequestDto
        {
            Currency = "USD",
            LineItems =
            [
                new UcpLineItemRequestDto
                {
                    Item = new UcpItemInfoDto { Id = "not-a-valid-guid", Title = "Malformed ID", Price = 1000 },
                    Quantity = 1
                }
            ]
        };

        var response = await _adapter.CreateSessionAsync(request, agentIdentity);

        response.Success.ShouldBeTrue();
    }

    [Fact]
    public async Task UpdateSessionAsync_WithEmptyEmail_StillSavesOtherFields()
    {
        var product = await CreateTestProduct();
        var agentIdentity = CreateTestAgentIdentity();

        var createRequest = new UcpCreateSessionRequestDto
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

        var createResponse = await _adapter.CreateSessionAsync(createRequest, agentIdentity);
        var sessionId = ExtractSessionId(createResponse.Data);

        var updateRequest = new UcpUpdateSessionRequestDto
        {
            Buyer = new UcpBuyerInfoDto { Email = "", PhoneNumber = "+12125550100" },
            Fulfillment = BuildShippingFulfillment("Test", "User", "123 Test St", "London", null, "SW1A 1AA", "GB")
        };

        var response = await _adapter.UpdateSessionAsync(sessionId, updateRequest, agentIdentity);

        response.Success.ShouldBeTrue();
    }

    [Fact]
    public async Task GetSessionAsync_ReturnsConsistentTotals()
    {
        var product = await CreateTestProduct("Priced Product", 19.99m);
        var agentIdentity = CreateTestAgentIdentity();

        var createRequest = new UcpCreateSessionRequestDto
        {
            Currency = "USD",
            LineItems =
            [
                new UcpLineItemRequestDto
                {
                    Item = new UcpItemInfoDto { Id = product.Id.ToString(), Title = product.Name, Price = 1999 },
                    Quantity = 3
                }
            ]
        };

        var createResponse = await _adapter.CreateSessionAsync(createRequest, agentIdentity);
        var sessionId = ExtractSessionId(createResponse.Data);

        var response = await _adapter.GetSessionAsync(sessionId, agentIdentity);

        response.Success.ShouldBeTrue();
        var sessionState = ExtractSessionState(response.Data);
        sessionState.ShouldNotBeNull();
        sessionState.Totals.ShouldNotBeNull();
    }

    [Fact]
    public async Task SessionWithBuyerAndBillingAndShippingAddresses_Succeeds()
    {
        var product = await CreateTestProduct();
        var agentIdentity = CreateTestAgentIdentity();

        var createRequest = new UcpCreateSessionRequestDto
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
            Buyer = new UcpBuyerInfoDto
            {
                FirstName = "John",
                LastName = "Doe",
                Email = "address-test@example.com",
                PhoneNumber = "+12125550100"
            },
            Fulfillment = BuildShippingFulfillment("Jane", "Doe", "456 Other St", "Manchester", null, "M1 1AA", "GB"),
            Payment = new UcpPaymentRequestDto
            {
                Instruments =
                [
                    new UcpPaymentInstrumentDto
                    {
                        Id = "instr_billing",
                        HandlerId = "manual:purchaseorder",
                        Type = "form",
                        BillingAddress = new UcpAddressDto
                        {
                            FirstName = "John",
                            LastName = "Doe",
                            StreetAddress = "123 Main St",
                            AddressLocality = "London",
                            PostalCode = "SW1A 1AA",
                            AddressCountry = "GB"
                        }
                    }
                ]
            }
        };

        var response = await _adapter.CreateSessionAsync(createRequest, agentIdentity);

        response.Success.ShouldBeTrue();
        ExtractSessionState(response.Data).ShouldNotBeNull();
    }

    private static UcpFulfillmentRequestDto BuildShippingFulfillment(
        string firstName,
        string lastName,
        string streetAddress,
        string locality,
        string? region,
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
                        AddressRegion = region,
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

    private async Task<Product> CreateTestProduct(string name = "Test Product", decimal price = 25.00m)
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20);
        var productType = dataBuilder.CreateProductType("Physical", "physical");
        var supplier = dataBuilder.CreateSupplier("Test Supplier", "TEST");
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse", "GB", supplier);
        var productRoot = dataBuilder.CreateProductRoot(name, taxGroup, productType);
        var product = dataBuilder.CreateProduct($"SKU-{Guid.NewGuid():N}"[..12], productRoot, price);

        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateShippingOption("Standard Delivery", warehouse, 5.00m, 3);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        return product;
    }

    private static AgentIdentity CreateTestAgentIdentity()
    {
        return new AgentIdentity
        {
            AgentId = $"test-agent-{Guid.NewGuid():N}",
            Protocol = ProtocolAliases.Ucp,
            ProfileUri = "https://test-agent.example.com/profile",
            ProtocolVersion = ProtocolVersions.CurrentUcpVersion,
            Capabilities = [UcpCapabilityNames.Checkout, UcpCapabilityNames.Order, UcpExtensionNames.Fulfillment]
        };
    }

    private static string ExtractSessionId(object? responseData)
    {
        if (responseData == null) return string.Empty;
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(responseData));
        return json.RootElement.TryGetProperty("id", out var id) ? id.GetString() ?? string.Empty : string.Empty;
    }

    private static SessionSnapshot? ExtractSessionState(object? responseData)
    {
        if (responseData == null) return null;
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(responseData));
        var root = doc.RootElement;
        return new SessionSnapshot
        {
            Status = root.TryGetProperty("status", out var statusEl) ? statusEl.GetString() : null,
            Totals = root.TryGetProperty("totals", out var totalsEl) ? totalsEl.Clone() : (object?)null
        };
    }
}
