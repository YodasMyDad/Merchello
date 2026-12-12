using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.DigitalProducts.Extensions;
using Merchello.Core.DigitalProducts.Factories;
using Merchello.Core.DigitalProducts.Models;
using Merchello.Core.DigitalProducts.Services;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.DigitalProducts.Services.Parameters;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.DraftOrders;

/// <summary>
/// Regression tests for Audit Batch B21:
/// - S07-09: Draft order inventory hold self-deadlock on scarce stock &amp; ProcessExpirationsAsync race protection
/// - S07-10: Concurrent draft payment-link checkouts enforce single active invoice &amp; reject once paid/pending
/// - S07-11: Incremental per-line digital download links (post-purchase upsells) &amp; cancel/refund revocation
/// - S07-19: Monotonic draft numbering after deleting 5+ drafts
/// - S10-09: Store-scoped GetCustomerDownloadsAsync
/// - S07-22: Explicit MaxDownloadsPerLink = 0 (unlimited) vs unset (inherit DefaultMaxDownloadsPerLink)
/// </summary>
[Collection("Integration Tests")]
public class AuditBatchB21DraftOrderCheckoutAndDigitalDownloadsTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB21DraftOrderCheckoutAndDigitalDownloadsTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task S07_09_DraftHoldOnLastTwoUnits_ChecksOutCleanlyAndHonorsPinnedExpiry()
    {
        var draftService = _fixture.GetService<IDraftOrderService>();
        var checkoutService = _fixture.GetService<ICheckoutService>();
        var checkoutSessionService = _fixture.GetService<ICheckoutSessionService>();
        var invoiceService = _fixture.GetService<IInvoiceService>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Scarce Warehouse", "US");
        var shippingOption = builder.CreateShippingOption("Ground", warehouse, fixedCost: 10m);
        shippingOption.SetShippingCosts([new Core.Shipping.Models.ShippingCost { CountryCode = "US", Cost = 10m }]);
        var customer = builder.CreateCustomer("scarce-draft@test.com");
        var root = builder.CreateProductRoot("Limited Edition Machine");
        var product = builder.CreateProduct("Limited Edition Machine", root, price: 250m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 2, reservedStock: 0, trackStock: true);
        await builder.SaveChangesAsync();

        // Create Draft Order reserving the LAST 2 units in the warehouse (available becomes 0!)
        var createRes = await draftService.CreateAsync(new CreateDraftOrderDto
        {
            CustomerId = customer.Id,
            CustomerEmail = customer.Email,
            CurrencyCode = "USD",
            BillingAddress = new AddressDto
            {
                Name = "Scarce Buyer",
                AddressOne = "100 Main St",
                TownCity = "Austin",
                PostalCode = "78701",
                CountryCode = "US",
                Email = customer.Email
            },
            ShippingSameAsBilling = true,
            SelectedShippingOptionId = shippingOption.Id,
            ShippingAmount = 10m,
            ReserveInventory = true,
            ReserveInventoryMinutes = 60,
            LineItems =
            [
                new CreateDraftOrderLineItemDto
                {
                    ProductId = product.Id,
                    WarehouseId = warehouse.Id,
                    Sku = product.Sku,
                    Name = "Limited Edition Machine",
                    Quantity = 2,
                    UnitPrice = 250m,
                    IsTaxable = false
                }
            ]
        });
        createRes.Success.ShouldBeTrue();
        var draft = createRes.ResultObject!;
        draft.ReserveInventory.ShouldBeTrue();

        var linkRes = await draftService.GeneratePaymentLinkAsync(new GenerateDraftPaymentLinkParameters
        {
            DraftOrderId = draft.Id,
            BaseOriginUrl = "https://shop.test"
        });
        linkRes.Success.ShouldBeTrue();

        // 1. Verify ProcessExpirationsAsync does NOT release a pinned (future) hold
        var expiredCountWhilePinned = await draftService.ProcessExpirationsAsync();
        expiredCountWhilePinned.ShouldBe(0);

        await using (var checkDb = _fixture.CreateDbContext())
        {
            var pwBefore = await checkDb.ProductWarehouses.AsNoTracking()
                .SingleAsync(x => x.ProductId == product.Id && x.WarehouseId == warehouse.Id);
            pwBefore.ReservedStock.ShouldBe(2);
        }

        // 2. Start hosted draft checkout via controller (persists basket bound to DraftOrderId)
        var controller = new DraftOrderCheckoutController(
            draftService,
            checkoutService,
            checkoutSessionService,
            _fixture.GetService<LineItemFactory>(),
            _fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD", EnableCheckout = true }),
            invoiceService: invoiceService);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        var startAction = await controller.StartDraftCheckout(linkRes.ResultObject!.Token);
        var okObj = startAction.ShouldBeOfType<OkObjectResult>();
        var basketId = (Guid)okObj.Value!.GetType().GetProperty("basketId")!.GetValue(okObj.Value)!;

        var basket = await checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basketId });
        basket.ShouldNotBeNull();
        var session = await checkoutSessionService.GetSessionAsync(basket.Id);

        // 3. GetOrderGroupsAsync MUST succeed (not self-deadlock on Available = 0!)
        var grouping = await checkoutService.GetOrderGroupsAsync(new GetOrderGroupsParameters
        {
            Basket = basket,
            Session = session
        });
        grouping.Success.ShouldBeTrue(string.Join("; ", grouping.Errors));
        grouping.Groups.Count.ShouldBe(1);
        grouping.Groups[0].WarehouseId.ShouldBe(warehouse.Id);

        // 4. CreateOrderFromBasketAsync MUST succeed and transfer the 2 reserved units cleanly
        var selectedOptions = new Dictionary<Guid, string>
        {
            [grouping.Groups[0].GroupId] = $"so:{shippingOption.Id}"
        };
        session.SelectedShippingOptions = selectedOptions;

        var invoiceRes = await invoiceService.CreateOrderFromBasketAsync(basket, session);
        invoiceRes.Success.ShouldBeTrue(string.Join("; ", invoiceRes.Messages.Select(m => m.Message)));
        invoiceRes.ResultObject.ShouldNotBeNull();

        await using (var afterDb = _fixture.CreateDbContext())
        {
            var pwAfter = await afterDb.ProductWarehouses.AsNoTracking()
                .SingleAsync(x => x.ProductId == product.Id && x.WarehouseId == warehouse.Id);
            pwAfter.ReservedStock.ShouldBe(2);

            var updatedDraft = await afterDb.DraftOrders.AsNoTracking().SingleAsync(d => d.Id == draft.Id);
            updatedDraft.ReserveInventory.ShouldBeFalse();
            updatedDraft.ConvertedInvoiceId.ShouldBe(invoiceRes.ResultObject.Id);
        }
    }

    [Fact]
    public async Task S07_10_ConcurrentDraftCheckoutBaskets_SupersedesUnpaidPriorAndBlocksOncePaidOrPending()
    {
        var draftService = _fixture.GetService<IDraftOrderService>();
        var checkoutService = _fixture.GetService<ICheckoutService>();
        var checkoutSessionService = _fixture.GetService<ICheckoutSessionService>();
        var invoiceService = _fixture.GetService<IInvoiceService>();
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Quote Warehouse", "US");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        shippingOption.SetShippingCosts([new Core.Shipping.Models.ShippingCost { CountryCode = "US", Cost = 5m }]);
        var customer = builder.CreateCustomer("b2b-race@test.com");
        var root = builder.CreateProductRoot("B2B Unit");
        var product = builder.CreateProduct("B2B Unit", root, price: 100m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 2, reservedStock: 0, trackStock: true);
        await builder.SaveChangesAsync();

        var draftRes = await draftService.CreateAsync(new CreateDraftOrderDto
        {
            CustomerId = customer.Id,
            CustomerEmail = customer.Email,
            CurrencyCode = "USD",
            BillingAddress = new AddressDto
            {
                Name = "AP Buyer",
                AddressOne = "10 Corp Way",
                TownCity = "Boston",
                PostalCode = "02110",
                CountryCode = "US",
                Email = customer.Email
            },
            ShippingSameAsBilling = true,
            SelectedShippingOptionId = shippingOption.Id,
            ShippingAmount = 5m,
            ReserveInventory = false,
            LineItems =
            [
                new CreateDraftOrderLineItemDto
                {
                    ProductId = product.Id,
                    WarehouseId = warehouse.Id,
                    Sku = product.Sku,
                    Name = "B2B Unit",
                    Quantity = 2,
                    UnitPrice = 100m,
                    IsTaxable = false
                }
            ]
        });
        var draft = draftRes.ResultObject!;
        var linkRes = await draftService.GeneratePaymentLinkAsync(new GenerateDraftPaymentLinkParameters
        {
            DraftOrderId = draft.Id,
            BaseOriginUrl = "https://shop.test"
        });
        var token = linkRes.ResultObject!.Token;

        async Task<(Basket Basket, CheckoutSession Session)> CreateTabCheckoutAsync()
        {
            var ctrl = new DraftOrderCheckoutController(
                draftService,
                checkoutService,
                checkoutSessionService,
                _fixture.GetService<LineItemFactory>(),
                _fixture.GetService<ICurrencyService>(),
                Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD", EnableCheckout = true }),
                invoiceService: invoiceService);
            ctrl.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

            var res = await ctrl.StartDraftCheckout(token);
            var ok = res.ShouldBeOfType<OkObjectResult>();
            var bId = (Guid)ok.Value!.GetType().GetProperty("basketId")!.GetValue(ok.Value)!;
            var b = (await checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = bId }))!;
            var s = await checkoutSessionService.GetSessionAsync(b.Id);
            var g = await checkoutService.GetOrderGroupsAsync(new GetOrderGroupsParameters { Basket = b, Session = s });
            g.Success.ShouldBeTrue();
            s.SelectedShippingOptions = new Dictionary<Guid, string>
            {
                [g.Groups[0].GroupId] = $"so:{shippingOption.Id}"
            };
            return (b, s);
        }

        // Open Tab 1 via controller, and simulate Tab 2 (second device/browser session) with a distinct basket bound to the same DraftOrder
        var (basket1, session1) = await CreateTabCheckoutAsync();
        var basket2 = checkoutService.CreateBasket(draft.CurrencyCode, draft.CurrencySymbol, draft.CustomerId);
        basket2.BillingAddress = basket1.BillingAddress;
        basket2.ShippingAddress = basket1.ShippingAddress;
        basket2.ProtectedExtendedDataJson = basket1.ProtectedExtendedDataJson;
        foreach (var li in basket1.LineItems)
        {
            var copy = LineItemFactory.CreateCustomLineItem(
                Guid.Empty,
                li.Name ?? "B2B Unit",
                li.Sku ?? "SKU",
                li.Amount,
                li.Cost,
                li.Quantity,
                li.IsTaxable,
                li.TaxRate);
            copy.ProductId = li.ProductId;
            copy.LineItemType = li.LineItemType;
            copy.TaxGroupId = li.TaxGroupId;
            copy.ExtendedData[Constants.ExtendedDataKeys.DraftOrderId] = draft.Id.ToString();
            copy.ExtendedData[Constants.ExtendedDataKeys.DraftOrderNumber] = draft.DraftNumber;
            basket2.LineItems.Add(copy);
        }
        await checkoutService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket2,
            CountryCode = basket2.ShippingAddress.CountryCode,
            ShippingAmountOverride = draft.ShippingAmount
        });
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket2 });
        await checkoutSessionService.SaveAddressesAsync(new SaveSessionAddressesParameters
        {
            BasketId = basket2.Id,
            Billing = basket2.BillingAddress,
            Shipping = basket2.ShippingAddress,
            SameAsBilling = true
        });
        var session2 = await checkoutSessionService.GetSessionAsync(basket2.Id);
        var g2 = await checkoutService.GetOrderGroupsAsync(new GetOrderGroupsParameters { Basket = basket2, Session = session2 });
        g2.Success.ShouldBeTrue();
        session2.SelectedShippingOptions = new Dictionary<Guid, string>
        {
            [g2.Groups[0].GroupId] = $"so:{shippingOption.Id}"
        };
        basket1.Id.ShouldNotBe(basket2.Id);

        // Tab 1 creates Invoice 1
        var inv1Res = await invoiceService.CreateOrderFromBasketAsync(basket1, session1);
        inv1Res.Success.ShouldBeTrue();
        var inv1 = inv1Res.ResultObject!;

        // Tab 2 creates Invoice 2 while Invoice 1 is still unpaid -> Invoice 1 MUST be superseded (cancelled)
        // and stock MUST remain reserved at 2 (not 4!)
        var inv2Res = await invoiceService.CreateOrderFromBasketAsync(basket2, session2);
        inv2Res.Success.ShouldBeTrue(string.Join("; ", inv2Res.Messages.Select(m => m.Message)));
        var inv2 = inv2Res.ResultObject!;
        inv2.Id.ShouldNotBe(inv1.Id);

        await using (var db = _fixture.CreateDbContext())
        {
            var reloadedInv1 = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == inv1.Id);
            reloadedInv1.IsCancelled.ShouldBeTrue();

            var reloadedInv2 = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == inv2.Id);
            reloadedInv2.IsCancelled.ShouldBeFalse();

            var reloadedDraft = await db.DraftOrders.AsNoTracking().SingleAsync(d => d.Id == draft.Id);
            reloadedDraft.ConvertedInvoiceId.ShouldBe(inv2.Id);

            var pw = await db.ProductWarehouses.AsNoTracking()
                .SingleAsync(x => x.ProductId == product.Id && x.WarehouseId == warehouse.Id);
            pw.ReservedStock.ShouldBe(2);
        }

        // Simulate in-flight payment redirect (PendingPaymentInitiatedUtc) on Invoice 2
        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                var tracked = await db.Invoices.SingleAsync(i => i.Id == inv2.Id);
                tracked.ExtendedData[Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc] = DateTime.UtcNow.ToString("O");
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        // Tab 3 via controller MUST receive 410 Gone
        var ctrl3 = new DraftOrderCheckoutController(
            draftService,
            checkoutService,
            checkoutSessionService,
            _fixture.GetService<LineItemFactory>(),
            _fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD", EnableCheckout = true }),
            invoiceService: invoiceService);
        ctrl3.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        var start3 = await ctrl3.StartDraftCheckout(token);
        var goneResult = start3.ShouldBeOfType<ObjectResult>();
        goneResult.StatusCode.ShouldBe(StatusCodes.Status410Gone);

        // Direct CreateOrderFromBasketAsync from stale Tab 1 basket MUST ALSO be rejected
        var staleRetry = await invoiceService.CreateOrderFromBasketAsync(basket1, session1);
        staleRetry.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task S07_19_CreateDraftAfterDeletingSixDrafts_GeneratesMonotonicNextNumberWithoutCollision()
    {
        var draftService = _fixture.GetService<IDraftOrderService>();
        var createdIds = new List<Guid>();

        for (var i = 0; i < 10; i++)
        {
            var res = await draftService.CreateAsync(new CreateDraftOrderDto
            {
                CustomerEmail = $"draft{i}@test.com",
                CurrencyCode = "USD",
                BillingAddress = new AddressDto { Name = $"Buyer {i}", CountryCode = "US", Email = $"draft{i}@test.com" },
                LineItems = [new CreateDraftOrderLineItemDto { Name = "Custom Quote", Quantity = 1, UnitPrice = 50m }]
            });
            res.Success.ShouldBeTrue();
            createdIds.Add(res.ResultObject!.Id);
        }

        // Delete the first 6 drafts (previously caused COUNT(*)+1+offset[0..4] to collide on DRF-0005..DRF-0009!)
        for (var i = 0; i < 6; i++)
        {
            var del = await draftService.DeleteAsync(createdIds[i]);
            del.Success.ShouldBeTrue();
        }

        // Next draft MUST succeed cleanly with DRF-0011
        var nextRes = await draftService.CreateAsync(new CreateDraftOrderDto
        {
            CustomerEmail = "draft11@test.com",
            CurrencyCode = "USD",
            BillingAddress = new AddressDto { Name = "Buyer 11", CountryCode = "US", Email = "draft11@test.com" },
            LineItems = [new CreateDraftOrderLineItemDto { Name = "Custom Quote 11", Quantity = 1, UnitPrice = 50m }]
        });
        nextRes.Success.ShouldBeTrue(string.Join("; ", nextRes.Messages.Select(m => m.Message)));
        nextRes.ResultObject!.DraftNumber.ShouldBe("DRF-0011");
    }

    [Fact]
    public async Task S07_11_DigitalDownloads_CreatesIncrementalUpsellLinksAndRevokesOnCancelOrRefund()
    {
        var digitalService = _fixture.GetService<IDigitalProductService>();
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("digital-upsell@test.com");
        var warehouse = builder.CreateWarehouse("Digital Hub", "US");
        var shippingOption = builder.CreateShippingOption("Instant", warehouse, fixedCost: 0m);

        var ebookRoot = builder.CreateProductRoot("Ebook A");
        ebookRoot.IsDigitalProduct = true;
        var ebookMediaId = Guid.NewGuid().ToString();
        ebookRoot.SetDigitalFileIds([ebookMediaId]);
        var ebookProduct = builder.CreateProduct("Ebook A", ebookRoot, price: 20m);

        var audioRoot = builder.CreateProductRoot("Audiobook B");
        audioRoot.IsDigitalProduct = true;
        var audioMediaId = Guid.NewGuid().ToString();
        audioRoot.SetDigitalFileIds([audioMediaId]);
        var audioProduct = builder.CreateProduct("Audiobook B", audioRoot, price: 29m);

        var invoice = builder.CreateInvoice(total: 20m, customer: customer);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Completed);
        var ebookLine = builder.CreateLineItem(order, ebookProduct, quantity: 1, amount: 20m, taxRate: 0m);
        var paid1 = builder.CreatePayment(invoice, amount: 20m, currencyCode: "USD");
        paid1.PaymentType = PaymentType.Payment;
        paid1.CaptureStatus = PaymentCaptureStatus.Captured;
        paid1.PaymentSuccess = true;
        await builder.SaveChangesAsync();

        // 1. Initial link creation -> creates Ebook A link
        var initialRes = await digitalService.CreateDownloadLinksWithStatusAsync(
            new CreateDownloadLinksParameters { InvoiceId = invoice.Id });
        initialRes.Success.ShouldBeTrue();
        initialRes.ResultObject!.CreatedNewLinks.ShouldBeTrue();
        initialRes.ResultObject.Links.Count.ShouldBe(1);
        var originalEbookLinkId = initialRes.ResultObject.Links[0].Id;

        // 2. Idempotent repeat -> CreatedNewLinks == false
        var repeatRes = await digitalService.CreateDownloadLinksWithStatusAsync(
            new CreateDownloadLinksParameters { InvoiceId = invoice.Id });
        repeatRes.ResultObject!.CreatedNewLinks.ShouldBeFalse();
        repeatRes.ResultObject.Links.Count.ShouldBe(1);

        // 3. Simulate post-purchase upsell adding Audiobook B line item to the same invoice
        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                var trackedOrder = await db.Orders.Include(o => o.LineItems).SingleAsync(o => o.Id == order.Id);
                var upsellLine = LineItemFactory.CreateCustomLineItem(
                    trackedOrder.Id,
                    "Audiobook B",
                    audioProduct.Sku!,
                    29m,
                    0m,
                    1,
                    isTaxable: false,
                    taxRate: 0m);
                upsellLine.ProductId = audioProduct.Id;
                upsellLine.LineItemType = LineItemType.Product;
                db.LineItems.Add(upsellLine);
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        // Calling CreateDownloadLinksWithStatusAsync MUST create Audiobook B's link without duplicating Ebook A
        var upsellRes = await digitalService.CreateDownloadLinksWithStatusAsync(
            new CreateDownloadLinksParameters { InvoiceId = invoice.Id });
        upsellRes.Success.ShouldBeTrue();
        upsellRes.ResultObject!.CreatedNewLinks.ShouldBeTrue();
        upsellRes.ResultObject.Links.Count.ShouldBe(2);
        upsellRes.ResultObject.Links.ShouldContain(l => l.Id == originalEbookLinkId && l.MediaId == ebookMediaId);
        upsellRes.ResultObject.Links.ShouldContain(l => l.MediaId == audioMediaId);

        var audioLink = upsellRes.ResultObject.Links.Single(l => l.MediaId == audioMediaId);

        // 4. Fully refund the invoice -> ValidateDownloadTokenAsync, RecordDownloadAsync, and list endpoints MUST block/exclude
        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                db.Payments.Add(new Payment
                {
                    InvoiceId = invoice.Id,
                    Amount = -20m,
                    CurrencyCode = "USD",
                    PaymentType = PaymentType.Refund,
                    PaymentSuccess = true
                });
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        var refundedValidation = await digitalService.ValidateDownloadTokenAsync(new ValidateDownloadTokenParameters
        {
            Token = audioLink.Token,
            CustomerId = customer.Id
        });
        refundedValidation.Success.ShouldBeFalse();
        refundedValidation.Messages.First().Message!.ShouldContain("revoked", Case.Insensitive);

        var refundedRecord = await digitalService.RecordDownloadAsync(audioLink.Id);
        refundedRecord.Success.ShouldBeFalse();

        (await digitalService.GetCustomerDownloadsAsync(new GetCustomerDownloadsParameters { CustomerId = customer.Id }))
            .ShouldBeEmpty();
        (await digitalService.GetInvoiceDownloadsAsync(invoice.Id))
            .ShouldBeEmpty();

        // 5. Also verify cancelled invoice blocks validation & lists
        var builder2 = _fixture.CreateDataBuilder();
        var inv2 = builder2.CreateInvoice(total: 20m, customer: customer);
        var order2 = builder2.CreateOrder(inv2, warehouse, shippingOption, OrderStatus.Completed);
        builder2.CreateLineItem(order2, ebookProduct, quantity: 1, amount: 20m, taxRate: 0m);
        await builder2.SaveChangesAsync();

        var inv2Links = await digitalService.CreateDownloadLinksAsync(new CreateDownloadLinksParameters { InvoiceId = inv2.Id });
        var inv2Token = inv2Links.ResultObject!.Single().Token;

        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                var tracked = await db.Invoices.SingleAsync(i => i.Id == inv2.Id);
                tracked.IsCancelled = true;
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        var cancelledValidation = await digitalService.ValidateDownloadTokenAsync(new ValidateDownloadTokenParameters
        {
            Token = inv2Token,
            CustomerId = customer.Id
        });
        cancelledValidation.Success.ShouldBeFalse();
        cancelledValidation.Messages.First().Message!.ShouldContain("revoked", Case.Insensitive);
        (await digitalService.GetCustomerDownloadsAsync(new GetCustomerDownloadsParameters { CustomerId = customer.Id }))
            .ShouldBeEmpty();
    }

    [Fact]
    public async Task S10_09_GetCustomerDownloadsAsync_ScopesByActiveStore()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var digitalService = _fixture.GetService<IDigitalProductService>();

        var storeBRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store B Digital",
            StoreKey = "store-b-digital"
        });
        storeBRes.Success.ShouldBeTrue();
        var storeB = storeBRes.ResultObject!;
        var storeA = (await multiStoreService.GetDefaultStoreAsync())!;

        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("multistore-dl@test.com");
        var warehouse = builder.CreateWarehouse("Digital Hub", "US");
        var shippingOption = builder.CreateShippingOption("Instant", warehouse, fixedCost: 0m);

        var rootA = builder.CreateProductRoot("Store A PDF");
        rootA.IsDigitalProduct = true;
        var mediaA = Guid.NewGuid().ToString();
        rootA.SetDigitalFileIds([mediaA]);
        var prodA = builder.CreateProduct("Store A PDF", rootA, price: 10m);

        var rootB = builder.CreateProductRoot("Store B PDF");
        rootB.IsDigitalProduct = true;
        var mediaB = Guid.NewGuid().ToString();
        rootB.SetDigitalFileIds([mediaB]);
        var prodB = builder.CreateProduct("Store B PDF", rootB, price: 10m);

        var invA = builder.CreateInvoice(total: 10m, customer: customer);
        invA.StoreId = storeA.Id;
        var orderA = builder.CreateOrder(invA, warehouse, shippingOption, OrderStatus.Completed);
        builder.CreateLineItem(orderA, prodA, quantity: 1, amount: 10m, taxRate: 0m);

        var invB = builder.CreateInvoice(total: 10m, customer: customer);
        invB.StoreId = storeB.Id;
        var orderB = builder.CreateOrder(invB, warehouse, shippingOption, OrderStatus.Completed);
        builder.CreateLineItem(orderB, prodB, quantity: 1, amount: 10m, taxRate: 0m);
        await builder.SaveChangesAsync();

        (await digitalService.CreateDownloadLinksAsync(new CreateDownloadLinksParameters { InvoiceId = invA.Id })).Success.ShouldBeTrue();
        (await digitalService.CreateDownloadLinksAsync(new CreateDownloadLinksParameters { InvoiceId = invB.Id })).Success.ShouldBeTrue();

        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, false))
        {
            var storeBLinks = await digitalService.GetCustomerDownloadsAsync(new GetCustomerDownloadsParameters
            {
                CustomerId = customer.Id
            });
            storeBLinks.Count.ShouldBe(1);
            storeBLinks[0].MediaId.ShouldBe(mediaB);
        }

        using (storeContext.BeginScope(storeA.Id, storeA.StoreKey, true))
        {
            var storeALinks = await digitalService.GetCustomerDownloadsAsync(new GetCustomerDownloadsParameters
            {
                CustomerId = customer.Id
            });
            storeALinks.Count.ShouldBe(1);
            storeALinks[0].MediaId.ShouldBe(mediaA);
        }
    }

    [Fact]
    public async Task S07_22_MaxDownloadsPerLink_ExplicitZeroIsUnlimitedWhileUnsetInheritsDefault()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("maxdl@test.com");
        var warehouse = builder.CreateWarehouse("Digital Hub", "US");
        var shippingOption = builder.CreateShippingOption("Instant", warehouse, fixedCost: 0m);

        // Product 1: explicit MaxDownloadsPerLink = 0 (unlimited!)
        var unlimitedRoot = builder.CreateProductRoot("Open Manual");
        unlimitedRoot.IsDigitalProduct = true;
        var unlimitedMediaId = Guid.NewGuid().ToString();
        unlimitedRoot.SetDigitalFileIds([unlimitedMediaId]);
        unlimitedRoot.SetMaxDownloadsPerLink(0);
        var unlimitedProduct = builder.CreateProduct("Open Manual", unlimitedRoot, price: 0m);

        // Product 2: MaxDownloadsPerLink NOT set (should inherit DefaultMaxDownloadsPerLink = 5)
        var defaultRoot = builder.CreateProductRoot("Licensed Software");
        defaultRoot.IsDigitalProduct = true;
        var defaultMediaId = Guid.NewGuid().ToString();
        defaultRoot.SetDigitalFileIds([defaultMediaId]);
        var defaultProduct = builder.CreateProduct("Licensed Software", defaultRoot, price: 99m);

        var invoice = builder.CreateInvoice(total: 99m, customer: customer);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Completed);
        builder.CreateLineItem(order, unlimitedProduct, quantity: 1, amount: 0m, taxRate: 0m);
        builder.CreateLineItem(order, defaultProduct, quantity: 1, amount: 99m, taxRate: 0m);
        await builder.SaveChangesAsync();

        var customSettings = Options.Create(new MerchelloSettings
        {
            DefaultMaxDownloadsPerLink = 5,
            DefaultDownloadLinkExpiryDays = 30,
            DownloadTokenSecret = "0123456789abcdef0123456789abcdef0123456789abcdef",
            Store = new StoreSettings { WebsiteUrl = "https://shop.test" }
        });

        var digitalService = new DigitalProductService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IInvoiceService>(),
            _fixture.GetService<IProductService>(),
            _fixture.GetService<IMediaService>(),
            new DownloadLinkFactory(customSettings),
            customSettings,
            NullLogger<DigitalProductService>.Instance,
            paymentService: _fixture.GetService<IPaymentService>());

        var res = await digitalService.CreateDownloadLinksAsync(new CreateDownloadLinksParameters { InvoiceId = invoice.Id });
        res.Success.ShouldBeTrue();
        var links = res.ResultObject!;
        links.Count.ShouldBe(2);

        // Explicit 0 -> unlimited (null persisted on DownloadLink.MaxDownloads)
        var unlimitedLink = links.Single(l => l.MediaId == unlimitedMediaId);
        unlimitedLink.MaxDownloads.ShouldBeNull();

        // Unset -> inherits DefaultMaxDownloadsPerLink = 5
        var defaultLink = links.Single(l => l.MediaId == defaultMediaId);
        defaultLink.MaxDownloads.ShouldBe(5);
    }
}
