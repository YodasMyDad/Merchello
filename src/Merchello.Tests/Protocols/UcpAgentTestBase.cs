using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.BuiltIn;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Webhooks.Services.Interfaces;
using Merchello.Core.Webhooks.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// A shop with one product, one delivery option and a gateway that an agent can pay with.
/// </summary>
public abstract class UcpAgentTestBase : IClassFixture<ServiceTestFixture>, IDisposable
{
    protected const string Gateway = "gateway";

    protected static readonly AgentIdentity Agent = new()
    {
        AgentId = "https://agent.example.com/profile",
        ProfileUri = "https://agent.example.com/profile",
        Protocol = ProtocolAliases.Ucp,
        ProtocolVersion = ProtocolVersions.CurrentUcpVersion,
        Capabilities = [UcpCapabilityNames.Checkout, UcpExtensionNames.Fulfillment, UcpExtensionNames.Discount]
    };

    protected ServiceTestFixture Fixture { get; }
    protected ICommerceProtocolAdapter Adapter { get; }
    protected CheckoutSettings CheckoutSettings { get; }
    protected MerchelloSettings Settings { get; }

    /// <summary>The currency that the agent asks for.</summary>
    protected string Currency { get; set; } = "USD";

    /// <summary>What the gateway does with a payment. Without it, every payment succeeds.</summary>
    protected Func<ProcessPaymentRequest, Task<PaymentResult>>? GatewayAnswer { get; set; }

    /// <summary>What the gateway was asked to take.</summary>
    protected ConcurrentQueue<ProcessPaymentRequest> Charges { get; } = [];

    protected UcpAgentTestBase(ServiceTestFixture fixture)
    {
        Fixture = fixture;
        Fixture.ResetDatabase();
        Fixture.ResetMocks();
        Adapter = Fixture.GetService<ICommerceProtocolAdapter>();
        var runtimeSettings = Fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettings();
        CheckoutSettings = runtimeSettings.Checkout;
        Settings = runtimeSettings.Merchello;
        SetUpGateway(("plain", PaymentIntegrationType.DirectForm, 0m), ("invoice", PaymentIntegrationType.DirectForm, 2.5m));
    }

    public virtual void Dispose()
    {
        CheckoutSettings.GuestCheckoutPolicy = GuestCheckoutPolicy.AllowGuest;
        CheckoutSettings.OrderTerms = null;
        CheckoutSettings.BillingPhoneRequired = true;
        CheckoutSettings.CompanyFieldMode = CheckoutFieldRequirement.Optional;
        Settings.EnableCheckout = true;
        Settings.PricesIncludeTax = false;
        Settings.ShippingPricesIncludeTax = false;
    }

    protected async Task ShouldBeInvoicedAndChargedAsync(decimal expected)
    {
        Charges.ShouldHaveSingleItem().Amount.ShouldBe(expected);
        await using var db = Fixture.CreateDbContext();
        (await db.Invoices.AsNoTracking().SingleAsync()).Total.ShouldBe(expected);
    }

    protected static void ShouldBeAWorkingLink(string? continueUrl)
    {
        continueUrl.ShouldNotBeNull();
        continueUrl.ShouldStartWith("https://");
        continueUrl.ShouldContain("/ucp/checkout/", customMessage: "the checkout page does not read a session ID from its own path");
    }

    protected void SetUpGateway(params (string Alias, PaymentIntegrationType Type, decimal Fee)[] methods)
    {
        var provider = new Mock<IPaymentProvider>();
        provider.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = Gateway, DisplayName = Gateway });
        provider.Setup(p => p.GetAvailablePaymentMethods()).Returns([]);
        provider.Setup(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (ProcessPaymentRequest request, CancellationToken _) =>
            {
                Charges.Enqueue(request);
                return GatewayAnswer != null
                    ? await GatewayAnswer(request)
                    : PaymentResult.Completed($"tx-{Charges.Count}", request.Amount ?? 0m);
            });
        var setting = new PaymentProviderSetting { ProviderAlias = Gateway, DisplayName = Gateway, IsEnabled = true };
        setting.SetMethodSettings([.. methods.Select(m => new PaymentMethodSetting
        {
            MethodAlias = m.Alias,
            IsEnabled = true,
            FeeType = m.Fee > 0m ? PaymentFeeType.FixedAmount : PaymentFeeType.None,
            FeeAmount = m.Fee
        })]);
        var manager = Fixture.PaymentProviderManagerMock;
        manager.Setup(m => m.GetProviderAsync(Gateway, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(provider.Object, setting));
        manager.Setup(m => m.GetCheckoutPaymentMethodsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. methods.Select(m => new PaymentMethodDto
            {
                ProviderAlias = Gateway,
                MethodAlias = m.Alias,
                DisplayName = m.Alias,
                IntegrationType = m.Type,
                ShowInCheckout = true
            })]);
        manager.Setup(m => m.GetExpressCheckoutMethodsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
    }

    protected async Task<Product> SeedProductAsync(bool isDigital = false, decimal taxRate = 0m) =>
        (await SeedProductsAsync(taxRate, ("Widget", isDigital, true)))[0];

    protected async Task<(Product First, Product Second)> SeedTwoProductsAsync(bool isSecondAvailable)
    {
        var products = await SeedProductsAsync(0m, ("Widget", false, true), ("Gadget", false, isSecondAvailable));
        return (products[0], products[1]);
    }

    protected async Task<List<Product>> SeedProductsAsync(decimal taxRate, params (string Name, bool IsDigital, bool IsAvailable)[] wanted)
    {
        var builder = Fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Tax", taxRate);
        var warehouse = builder.CreateWarehouse("Main", "US");
        builder.AddServiceRegion(warehouse, "US");
        builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        List<Product> products = [];
        foreach (var (name, isDigital, isAvailable) in wanted)
        {
            var root = builder.CreateProductRoot(name, taxGroup);
            root.IsDigitalProduct = isDigital;
            var product = builder.CreateProduct(name, root, 25m);
            product.CanPurchase = isAvailable;
            builder.AddWarehouseToProductRoot(root, warehouse);
            builder.CreateProductWarehouse(product, warehouse, stock: 50, trackStock: true);
            products.Add(product);
        }

        await builder.SaveChangesAsync();
        Fixture.DbContext.ChangeTracker.Clear();
        return products;
    }

    protected async Task SeedAutomaticDiscountAsync(int minimumQuantity, decimal percentage)
    {
        var result = await Fixture.GetService<Merchello.Core.Discounts.Services.Interfaces.IDiscountService>().CreateAsync(
            new Merchello.Core.Discounts.Services.Parameters.CreateDiscountParameters
            {
                Name = "Two or more",
                Category = Merchello.Core.Discounts.Models.DiscountCategory.AmountOffOrder,
                Method = Merchello.Core.Discounts.Models.DiscountMethod.Automatic,
                ValueType = Merchello.Core.Accounting.Models.DiscountValueType.Percentage,
                Value = percentage,
                RequirementType = Merchello.Core.Discounts.Models.DiscountRequirementType.MinimumQuantity,
                RequirementValue = minimumQuantity,
                StartsAt = DateTime.UtcNow.AddDays(-1)
            });
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        await Fixture.GetService<Merchello.Core.Discounts.Services.Interfaces.IDiscountService>().ActivateAsync(result.ResultObject!.Id);
    }

    /// <summary>A session with everything an agent can fill in: buyer, address and the chosen delivery.</summary>
    protected async Task<JsonNode> CreateAsync(
        Product product, UcpPaymentRequestDto? payment = null, Action<UcpCreateSessionRequestDto>? change = null, AgentIdentity? agent = null) =>
        await SelectDeliveryAsync(await CreateWithoutDeliveryAsync(product, payment, change, agent), agent);

    /// <summary>The same without a chosen delivery, as the shop first answers it.</summary>
    protected async Task<JsonNode> CreateWithoutDeliveryAsync(
        Product product, UcpPaymentRequestDto? payment = null, Action<UcpCreateSessionRequestDto>? change = null, AgentIdentity? agent = null)
    {
        var request = new UcpCreateSessionRequestDto
        {
            Currency = Currency,
            LineItems = [Line(product)],
            Payment = payment,
            Buyer = new UcpBuyerInfoDto { FirstName = "Jane", LastName = "Doe", Email = "jane@example.com", PhoneNumber = "+12125550100" },
            Fulfillment = new UcpFulfillmentRequestDto
            {
                Methods =
                [
                    new UcpFulfillmentMethodRequestDto
                    {
                        Type = "shipping",
                        SelectedDestinationId = "home",
                        Destinations =
                        [
                            new UcpFulfillmentDestinationDto
                            {
                                Id = "home", FirstName = "Jane", LastName = "Doe", StreetAddress = "123 Main St",
                                AddressLocality = "New York", AddressRegion = "NY", PostalCode = "10001", AddressCountry = "US"
                            }
                        ]
                    }
                ]
            }
        };
        change?.Invoke(request);
        return Json(await Adapter.CreateSessionAsync(request, agent ?? Agent));
    }

    protected async Task<JsonNode> SelectDeliveryAsync(JsonNode session, AgentIdentity? agent = null)
    {
        var groups = session["fulfillment"]?["methods"]?.AsArray().SelectMany(m => m!["groups"]?.AsArray() ?? []).ToList() ?? [];
        return groups.Count == 0
            ? session
            : Json(await Adapter.UpdateSessionAsync(session["id"]!.GetValue<string>(), new UcpUpdateSessionRequestDto
            {
                Fulfillment = new UcpFulfillmentRequestDto
                {
                    Methods =
                    [
                        new UcpFulfillmentMethodRequestDto
                        {
                            Type = "shipping",
                            Groups = [.. groups.Select(g => new UcpFulfillmentGroupSelectionDto
                            {
                                Id = g!["id"]!.GetValue<string>(),
                                SelectedOptionId = g["options"]![0]!["id"]!.GetValue<string>()
                            })]
                        }
                    ]
                }
            }, agent ?? Agent));
    }

    /// <summary>A new request to pay, with a new idempotency key.</summary>
    protected Task<ProtocolResponse> CompleteAsync(string sessionId, string method, AgentIdentity? agent = null) =>
        Adapter.CompleteSessionAsync(
            sessionId,
            new UcpCompleteSessionRequestDto { Payment = Payment(method), IdempotencyKey = Guid.NewGuid().ToString() },
            agent ?? Agent);

    protected static UcpPaymentRequestDto Payment(string method) => new()
    {
        Instruments =
        [
            new UcpPaymentInstrumentDto
            {
                Id = "instrument", HandlerId = $"{Gateway}:{method}", Type = "manual", Selected = true,
                Credential = new UcpPaymentCredentialDto { Type = "form" }
            }
        ]
    };

    protected static UcpLineItemRequestDto Line(Product product, int quantity = 1) => new()
    {
        Item = new UcpItemInfoDto { Id = product.Id.ToString() },
        Quantity = quantity
    };

    protected static JsonNode Json(ProtocolResponse response)
    {
        response.Success.ShouldBeTrue(response.Error?.Message);
        return JsonSerializer.SerializeToNode(response.Data)!;
    }

    protected static List<string> Codes(JsonNode session) =>
        [.. (session["messages"]?.AsArray() ?? []).Select(m => m!["code"]!.GetValue<string>())];

    protected static long Amount(JsonNode session, string type) =>
        session["totals"]!.AsArray().Where(t => t!["type"]!.GetValue<string>() == type).Sum(t => t!["amount"]!.GetValue<long>());

    /// <summary>Another system that hears of an event.</summary>
    protected async Task SubscribeAsync(string topic) =>
        (await Fixture.GetService<IWebhookService>().CreateSubscriptionAsync(new CreateWebhookSubscriptionParameters
        {
            Name = "Orders", Topic = topic, TargetUrl = "https://93.184.216.34/hook"
        })).Success.ShouldBeTrue();

    protected async Task<int> AnnouncedAsync(string topic)
    {
        await using var db = Fixture.CreateDbContext();
        return await db.OutboundDeliveries.AsNoTracking().CountAsync(d => d.Topic == topic);
    }

    protected async Task<Guid> RecordTheMoneyAsync()
    {
        await using var db = Fixture.CreateDbContext();
        var invoice = await db.Invoices.AsNoTracking().SingleAsync();
        var recorded = await Fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = Gateway,
            TransactionId = $"tx-{Guid.NewGuid():N}",
            Amount = invoice.Total,
            CurrencyCode = invoice.CurrencyCode
        });
        recorded.Success.ShouldBeTrue(string.Join("; ", recorded.Messages.Select(m => m.Message)));
        return invoice.Id;
    }

    protected void OfferPurchaseOrders()
    {
        const string alias = "manual";
        const string method = Constants.PaymentProviders.Aliases.PurchaseOrder;
        var manager = Fixture.PaymentProviderManagerMock;
        var setting = new PaymentProviderSetting { ProviderAlias = alias, DisplayName = "Manual", IsEnabled = true };
        setting.SetMethodSettings([new PaymentMethodSetting { MethodAlias = method, IsEnabled = true }]);
        manager.Setup(m => m.GetProviderAsync(alias, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(new ManualPaymentProvider(Fixture.GetService<IInvoiceService>()), setting));
        manager.Setup(m => m.GetCheckoutPaymentMethodsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PaymentMethodDto
            {
                ProviderAlias = alias, MethodAlias = method, DisplayName = "Purchase Order",
                IntegrationType = PaymentIntegrationType.DirectForm, ShowInCheckout = true
            }]);
    }

    protected Task<ProtocolResponse> PlacePurchaseOrderAsync(string id, string number = "PO-1", UcpBuyerInfoDto? buyer = null) =>
        Adapter.CompleteSessionAsync(id, new UcpCompleteSessionRequestDto
        {
            IdempotencyKey = Guid.NewGuid().ToString(),
            Buyer = buyer,
            Payment = new UcpPaymentRequestDto
            {
                Instruments =
                [
                    new UcpPaymentInstrumentDto
                    {
                        Id = "instrument", HandlerId = $"manual:{Constants.PaymentProviders.Aliases.PurchaseOrder}", Type = "manual", Selected = true,
                        Credential = JsonSerializer.Deserialize<UcpPaymentCredentialDto>(
                            $$"""{"type":"form","{{Constants.FormFields.PurchaseOrderNumber}}":"{{number}}"}""")
                    }
                ]
            }
        }, Agent);
}
