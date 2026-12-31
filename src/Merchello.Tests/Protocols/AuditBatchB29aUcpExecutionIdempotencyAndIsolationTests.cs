using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.Authentication.Interfaces;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.Payments;
using Merchello.Core.Protocols.Payments.Interfaces;
using Merchello.Core.Protocols.Services;
using Merchello.Core.Protocols.Services.Interfaces;
using Merchello.Core.Protocols.UCP;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.RateLimiting;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Middleware;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

[Collection("Integration Tests")]
public class AuditBatchB29aUcpExecutionIdempotencyAndIsolationTests
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB29aUcpExecutionIdempotencyAndIsolationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.MockHttpContext.ClearSession();
    }

    [Fact]
    public async Task S11_03_ProtocolSessionStore_TryClaimForCompletionAsync_AllowsOnlyOneWinner()
    {
        var store = _fixture.GetService<IProtocolSessionStore>();
        var sessionId = Guid.NewGuid();
        await store.UpsertAsync(new ProtocolSession
        {
            Id = sessionId,
            Protocol = ProtocolAliases.Ucp,
            SessionType = "checkout",
            AgentId = "agent-b29a",
            Status = ProtocolSessionStatuses.ReadyForComplete,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(6)
        });

        var firstWin = await store.TryClaimForCompletionAsync(sessionId);
        var secondWin = await store.TryClaimForCompletionAsync(sessionId);

        firstWin.ShouldBeTrue();
        secondWin.ShouldBeFalse();

        // Release after a pre-payment failure restores ready_for_complete so a legitimate retry succeeds
        await store.ReleaseCompletionClaimAsync(sessionId, ProtocolSessionStatuses.ReadyForComplete);
        var retryWin = await store.TryClaimForCompletionAsync(sessionId);
        retryWin.ShouldBeTrue();
    }

    [Fact]
    public async Task S11_03_CompleteSessionAsync_CancelledAfterPaymentCharge_StillCompletesSessionAndDeletesBasket()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("No Tax", 0m);
        var productType = dataBuilder.CreateProductType("Physical", "physical");
        var supplier = dataBuilder.CreateSupplier("B29a Supplier", "B29A");
        var warehouse = dataBuilder.CreateWarehouse("Main WH", "US", supplier);
        var productRoot = dataBuilder.CreateProductRoot("B29a Product", taxGroup, productType);
        var product = dataBuilder.CreateProduct("B29a Widget", productRoot, 25m);
        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 50, trackStock: true);
        dataBuilder.AddServiceRegion(warehouse, "US");
        dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var sessionStore = _fixture.GetService<IProtocolSessionStore>();
        var checkoutService = _fixture.GetService<ICheckoutService>();
        var checkoutSessionService = _fixture.GetService<ICheckoutSessionService>();
        var invoiceService = _fixture.GetService<IInvoiceService>();

        var agent = new AgentIdentity
        {
            AgentId = "agent-cancel-b29a",
            Protocol = ProtocolAliases.Ucp,
            ProfileUri = "https://agent.example.com/profile",
            ProtocolVersion = ProtocolVersions.CurrentUcpVersion,
            Capabilities = [UcpCapabilityNames.Checkout, UcpCapabilityNames.Order, UcpExtensionNames.Fulfillment]
        };

        // Set up a mock IPaymentService that saves the payment and cancels the caller's CTS right as the charge finishes
        var realPaymentService = _fixture.GetService<IPaymentService>();
        using var callerCts = new CancellationTokenSource();
        var chargeCount = 0;
        var paymentServiceMock = new Mock<IPaymentService>();
        paymentServiceMock
            .Setup(p => p.CalculatePaymentStatus(It.IsAny<CalculatePaymentStatusParameters>()))
            .Returns((CalculatePaymentStatusParameters parameters) => realPaymentService.CalculatePaymentStatus(parameters));
        paymentServiceMock
            .Setup(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (ProcessPaymentRequest req, CancellationToken _) =>
            {
                Interlocked.Increment(ref chargeCount);
                var amt = req.Amount ?? 0m;
                (await realPaymentService.RecordPaymentAsync(new RecordPaymentParameters
                {
                    InvoiceId = req.InvoiceId, ProviderAlias = "stripe", TransactionId = "tx-b29a-1", Amount = amt, CurrencyCode = req.CurrencyCode
                })).Success.ShouldBeTrue();
                callerCts.Cancel(); // Simulate client disconnect right after gateway charge commits
                return new CrudResult<Payment>
                {
                    ResultObject = new Payment
                    {
                        Id = Guid.NewGuid(),
                        InvoiceId = req.InvoiceId,
                        Amount = amt,
                        PaymentSuccess = true,
                        PaymentType = PaymentType.Payment,
                        PaymentResult = PaymentResult.Completed("tx-b29a-1", amt)
                    }
                };
            });

        var paymentHandlerExporterMock = new Mock<IPaymentHandlerExporter>();
        paymentHandlerExporterMock
            .Setup(e => e.ExportHandlersAsync(ProtocolAliases.Ucp, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ProtocolPaymentHandler
                {
                    HandlerId = "stripe:cards",
                    Name = "Stripe Cards",
                    Type = ProtocolPaymentHandlerTypes.Tokenized
                }
            ]);

        var adapter = new UCPProtocolAdapter(
            checkoutService,
            checkoutSessionService,
            invoiceService,
            paymentServiceMock.Object,
            _fixture.GetService<IProductService>(),
            paymentHandlerExporterMock.Object,
            _fixture.GetService<ISigningKeyStore>(),
            _fixture.GetService<IUcpAgentProfileService>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            sessionStore,
            _fixture.GetService<IUcpOrderMapper>(),
            _fixture.GetService<IUcpCatalogService>(),
            _fixture.GetService<IUcpHttpMessageSigner>(),
            _fixture.GetService<IOptions<ProtocolSettings>>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            NullLogger<UCPProtocolAdapter>.Instance,
            _fixture.GetService<ICheckoutDiscountService>(),
            _fixture.GetService<Core.ExchangeRates.Services.Interfaces.IExchangeRateCache>(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<IMerchelloStoreSettingsService>(),
            _fixture.GetService<IStoreContext>(),
            _fixture.GetService<IMerchelloMultiStoreService>());

        var createResponse = await adapter.CreateSessionAsync(new UcpCreateSessionRequestDto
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
            Buyer = new UcpBuyerInfoDto { FirstName = "Jane", LastName = "Doe", Email = "jane@example.com", PhoneNumber = "+12125550100" },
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
                                Id = "dest_b29a",
                                FirstName = "Jane",
                                LastName = "Doe",
                                StreetAddress = "123 Main St",
                                AddressLocality = "New York",
                                AddressRegion = "NY",
                                PostalCode = "10001",
                                AddressCountry = "US"
                            }
                        ],
                        SelectedDestinationId = "dest_b29a"
                    }
                ]
            }
        }, agent);
        createResponse.Success.ShouldBeTrue();
        var sessionId = JsonSerializer.SerializeToNode(createResponse.Data)!["id"]!.GetValue<string>();
        var basketId = Guid.Parse(sessionId);

        var completeRequest = new UcpCompleteSessionRequestDto
        {
            IdempotencyKey = "idem-1",
            Payment = new UcpPaymentRequestDto
            {
                Instruments =
                [
                    new UcpPaymentInstrumentDto
                    {
                        Id = "inst-1",
                        HandlerId = "stripe:cards",
                        Type = "card",
                        Credential = new UcpPaymentCredentialDto { Type = "token", Token = "tok_test_visa" }
                    }
                ]
            }
        };

        var completeResponse = await adapter.CompleteSessionAsync(sessionId, completeRequest, agent, callerCts.Token);
        completeResponse.Success.ShouldBeTrue();
        chargeCount.ShouldBe(1);

        // Session MUST be marked Completed and Basket deleted despite caller CTS cancellation right after payment charge
        var persistedSession = await sessionStore.GetByIdAsync(basketId);
        persistedSession.ShouldNotBeNull();
        persistedSession!.Status.ShouldBe(ProtocolSessionStatuses.Completed);

        var deletedBasket = await checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basketId });
        deletedBasket.ShouldBeNull();

        // A second completion attempt with a DIFFERENT IdempotencyKey must NOT charge again
        completeRequest.IdempotencyKey = "idem-2-different";
        var secondResponse = await adapter.CompleteSessionAsync(sessionId, completeRequest, agent);
        chargeCount.ShouldBe(1);
        secondResponse.StatusCode.ShouldNotBe(500);
    }

    [Fact]
    public async Task S11_04_CreateSessionAndCart_RestrictedStore_RejectsProductFromOtherStore()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var adapter = _fixture.GetService<ICommerceProtocolAdapter>();

        var dataBuilder = _fixture.CreateDataBuilder();
        var storeAOnlyProduct = dataBuilder.CreateProduct("Store A Exclusive", price: 99m);
        var storeBProduct = dataBuilder.CreateProduct("Store B Allowed", price: 19m);
        var warehouse = dataBuilder.CreateWarehouse("WH", "US");
        dataBuilder.CreateProductWarehouse(storeAOnlyProduct, warehouse, stock: 20);
        dataBuilder.CreateProductWarehouse(storeBProduct, warehouse, stock: 20);
        await dataBuilder.SaveChangesAsync();

        var storeBResult = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "outlet-b29a",
            DisplayName = "Outlet Store B29a"
        });
        storeBResult.Success.ShouldBeTrue();
        var storeB = storeBResult.ResultObject!;

        await multiStoreService.SetStoreProductsAsync(storeB.Id, restrictCatalogToAssignedProducts: true, [storeBProduct.ProductRootId]);

        var agent = new AgentIdentity { AgentId = "agent-b29a-storeb", Protocol = ProtocolAliases.Ucp };

        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            // Attempt to add Store A's exclusive variant via checkout-sessions
            var sessionResp = await adapter.CreateSessionAsync(new UcpCreateSessionRequestDto
            {
                Currency = "USD",
                LineItems =
                [
                    new UcpLineItemRequestDto
                    {
                        Item = new UcpItemInfoDto { Id = storeAOnlyProduct.Id.ToString(), Title = "Exclusive", Price = 9900 },
                        Quantity = 1
                    }
                ]
            }, agent);
            sessionResp.Success.ShouldBeTrue();
            var sessionJson = JsonSerializer.SerializeToNode(sessionResp.Data)!;
            sessionJson["line_items"]!.AsArray().Count.ShouldBe(0);
            sessionJson["messages"]!.AsArray().Any(m => m?["code"]?.GetValue<string>() == ProtocolMessageCodes.ItemUnavailable).ShouldBeTrue();

            // Attempt to add Store A's exclusive variant via carts
            var cartResp = await adapter.CreateCartAsync(new UcpCreateCartRequestDto
            {
                Currency = "USD",
                LineItems =
                [
                    new UcpLineItemRequestDto
                    {
                        Item = new UcpItemInfoDto { Id = storeAOnlyProduct.Id.ToString(), Title = "Exclusive", Price = 9900 },
                        Quantity = 1
                    }
                ]
            }, agent);
            cartResp.Success.ShouldBeTrue();
            var cartJson = JsonSerializer.SerializeToNode(cartResp.Data)!;
            cartJson["line_items"]!.AsArray().Count.ShouldBe(0);
            cartJson["messages"]!.AsArray().Any(m => m?["code"]?.GetValue<string>() == ProtocolMessageCodes.ItemUnavailable).ShouldBeTrue();
        }
    }

    [Fact]
    public async Task S02_07_GetOrderAsync_HttpSetStoreContext_BlocksCrossStoreOrderIdor()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeAResult = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-a-s0207",
            DisplayName = "Store A S02-07"
        });
        var storeBResult = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-b-s0207",
            DisplayName = "Store B S02-07"
        });
        var storeA = storeAResult.ResultObject!;
        var storeB = storeBResult.ResultObject!;

        var agent = new AgentIdentity { AgentId = "shared-agent-s0207", Protocol = ProtocolAliases.Ucp };
        var dataBuilder = _fixture.CreateDataBuilder();
        var storeAInvoice = dataBuilder.CreateInvoice(total: 120m);
        storeAInvoice.StoreId = storeA.Id;
        storeAInvoice.Source = new InvoiceSource
        {
            Type = Constants.InvoiceSources.Ucp,
            SourceId = agent.AgentId,
            ProtocolVersion = ProtocolVersions.CurrentUcpVersion
        };
        await dataBuilder.SaveChangesAsync();

        // Simulate live HTTP request: StoreContext populated via SetStore() (NOT BeginScope / AsyncLocal!)
        var httpStoreContext = new StoreContext();
        httpStoreContext.SetStore(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true);

        var adapter = new UCPProtocolAdapter(
            _fixture.GetService<ICheckoutService>(),
            _fixture.GetService<ICheckoutSessionService>(),
            _fixture.GetService<IInvoiceService>(),
            _fixture.GetService<IPaymentService>(),
            _fixture.GetService<IProductService>(),
            _fixture.GetService<IPaymentHandlerExporter>(),
            _fixture.GetService<ISigningKeyStore>(),
            _fixture.GetService<IUcpAgentProfileService>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            _fixture.GetService<IProtocolSessionStore>(),
            _fixture.GetService<IUcpOrderMapper>(),
            _fixture.GetService<IUcpCatalogService>(),
            _fixture.GetService<IUcpHttpMessageSigner>(),
            _fixture.GetService<IOptions<ProtocolSettings>>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            NullLogger<UCPProtocolAdapter>.Instance,
            _fixture.GetService<ICheckoutDiscountService>(),
            _fixture.GetService<Core.ExchangeRates.Services.Interfaces.IExchangeRateCache>(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<IMerchelloStoreSettingsService>(),
            storeContext: httpStoreContext,
            multiStoreService: multiStoreService);

        var response = await adapter.GetOrderAsync(storeAInvoice.Id.ToString(), agent);
        response.Success.ShouldBeFalse();
        response.StatusCode.ShouldBe(404);
    }

    [Fact]
    public async Task S01_02_AgentAuthenticationMiddleware_RequestAbortedAfterCommit_CompletesIdempotencyWithoutDeletingLock()
    {
        var idempotencyStore = _fixture.GetService<IUcpIdempotencyStore>();
        var agent = new AgentIdentity { AgentId = "agent-s0102", Protocol = ProtocolAliases.Ucp };

        var authenticatorMock = new Mock<IAgentAuthenticator>();
        authenticatorMock.Setup(a => a.Alias).Returns(ProtocolAliases.Ucp);
        authenticatorMock
            .Setup(a => a.AuthenticateAsync(It.IsAny<HttpRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AgentAuthenticationResult.Success(agent));

        using var requestAbortedCts = new CancellationTokenSource();
        var downstreamCalls = 0;

        var middleware = new AgentAuthenticationMiddleware(
            next: async ctx =>
            {
                downstreamCalls++;
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync("{\"ok\":true,\"orderId\":\"ord-1\"}");
                // Client disconnects right after downstream handler commits!
                requestAbortedCts.Cancel();
            },
            logger: NullLogger<AgentAuthenticationMiddleware>.Instance,
            settings: Options.Create(new ProtocolSettings
            {
                RequireHttps = false,
                Ucp = new UcpSettings { AllowedAgents = ["*"] }
            }));

        var httpContext = new DefaultHttpContext
        {
            RequestAborted = requestAbortedCts.Token
        };
        httpContext.Request.Method = HttpMethods.Post;
        httpContext.Request.Path = "/api/v1/checkout-sessions";
        httpContext.Request.Headers[ProtocolHeaders.UcpAgent] = "profile=\"https://agent.example.com\"";
        httpContext.Request.Headers[ProtocolHeaders.SignatureInput] = "sig1=(\"@method\");keyid=\"k1\";created=1700000000";
        httpContext.Request.Headers[ProtocolHeaders.Signature] = "sig1=:dGVzdA==:";
        httpContext.Request.Headers[ProtocolHeaders.IdempotencyKey] = "idem-s0102-key";
        httpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"currency\":\"USD\"}"));
        httpContext.Response.Body = new MemoryStream();

        var notificationPublisher = _fixture.GetService<IMerchelloNotificationPublisher>();

        // Invoke middleware; writing the final response bytes throws OperationCanceledException due to aborted token,
        // yet CompleteAsync MUST have persisted using CancellationToken.None and NOT been deleted in catch!
        try
        {
            await middleware.InvokeAsync(
                httpContext,
                notificationPublisher,
                [authenticatorMock.Object],
                idempotencyStore: idempotencyStore);
        }
        catch (OperationCanceledException)
        {
            // Expected when copying response bytes to aborted stream
        }

        downstreamCalls.ShouldBe(1);

        // Retry with the EXACT SAME Idempotency-Key MUST replay cached response without invoking next() again!
        var retryContext = new DefaultHttpContext();
        retryContext.Request.Method = HttpMethods.Post;
        retryContext.Request.Path = "/api/v1/checkout-sessions";
        retryContext.Request.Headers[ProtocolHeaders.UcpAgent] = "profile=\"https://agent.example.com\"";
        retryContext.Request.Headers[ProtocolHeaders.SignatureInput] = "sig1=(\"@method\");keyid=\"k1\";created=1700000000";
        retryContext.Request.Headers[ProtocolHeaders.Signature] = "sig1=:dGVzdA==:";
        retryContext.Request.Headers[ProtocolHeaders.IdempotencyKey] = "idem-s0102-key";
        retryContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"currency\":\"USD\"}"));
        retryContext.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(
            retryContext,
            notificationPublisher,
            [authenticatorMock.Object],
            idempotencyStore: idempotencyStore);

        downstreamCalls.ShouldBe(1);
        retryContext.Response.StatusCode.ShouldBe(StatusCodes.Status200OK);
        retryContext.Response.Body.Position = 0;
        var replayedBody = await new StreamReader(retryContext.Response.Body).ReadToEndAsync();
        replayedBody.ShouldContain("ord-1");
    }

    [Fact]
    public async Task S11_11_UcpDiscountSync_CapsCodeCountAndEnforcesPerAgentRateLimitAcrossSessions()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var product = dataBuilder.CreateProduct("Discount Target", price: 50m);
        var warehouse = dataBuilder.CreateWarehouse("WH", "US");
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 100);
        await dataBuilder.SaveChangesAsync();

        var applyCount = 0;
        var discountServiceMock = new Mock<ICheckoutDiscountService>();
        discountServiceMock
            .Setup(d => d.ApplyDiscountCodeAsync(It.IsAny<Basket>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Basket b, string _, string? _, CancellationToken _) =>
            {
                applyCount++;
                var r = new CrudResult<Basket> { ResultObject = b };
                r.Messages.Add(new ResultMessage { ResultMessageType = ResultMessageType.Error, Message = "Invalid discount code." });
                return r;
            });
        discountServiceMock
            .Setup(d => d.RefreshPromotionalDiscountsAsync(It.IsAny<Basket>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Basket b, string? _, CancellationToken _) => new CrudResult<Basket> { ResultObject = b });

        var realRateLimiter = new AtomicRateLimiter();
        var adapter = new UCPProtocolAdapter(
            _fixture.GetService<ICheckoutService>(),
            _fixture.GetService<ICheckoutSessionService>(),
            _fixture.GetService<IInvoiceService>(),
            _fixture.GetService<IPaymentService>(),
            _fixture.GetService<IProductService>(),
            _fixture.GetService<IPaymentHandlerExporter>(),
            _fixture.GetService<ISigningKeyStore>(),
            _fixture.GetService<IUcpAgentProfileService>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            _fixture.GetService<IProtocolSessionStore>(),
            _fixture.GetService<IUcpOrderMapper>(),
            _fixture.GetService<IUcpCatalogService>(),
            _fixture.GetService<IUcpHttpMessageSigner>(),
            _fixture.GetService<IOptions<ProtocolSettings>>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            NullLogger<UCPProtocolAdapter>.Instance,
            checkoutDiscountService: discountServiceMock.Object,
            exchangeRateCache: _fixture.GetService<Core.ExchangeRates.Services.Interfaces.IExchangeRateCache>(),
            currencyService: _fixture.GetService<ICurrencyService>(),
            storeSettingsService: _fixture.GetService<IMerchelloStoreSettingsService>(),
            storeContext: _fixture.GetService<IStoreContext>(),
            multiStoreService: _fixture.GetService<IMerchelloMultiStoreService>(),
            rateLimiter: realRateLimiter);

        var agent = new AgentIdentity { AgentId = $"brute-force-agent-{Guid.NewGuid():N}", Protocol = ProtocolAliases.Ucp };

        // 1. Submitting 50 codes in one request MUST be capped at 10 evaluations
        var fiftyCodes = Enumerable.Range(1, 50).Select(i => $"GUESS-{i}").ToList();
        var resp1 = await adapter.CreateSessionAsync(new UcpCreateSessionRequestDto
        {
            Currency = "USD",
            LineItems = [new UcpLineItemRequestDto { Item = new UcpItemInfoDto { Id = product.Id.ToString(), Title = "T", Price = 5000 }, Quantity = 1 }],
            Discounts = new UcpDiscountsRequestDto { Codes = fiftyCodes }
        }, agent);
        resp1.Success.ShouldBeTrue();
        applyCount.ShouldBe(10);

        // 2. Creating fresh sessions to rotate basket.Id MUST still hit the per-agent 20/min rate limit
        for (var round = 0; round < 3; round++)
        {
            var batch = Enumerable.Range(1, 10).Select(i => $"ROTATE-{round}-{i}").ToList();
            await adapter.CreateSessionAsync(new UcpCreateSessionRequestDto
            {
                Currency = "USD",
                LineItems = [new UcpLineItemRequestDto { Item = new UcpItemInfoDto { Id = product.Id.ToString(), Title = "T", Price = 5000 }, Quantity = 1 }],
                Discounts = new UcpDiscountsRequestDto { Codes = batch }
            }, agent);
        }

        // Total evaluations across 40 distinct codes / 4 distinct baskets MUST NOT exceed 20
        applyCount.ShouldBe(20);
    }
}
