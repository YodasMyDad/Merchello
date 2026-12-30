using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Core.Protocols.UCP.Models;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Merchello.Core.Protocols.Webhooks;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// Integration tests for UCP v2026-08-25 Buyer Consent and AP2 Mandates extensions.
/// </summary>
[Collection("Integration Tests")]
public class UcpBuyerConsentAndAp2Tests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICommerceProtocolAdapter _adapter;
    private readonly ProtocolSettings _protocolSettings;

    public UcpBuyerConsentAndAp2Tests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.MockHttpContext.ClearSession();
        _adapter = fixture.GetService<ICommerceProtocolAdapter>();
        _protocolSettings = fixture.GetService<IOptions<ProtocolSettings>>().Value;
    }

    [Fact]
    public async Task BuyerConsent_EmitsDefaults_PersistsPlatformOverrides_AndValidatesSmsPhoneDependency()
    {
        var prevBuyerConsent = _protocolSettings.Ucp.Extensions.BuyerConsent;
        _protocolSettings.Ucp.Extensions.BuyerConsent = true;

        try
        {
            var product = await CreateShippableProductAsync();
            var agent = new AgentIdentity
            {
                AgentId = $"consent-agent-{Guid.NewGuid():N}",
                ProfileUri = "https://agent.example.com/profile",
                Protocol = ProtocolAliases.Ucp,
                ProtocolVersion = ProtocolVersions.CurrentUcpVersion,
                Capabilities =
                [
                    UcpCapabilityNames.Checkout,
                    UcpExtensionNames.Fulfillment,
                    UcpExtensionNames.BuyerConsent
                ]
            };

            // 1. Create with SMS marketing granted WITHOUT phone_number -> recoverable consent_invalid message
            var createResponse = await _adapter.CreateSessionAsync(new UcpCreateSessionRequestDto
            {
                Currency = "USD",
                LineItems = [new UcpLineItemRequestDto { Item = new UcpItemInfoDto { Id = product.Id.ToString(), Title = product.Name, Price = 2500 }, Quantity = 1 }],
                Buyer = new UcpBuyerInfoDto
                {
                    FirstName = "Consent",
                    LastName = "Tester",
                    Email = "consent@example.com",
                    Consent = new Dictionary<string, UcpConsentPurposeDto>
                    {
                        [UcpConsentPurposeNames.Marketing] = new()
                        {
                            Granted = true,
                            Source = "platform",
                            Segments = new Dictionary<string, UcpConsentSegmentDto>
                            {
                                [UcpConsentPurposeNames.MarketingSms] = new() { Granted = true, Source = "platform" }
                            }
                        },
                        [UcpConsentPurposeNames.Analytics] = new() { Granted = true, Source = "platform" }
                    }
                }
            }, agent);

            createResponse.Success.ShouldBeTrue();
            using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(createResponse.Data)))
            {
                var root = doc.RootElement;
                var consent = root.GetProperty("buyer").GetProperty("consent");
                consent.GetProperty(UcpConsentPurposeNames.Marketing).GetProperty("granted").GetBoolean().ShouldBeTrue();
                consent.GetProperty(UcpConsentPurposeNames.Analytics).GetProperty("granted").GetBoolean().ShouldBeTrue();
                consent.GetProperty(UcpConsentPurposeNames.Preferences).GetProperty("source").GetString().ShouldBe("business");

                var messages = root.GetProperty("messages").EnumerateArray().ToList();
                messages.ShouldContain(m =>
                    m.GetProperty("code").GetString() == ProtocolMessageCodes.ConsentInvalid &&
                    m.GetProperty("path").GetString() == "$.buyer.phone_number");
            }

            var sessionId = ExtractId(createResponse.Data);
            _fixture.MockHttpContext.ClearSession();

            // 2. Supply phone_number on update -> consent persists and consent_invalid clears
            var updateResponse = await _adapter.UpdateSessionAsync(sessionId, new UcpUpdateSessionRequestDto
            {
                Buyer = new UcpBuyerInfoDto { PhoneNumber = "+14155550199" }
            }, agent);

            updateResponse.Success.ShouldBeTrue();
            using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(updateResponse.Data)))
            {
                var root = doc.RootElement;
                root.GetProperty("buyer").GetProperty("consent").GetProperty(UcpConsentPurposeNames.Analytics).GetProperty("granted").GetBoolean().ShouldBeTrue();
                if (root.TryGetProperty("messages", out var msgs))
                {
                    msgs.EnumerateArray().Any(m => m.GetProperty("code").GetString() == ProtocolMessageCodes.ConsentInvalid).ShouldBeFalse();
                }
            }
        }
        finally
        {
            _protocolSettings.Ucp.Extensions.BuyerConsent = prevBuyerConsent;
        }
    }

    [Fact]
    public async Task Ap2Mandates_EmbedsMerchantAuthorization_AndBlocksCompleteWithoutMandate()
    {
        var prevAp2 = _protocolSettings.Ucp.Extensions.Ap2Mandates;
        _protocolSettings.Ucp.Extensions.Ap2Mandates = true;

        try
        {
            ConfigureManualProvider();
            var product = await CreateShippableProductAsync();
            var agent = new AgentIdentity
            {
                AgentId = $"ap2-agent-{Guid.NewGuid():N}",
                ProfileUri = "https://ap2-agent.example.com/profile",
                Protocol = ProtocolAliases.Ucp,
                ProtocolVersion = ProtocolVersions.CurrentUcpVersion,
                Capabilities =
                [
                    UcpCapabilityNames.Checkout,
                    UcpExtensionNames.Fulfillment,
                    UcpExtensionNames.Ap2Mandates
                ]
            };

            var createResponse = await _adapter.CreateSessionAsync(new UcpCreateSessionRequestDto
            {
                Currency = "USD",
                LineItems = [new UcpLineItemRequestDto { Item = new UcpItemInfoDto { Id = product.Id.ToString(), Title = product.Name, Price = 2500 }, Quantity = 1 }],
                Buyer = new UcpBuyerInfoDto { FirstName = "Ap2", LastName = "Buyer", Email = "ap2@example.com", PhoneNumber = "+12125550100" },
                Fulfillment = new UcpFulfillmentRequestDto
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
                                    FirstName = "Ap2",
                                    LastName = "Buyer",
                                    StreetAddress = "123 Main St",
                                    AddressLocality = "Austin",
                                    AddressRegion = "TX",
                                    PostalCode = "78701",
                                    AddressCountry = "US"
                                }
                            ],
                            SelectedDestinationId = "dest_1"
                        }
                    ]
                }
            }, agent);

            createResponse.Success.ShouldBeTrue();
            var responseJson = JsonSerializer.Serialize(createResponse.Data);
            var responseNode = JsonNode.Parse(responseJson)!.AsObject();

            // Merchant authorization detached JWS must be embedded when AP2 is negotiated
            var merchantAuth = responseNode["ap2"]?["merchant_authorization"]?.GetValue<string>();
            merchantAuth.ShouldNotBeNullOrWhiteSpace();
            merchantAuth!.Split('.').Length.ShouldBe(3);

            // Verify merchant_authorization cryptographically against store's published public keys!
            var keyStore = _fixture.GetService<ISigningKeyStore>();
            var httpSigner = _fixture.GetService<IUcpHttpMessageSigner>();
            var merchantKeys = (await keyStore.GetPublicKeysAsync())
                .Select(k => new UcpSigningKey
                {
                    Kid = k.Kid!,
                    Kty = k.Kty!,
                    Crv = k.Crv,
                    X = k.X,
                    Y = k.Y,
                    Use = k.Use ?? "sig",
                    Alg = k.Alg ?? "ES256"
                })
                .ToList();

            var payloadWithoutAp2 = responseNode.DeepClone().AsObject();
            payloadWithoutAp2.Remove("ap2");
            httpSigner.VerifyAp2MerchantAuthorization(payloadWithoutAp2, merchantAuth, merchantKeys).ShouldBeTrue();

            var sessionId = responseNode["id"]!.GetValue<string>();

            // Attempting complete WITHOUT ap2.checkout_mandate must fail with mandate_required!
            var missingMandateResponse = await _adapter.CompleteSessionAsync(sessionId, new UcpCompleteSessionRequestDto
            {
                Payment = new UcpPaymentRequestDto
                {
                    Instruments =
                    [
                        new UcpPaymentInstrumentDto
                        {
                            Id = "instr_1",
                            HandlerId = "manual:purchaseorder",
                            Type = "form",
                            Credential = new UcpPaymentCredentialDto { Type = "form" }
                        }
                    ]
                }
            }, agent);

            missingMandateResponse.Success.ShouldBeFalse();
            missingMandateResponse.Error.ShouldNotBeNull().Code.ShouldBe(ProtocolMessageCodes.MandateRequired);
        }
        finally
        {
            _protocolSettings.Ucp.Extensions.Ap2Mandates = prevAp2;
            _fixture.ResetMocks();
        }
    }

    private void ConfigureManualProvider()
    {
        var providerMock = new Mock<IPaymentProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = "manual", DisplayName = "Manual Payment" });
        providerMock.Setup(p => p.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition { Alias = "purchaseorder", DisplayName = "Purchase Order", IntegrationType = PaymentIntegrationType.DirectForm, MethodType = PaymentMethodTypes.Manual }
        ]);
        providerMock
            .Setup(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessPaymentRequest req, CancellationToken _) => PaymentResult.Completed($"tx_{Guid.NewGuid():N}", req.Amount ?? 0m));

        var registered = new RegisteredPaymentProvider(providerMock.Object, new PaymentProviderSetting { ProviderAlias = "manual", DisplayName = "Manual Payment", IsEnabled = true });
        _fixture.PaymentProviderManagerMock.Setup(x => x.GetProviderAsync("manual", It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(registered);
        _fixture.PaymentProviderManagerMock.Setup(x => x.GetEnabledProvidersAsync(It.IsAny<CancellationToken>())).ReturnsAsync([registered]);
        _fixture.PaymentProviderManagerMock.Setup(x => x.GetCheckoutPaymentMethodsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new PaymentMethodDto { ProviderAlias = "manual", MethodAlias = "purchaseorder", DisplayName = "Purchase Order", IntegrationType = PaymentIntegrationType.DirectForm, MethodType = PaymentMethodTypes.Manual, ShowInCheckout = true }
        ]);
        _fixture.PaymentProviderManagerMock.Setup(x => x.GetExpressCheckoutMethodsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var idempotencyMock = Mock.Get(_fixture.GetService<IPaymentIdempotencyService>());
        idempotencyMock.Setup(x => x.TryMarkAsProcessingAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        idempotencyMock.Setup(x => x.GetCachedPaymentResultAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((PaymentResult?)null);
    }

    private async Task<Product> CreateShippableProductAsync()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 0m);
        var productType = dataBuilder.CreateProductType("Physical", "physical");
        var supplier = dataBuilder.CreateSupplier("AP2 Supplier", "AP2");
        var warehouse = dataBuilder.CreateWarehouse("AP2 Warehouse", "US", supplier);
        var productRoot = dataBuilder.CreateProductRoot("AP2 Product", taxGroup, productType);
        var product = dataBuilder.CreateProduct($"AP2-{Guid.NewGuid():N}"[..10], productRoot, 25.00m);

        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 50, trackStock: true);
        dataBuilder.AddServiceRegion(warehouse, "US");
        dataBuilder.CreateShippingOption("Standard", warehouse, 5.00m, 2, 4);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return product;
    }

    private static string ExtractId(object? data)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(data));
        return doc.RootElement.GetProperty("id").GetString() ?? string.Empty;
    }
}
