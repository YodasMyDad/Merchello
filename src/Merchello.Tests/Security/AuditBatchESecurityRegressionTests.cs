using Merchello.Controllers;
using Merchello.Core.Accounting;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Actions.Dtos;
using Merchello.Core.Actions.Interfaces;
using Merchello.Core.Actions.Models;
using Merchello.Core.AddressLookup.Services.Interfaces;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Factories;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Email;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Models;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.RateLimiting.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Umbraco.Cms.Web.Common.Security;
using Xunit;
using ActionContext = Merchello.Core.Actions.Models.ActionContext;

namespace Merchello.Tests.Security;

/// <summary>
/// Regression tests for Audit Batch E security and multi-store fixes:
/// - SEC-01: Prevent anonymous unverified takeover of guest customer records with prior history.
/// - SEC-02: Enforce per-store staff access on by-ID invoice, order, shipment, payment, and action endpoints.
/// - FE-03: Reject mismatched StoreKey payloads on SaveStoreConfigurationAsync / SettingsApiController.
/// </summary>
[Collection("Integration Tests")]
public class AuditBatchESecurityRegressionTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICustomerService _customerService;
    private readonly IInvoiceService _invoiceService;
    private readonly IMerchelloStoreSettingsService _storeSettingsService;
    private readonly IStoreContext _storeContext;

    public AuditBatchESecurityRegressionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.MockHttpContext.ClearSession();
        _customerService = fixture.GetService<ICustomerService>();
        _invoiceService = fixture.GetService<IInvoiceService>();
        _storeSettingsService = fixture.GetService<IMerchelloStoreSettingsService>();
        _storeContext = fixture.GetService<IStoreContext>();
    }

    // =====================================================
    // SEC-01: Guest Customer Account Takeover Protection
    // =====================================================

    [Fact]
    public async Task SEC01_SaveAddressesWithPassword_ExistingGuestWithInvoice_BlocksMemberCreationAndLinking()
    {
        // Arrange - Unlinked guest customer with an existing invoice
        const string victimEmail = "victim-invoice@example.com";
        var dataBuilder = _fixture.CreateDataBuilder();
        var victimCustomer = dataBuilder.CreateCustomer(victimEmail, "Victim", "Guest");
        victimCustomer.MemberKey = null;
        dataBuilder.CreateInvoice(victimEmail, total: 150m, customer: victimCustomer);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var memberServiceMock = new Mock<ICheckoutMemberService>();
        memberServiceMock
            .Setup(x => x.CreateMemberAsync(It.IsAny<CreateCheckoutMemberParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Guid.NewGuid());

        var checkoutService = ActivatorUtilities.CreateInstance<CheckoutService>(
            _fixture.ServiceProvider,
            memberServiceMock.Object);

        var basket = await CreatePersistedBasketWithLineItemAsync(checkoutService);

        // Act - Anonymous attacker supplies victim's email + chosen password during checkout
        var result = await checkoutService.SaveAddressesAsync(new SaveAddressesParameters
        {
            Basket = basket,
            Email = victimEmail,
            BillingAddress = BuildAddressDto(victimEmail),
            ShippingSameAsBilling = true,
            Password = "AttackerPassword123!"
        });

        // Assert - Checkout save succeeds, but member creation & customer linking are strictly blocked
        result.Success.ShouldBeTrue();
        memberServiceMock.Verify(
            x => x.CreateMemberAsync(It.IsAny<CreateCheckoutMemberParameters>(), It.IsAny<CancellationToken>()),
            Times.Never);

        var persistedCustomer = await _customerService.GetByEmailAsync(victimEmail);
        persistedCustomer.ShouldNotBeNull();
        persistedCustomer!.MemberKey.ShouldBeNull();
        result.ResultObject!.CustomerId.ShouldBeNull();
    }

    [Fact]
    public async Task SEC01_SaveAddressesWithPassword_ExistingGuestWithSavedAddress_BlocksMemberCreationAndLinking()
    {
        // Arrange - Unlinked guest customer with a saved address (no invoices)
        const string victimEmail = "victim-address@example.com";
        var dataBuilder = _fixture.CreateDataBuilder();
        var victimCustomer = dataBuilder.CreateCustomer(victimEmail, "Address", "Owner");
        victimCustomer.MemberKey = null;
        await dataBuilder.SaveChangesAsync();

        _fixture.DbContext.CustomerAddresses.Add(new CustomerAddress
        {
            CustomerId = victimCustomer.Id,
            Label = "Home",
            AddressType = AddressType.Both,
            Name = "Address Owner",
            AddressOne = "10 Downing St",
            TownCity = "London",
            PostalCode = "SW1A 2AA",
            CountryCode = "GB",
            IsDefault = true
        });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var memberServiceMock = new Mock<ICheckoutMemberService>();
        memberServiceMock
            .Setup(x => x.CreateMemberAsync(It.IsAny<CreateCheckoutMemberParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Guid.NewGuid());

        var checkoutService = ActivatorUtilities.CreateInstance<CheckoutService>(
            _fixture.ServiceProvider,
            memberServiceMock.Object);

        var basket = await CreatePersistedBasketWithLineItemAsync(checkoutService);

        // Act
        var result = await checkoutService.SaveAddressesAsync(new SaveAddressesParameters
        {
            Basket = basket,
            Email = victimEmail,
            BillingAddress = BuildAddressDto(victimEmail),
            ShippingSameAsBilling = true,
            Password = "AttackerPassword123!"
        });

        // Assert
        result.Success.ShouldBeTrue();
        memberServiceMock.Verify(
            x => x.CreateMemberAsync(It.IsAny<CreateCheckoutMemberParameters>(), It.IsAny<CancellationToken>()),
            Times.Never);
        (await _customerService.GetByEmailAsync(victimEmail))!.MemberKey.ShouldBeNull();
    }

    [Fact]
    public async Task SEC01_SaveAddressesWithPassword_ExistingGuestWithSavedPaymentMethod_BlocksMemberCreationAndLinking()
    {
        // Arrange - Unlinked guest customer with a saved payment method
        const string victimEmail = "victim-card@example.com";
        var dataBuilder = _fixture.CreateDataBuilder();
        var victimCustomer = dataBuilder.CreateCustomer(victimEmail, "Card", "Owner");
        victimCustomer.MemberKey = null;
        await dataBuilder.SaveChangesAsync();

        _fixture.DbContext.SavedPaymentMethods.Add(new SavedPaymentMethod
        {
            CustomerId = victimCustomer.Id,
            ProviderAlias = "stripe",
            ProviderMethodId = "pm_test_1234",
            MethodType = SavedPaymentMethodType.Card,
            CardBrand = "visa",
            Last4 = "4242",
            DisplayLabel = "Visa ending in 4242"
        });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var memberServiceMock = new Mock<ICheckoutMemberService>();
        memberServiceMock
            .Setup(x => x.CreateMemberAsync(It.IsAny<CreateCheckoutMemberParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Guid.NewGuid());

        var checkoutService = ActivatorUtilities.CreateInstance<CheckoutService>(
            _fixture.ServiceProvider,
            memberServiceMock.Object);

        var basket = await CreatePersistedBasketWithLineItemAsync(checkoutService);

        // Act
        var result = await checkoutService.SaveAddressesAsync(new SaveAddressesParameters
        {
            Basket = basket,
            Email = victimEmail,
            BillingAddress = BuildAddressDto(victimEmail),
            ShippingSameAsBilling = true,
            Password = "AttackerPassword123!"
        });

        // Assert
        result.Success.ShouldBeTrue();
        memberServiceMock.Verify(
            x => x.CreateMemberAsync(It.IsAny<CreateCheckoutMemberParameters>(), It.IsAny<CancellationToken>()),
            Times.Never);
        (await _customerService.GetByEmailAsync(victimEmail))!.MemberKey.ShouldBeNull();
    }

    [Fact]
    public async Task SEC01_SaveAddressesWithPassword_BrandNewAndZeroHistoryCustomers_CreateAndLinkNormally()
    {
        // Arrange 1 - Brand-new email (no existing customer record)
        const string newEmail = "fresh-shopper@example.com";
        var newMemberKey = Guid.NewGuid();
        var memberServiceMock = new Mock<ICheckoutMemberService>();
        memberServiceMock
            .Setup(x => x.CreateMemberAsync(
                It.Is<CreateCheckoutMemberParameters>(p => p.Email == newEmail),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(newMemberKey);

        // Arrange 2 - Existing unlinked customer with ZERO history
        const string zeroHistoryEmail = "zero-history@example.com";
        var zeroHistoryMemberKey = Guid.NewGuid();
        var dataBuilder = _fixture.CreateDataBuilder();
        var zeroHistoryCustomer = dataBuilder.CreateCustomer(zeroHistoryEmail, "Zero", "History");
        zeroHistoryCustomer.MemberKey = null;
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        memberServiceMock
            .Setup(x => x.CreateMemberAsync(
                It.Is<CreateCheckoutMemberParameters>(p => p.Email == zeroHistoryEmail),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(zeroHistoryMemberKey);

        var checkoutService = ActivatorUtilities.CreateInstance<CheckoutService>(
            _fixture.ServiceProvider,
            memberServiceMock.Object);

        var basket1 = await CreatePersistedBasketWithLineItemAsync(checkoutService);
        var basket2 = await CreatePersistedBasketWithLineItemAsync(checkoutService);

        // Act 1 - Brand-new email
        var result1 = await checkoutService.SaveAddressesAsync(new SaveAddressesParameters
        {
            Basket = basket1,
            Email = newEmail,
            BillingAddress = BuildAddressDto(newEmail),
            ShippingSameAsBilling = true,
            Password = "StrongPassword123!"
        });

        // Act 2 - Zero-history existing customer
        var result2 = await checkoutService.SaveAddressesAsync(new SaveAddressesParameters
        {
            Basket = basket2,
            Email = zeroHistoryEmail,
            BillingAddress = BuildAddressDto(zeroHistoryEmail),
            ShippingSameAsBilling = true,
            Password = "StrongPassword123!"
        });

        // Assert - Both create and link normally
        result1.Success.ShouldBeTrue();
        var linkedNew = await _customerService.GetByEmailAsync(newEmail);
        linkedNew.ShouldNotBeNull();
        linkedNew!.MemberKey.ShouldBe(newMemberKey);
        result1.ResultObject!.CustomerId.ShouldBe(linkedNew.Id);

        result2.Success.ShouldBeTrue();
        var linkedZeroHistory = await _customerService.GetByEmailAsync(zeroHistoryEmail);
        linkedZeroHistory.ShouldNotBeNull();
        linkedZeroHistory!.MemberKey.ShouldBe(zeroHistoryMemberKey);
        result2.ResultObject!.CustomerId.ShouldBe(zeroHistoryCustomer.Id);
    }

    [Fact]
    public async Task SEC01_CheckoutMemberService_CreateMemberAsync_DirectlyCalledForCustomerWithHistory_ReturnsNullWithoutCreatingMember()
    {
        // Arrange - Unlinked guest customer with prior invoice
        const string victimEmail = "direct-create-victim@example.com";
        var dataBuilder = _fixture.CreateDataBuilder();
        var victimCustomer = dataBuilder.CreateCustomer(victimEmail, "Direct", "Victim");
        victimCustomer.MemberKey = null;
        dataBuilder.CreateInvoice(victimEmail, total: 95m, customer: victimCustomer);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock
            .Setup(m => m.FindByEmailAsync(victimEmail))
            .ReturnsAsync((MemberIdentityUser?)null);

        var memberSignInManagerMock = new Mock<IMemberSignInManager>();
        var memberGroupServiceMock = new Mock<IMemberGroupService>();
        memberGroupServiceMock
            .Setup(g => g.GetByNameAsync(It.IsAny<string>()))
            .ReturnsAsync(new MemberGroup { Name = "MerchelloCustomer" });

        var memberService = new CheckoutMemberService(
            memberManagerMock.Object,
            memberSignInManagerMock.Object,
            memberGroupServiceMock.Object,
            _customerService,
            _fixture.GetService<CustomerFactory>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            Options.Create(new MerchelloSettings()),
            Options.Create(new IdentityOptions()),
            new Mock<IHttpContextAccessor>().Object,
            NullLogger<CheckoutMemberService>.Instance);

        // Act
        var memberKey = await memberService.CreateMemberAsync(new CreateCheckoutMemberParameters
        {
            Email = victimEmail,
            Password = "AttackerPassword123!",
            Name = "Attacker"
        });

        // Assert - Must refuse to create or sign in a new member for a guest record with history
        memberKey.ShouldBeNull();
        memberManagerMock.Verify(
            m => m.CreateAsync(It.IsAny<MemberIdentityUser>(), It.IsAny<string>()),
            Times.Never);
        memberSignInManagerMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task SEC01_CheckoutApiController_SignIn_DoesNotAutoLinkUnlinkedCustomerWithHistory()
    {
        // Arrange - Unlinked guest customer WITH prior invoice vs unlinked customer WITHOUT history
        const string historyEmail = "signin-history@example.com";
        const string cleanEmail = "signin-clean@example.com";
        var historyMemberKey = Guid.NewGuid();
        var cleanMemberKey = Guid.NewGuid();

        var dataBuilder = _fixture.CreateDataBuilder();
        var historyCustomer = dataBuilder.CreateCustomer(historyEmail, "History", "Guest");
        historyCustomer.MemberKey = null;
        dataBuilder.CreateInvoice(historyEmail, total: 80m, customer: historyCustomer);

        var cleanCustomer = dataBuilder.CreateCustomer(cleanEmail, "Clean", "Guest");
        cleanCustomer.MemberKey = null;
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var checkoutServiceMock = new Mock<ICheckoutService>();
        var checkoutMemberServiceMock = new Mock<ICheckoutMemberService>();
        checkoutMemberServiceMock
            .Setup(x => x.SignInAsync(historyEmail, "ValidPass1!", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SignInResultDto { Success = true, MemberKey = historyMemberKey });
        checkoutMemberServiceMock
            .Setup(x => x.SignInAsync(cleanEmail, "ValidPass1!", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SignInResultDto { Success = true, MemberKey = cleanMemberKey });

        var rateLimiterMock = new Mock<IRateLimiter>();
        rateLimiterMock
            .Setup(x => x.TryAcquire(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<TimeSpan>()))
            .Returns(RateLimitResult.Allowed(1, 30));

        var controller = new CheckoutApiController(
            checkoutServiceMock.Object,
            Mock.Of<ICheckoutSessionService>(),
            Mock.Of<ICheckoutValidator>(),
            checkoutMemberServiceMock.Object,
            Mock.Of<ICheckoutDiscountService>(),
            Mock.Of<IAddressLookupService>(),
            rateLimiterMock.Object,
            Mock.Of<IStorefrontContextService>(),
            Mock.Of<ICheckoutDtoMapper>(),
            Mock.Of<ICurrencyConversionService>(),
            Mock.Of<ICurrencyService>(),
            Options.Create(new MerchelloSettings()),
            NullLogger<CheckoutApiController>.Instance,
            customerService: _customerService);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        // Act 1 - Sign in with email belonging to unlinked customer that has prior history
        var historyResponse = await controller.SignIn(
            new SignInRequestDto { Email = historyEmail, Password = "ValidPass1!" },
            CancellationToken.None);

        // Assert 1 - Must NOT auto-link MemberKey or attach basket
        historyResponse.ShouldBeOfType<OkObjectResult>();
        var reloadedHistoryCustomer = await _customerService.GetByEmailAsync(historyEmail);
        reloadedHistoryCustomer!.MemberKey.ShouldBeNull();
        checkoutServiceMock.Verify(
            x => x.GetBasket(It.Is<GetBasketParameters>(p => p.CustomerId == historyCustomer.Id), It.IsAny<CancellationToken>()),
            Times.Never);

        // Act 2 - Sign in with email belonging to unlinked customer that has zero history
        var cleanResponse = await controller.SignIn(
            new SignInRequestDto { Email = cleanEmail, Password = "ValidPass1!" },
            CancellationToken.None);

        // Assert 2 - Clean zero-history customer IS linked and basket attached
        cleanResponse.ShouldBeOfType<OkObjectResult>();
        var reloadedCleanCustomer = await _customerService.GetByEmailAsync(cleanEmail);
        reloadedCleanCustomer!.MemberKey.ShouldBe(cleanMemberKey);
        checkoutServiceMock.Verify(
            x => x.GetBasket(It.Is<GetBasketParameters>(p => p.CustomerId == cleanCustomer.Id), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // =====================================================
    // SEC-02: Per-Store Staff Access on By-ID Endpoints
    // =====================================================

    [Fact]
    public async Task SEC02_OrdersApiController_StoreAScopedStaff_Gets404OnStoreBEndpoints()
    {
        // Arrange - Staff user scoped exclusively to Store A attempting to access Store B invoice/order/shipment
        var storeAId = Guid.NewGuid();
        var storeBId = Guid.NewGuid();
        var storeBInvoiceId = Guid.NewGuid();
        var storeBOrderId = Guid.NewGuid();
        var storeBShipmentId = Guid.NewGuid();

        var storeBInvoice = new Invoice
        {
            Id = storeBInvoiceId,
            StoreId = storeBId,
            InvoiceNumber = "INV-STORE-B"
        };
        var storeBOrder = new Order
        {
            Id = storeBOrderId,
            InvoiceId = storeBInvoiceId,
            Invoice = storeBInvoice
        };

        var storeContext = new StoreContext();
        storeContext.SetStore(storeAId, "store-a", isDefaultStore: false, isMultiStoreActive: true, isAllStoresScope: false);

        var invoiceServiceMock = new Mock<IInvoiceService>();
        invoiceServiceMock
            .Setup(x => x.GetInvoiceAsync(storeBInvoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(storeBInvoice);
        invoiceServiceMock
            .Setup(x => x.GetOrderWithDetailsAsync(storeBOrderId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(storeBOrder);
        invoiceServiceMock
            .Setup(x => x.GetInvoiceIdForShipmentAsync(storeBShipmentId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(storeBInvoiceId);

        var invoiceEditServiceMock = new Mock<IInvoiceEditService>();
        var fulfilmentSubmissionMock = new Mock<IFulfilmentSubmissionService>();
        var shipmentServiceMock = new Mock<IShipmentService>();
        var paymentServiceMock = new Mock<IPaymentService>();
        var orderHoldServiceMock = new Mock<IOrderHoldService>();
        var documentRendererMock = new Mock<IOrderDocumentRenderer>();
        var exportRendererMock = new Mock<IOrderExportRenderer>();
        var requestMapperMock = new Mock<IOrdersRequestMapper>();
        requestMapperMock
            .Setup(x => x.MapBatchMarkAsPaidParameters(It.IsAny<BatchMarkAsPaidDto>()))
            .Returns((BatchMarkAsPaidDto dto) => new BatchMarkAsPaidParameters
            {
                InvoiceIds = dto.InvoiceIds,
                PaymentMethod = dto.PaymentMethod,
                Reference = dto.Reference,
                DateReceived = dto.DateReceived
            });

        var controller = new OrdersApiController(
            paymentServiceMock.Object,
            invoiceServiceMock.Object,
            invoiceEditServiceMock.Object,
            Mock.Of<ICustomerService>(),
            fulfilmentSubmissionMock.Object,
            shipmentServiceMock.Object,
            Mock.Of<IReportingService>(),
            Mock.Of<IStatementService>(),
            Mock.Of<IProductService>(),
            Mock.Of<IAddressLookupService>(),
            Mock.Of<IOrdersDtoMapper>(),
            requestMapperMock.Object,
            Mock.Of<IBackOfficeSecurityAccessor>(),
            orderDocumentRenderer: documentRendererMock.Object,
            orderExportRenderer: exportRendererMock.Object,
            storeContext: storeContext,
            orderHoldService: orderHoldServiceMock.Object);

        // Act & Assert - Every by-ID invoice, order, shipment, and batch endpoint returns 404 for Store B
        (await controller.GetOrder(storeBInvoiceId, CancellationToken.None)).ShouldBeOfType<NotFoundResult>();
        (await controller.GetInvoiceForEdit(storeBInvoiceId, CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
        (await controller.PreviewEditInvoice(storeBInvoiceId, new EditInvoiceDto(), CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
        (await controller.EditInvoice(storeBInvoiceId, new EditInvoiceDto(), CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
        (await controller.AddNote(storeBInvoiceId, new AddInvoiceNoteDto { Text = "Unauthorized note" }, CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
        (await controller.UpdateBillingAddress(storeBInvoiceId, BuildAddressDto("x@example.com"), CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
        (await controller.UpdateShippingAddress(storeBInvoiceId, BuildAddressDto("x@example.com"), CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
        (await controller.UpdateOrderExtendedDataProperty(storeBInvoiceId, new UpdateOrderExtendedDataDto { Alias = "note", Value = "x" }, CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
        (await controller.UpdatePurchaseOrder(storeBInvoiceId, new UpdatePurchaseOrderDto { PurchaseOrder = "PO-999" }, CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
        (await controller.CancelInvoice(storeBInvoiceId, new CancelInvoiceDto { Reason = "Cancel" }, CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
        (await controller.GetFulfillmentSummary(storeBInvoiceId, CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
        (await controller.ApplyDiscount(storeBInvoiceId, new ApplyDiscountDto { DiscountId = Guid.NewGuid() }, CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
        (await controller.ReleaseOrderFulfillment(storeBOrderId, CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
        (await controller.RetryOrderFulfillment(storeBOrderId, CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
        (await controller.PlaceOrderHold(storeBOrderId, new PlaceOrderHoldDto { Reason = "x" }, CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
        (await controller.ReleaseOrderHold(storeBOrderId, new ReleaseOrderHoldDto { Reason = "x" }, CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
        (await controller.CreateShipment(storeBOrderId, new CreateShipmentDto { LineItems = new Dictionary<Guid, int> { [Guid.NewGuid()] = 1 } }, CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
        (await controller.UpdateShipment(storeBShipmentId, new UpdateShipmentDto { TrackingNumber = "TRK-1" }, CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
        (await controller.UpdateShipmentStatus(storeBShipmentId, new UpdateShipmentStatusDto { NewStatus = ShipmentStatus.Shipped }, CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
        (await controller.DeleteShipment(storeBShipmentId, CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
        (await controller.GetInvoicePdf(storeBInvoiceId, null, CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
        (await controller.GetPackingSlipPdf(storeBOrderId, true, null, CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
        (await controller.BatchMarkAsPaid(new BatchMarkAsPaidDto { InvoiceIds = [storeBInvoiceId], PaymentMethod = "cash" }, CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
        (await controller.BatchPrintOrders(new BatchPrintOrdersDto { InvoiceIds = [storeBInvoiceId] }, CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
        (await controller.BatchExportOrders(new BatchExportOrdersDto { InvoiceIds = [storeBInvoiceId] }, CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();

        // Verify zero downstream mutations ran against Store B
        invoiceServiceMock.Verify(x => x.AddNoteAsync(It.IsAny<AddInvoiceNoteParameters>(), It.IsAny<CancellationToken>()), Times.Never);
        invoiceServiceMock.Verify(x => x.UpdateBillingAddressAsync(It.IsAny<Guid>(), It.IsAny<Address>(), It.IsAny<CancellationToken>()), Times.Never);
        invoiceServiceMock.Verify(x => x.UpdateShippingAddressAsync(It.IsAny<Guid>(), It.IsAny<Address>(), It.IsAny<CancellationToken>()), Times.Never);
        invoiceServiceMock.Verify(x => x.UpdatePurchaseOrderAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        invoiceServiceMock.Verify(x => x.CancelInvoiceAsync(It.IsAny<CancelInvoiceParameters>(), It.IsAny<CancellationToken>()), Times.Never);
        invoiceServiceMock.Verify(x => x.ApplyPromotionalDiscountAsync(It.IsAny<ApplyPromotionalDiscountParameters>(), It.IsAny<CancellationToken>()), Times.Never);
        invoiceEditServiceMock.Verify(x => x.GetInvoiceForEditAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        invoiceEditServiceMock.Verify(x => x.EditInvoiceAsync(It.IsAny<EditInvoiceParameters>(), It.IsAny<CancellationToken>()), Times.Never);
        fulfilmentSubmissionMock.Verify(x => x.SubmitOrderAsync(It.IsAny<SubmitFulfilmentOrderParameters>(), It.IsAny<CancellationToken>()), Times.Never);
        fulfilmentSubmissionMock.Verify(x => x.RetryOrderAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        orderHoldServiceMock.VerifyNoOtherCalls();
        shipmentServiceMock.Verify(x => x.CreateShipmentAsync(It.IsAny<CreateShipmentParameters>(), It.IsAny<CancellationToken>()), Times.Never);
        shipmentServiceMock.Verify(x => x.UpdateShipmentAsync(It.IsAny<UpdateShipmentParameters>(), It.IsAny<CancellationToken>()), Times.Never);
        shipmentServiceMock.Verify(x => x.UpdateShipmentStatusAsync(It.IsAny<UpdateShipmentStatusParameters>(), It.IsAny<CancellationToken>()), Times.Never);
        shipmentServiceMock.Verify(x => x.DeleteShipmentAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        paymentServiceMock.Verify(x => x.BatchMarkAsPaidAsync(It.IsAny<BatchMarkAsPaidParameters>(), It.IsAny<CancellationToken>()), Times.Never);
        documentRendererMock.Verify(x => x.RenderInvoicePdfAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        documentRendererMock.Verify(x => x.RenderPackingSlipPdfAsync(It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        documentRendererMock.Verify(x => x.RenderBatchPrintAsync(It.IsAny<RenderOrderDocumentParameters>(), It.IsAny<CancellationToken>()), Times.Never);
        exportRendererMock.Verify(x => x.RenderExportAsync(It.IsAny<RenderOrderExportParameters>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SEC02_PaymentsApiController_StoreAScopedStaff_Gets404OnStoreBEndpoints()
    {
        // Arrange
        var storeAId = Guid.NewGuid();
        var storeBId = Guid.NewGuid();
        var storeBInvoiceId = Guid.NewGuid();
        var storeBPaymentId = Guid.NewGuid();

        var storeContext = new StoreContext();
        storeContext.SetStore(storeAId, "store-a", isDefaultStore: false, isMultiStoreActive: true, isAllStoresScope: false);

        var invoiceServiceMock = new Mock<IInvoiceService>();
        invoiceServiceMock
            .Setup(x => x.GetInvoiceAsync(storeBInvoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Invoice { Id = storeBInvoiceId, StoreId = storeBId });

        var paymentServiceMock = new Mock<IPaymentService>();
        paymentServiceMock
            .Setup(x => x.GetPaymentAsync(storeBPaymentId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Payment
            {
                Id = storeBPaymentId,
                InvoiceId = storeBInvoiceId,
                Amount = 100m,
                PaymentType = PaymentType.Payment,
                PaymentSuccess = true
            });

        var controller = new PaymentsApiController(
            paymentServiceMock.Object,
            invoiceServiceMock.Object,
            Mock.Of<ICurrencyService>(),
            Mock.Of<IPaymentProviderManager>(),
            storeContext: storeContext);

        // Act & Assert - Every by-ID payment and invoice-payment endpoint returns 404 for Store B
        (await controller.GetInvoicePayments(storeBInvoiceId, CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
        (await controller.GetPaymentStatus(storeBInvoiceId, CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
        (await controller.RecordManualPayment(storeBInvoiceId, new RecordManualPaymentDto { Amount = 50m, PaymentMethod = "cash" }, CancellationToken.None)).ShouldBeOfType<NotFoundObjectResult>();
        (await controller.GetPayment(storeBPaymentId, CancellationToken.None)).ShouldBeOfType<NotFoundResult>();
        (await controller.ProcessRefund(storeBPaymentId, new ProcessRefundDto { Amount = 25m, Reason = "Cross-store refund" }, CancellationToken.None)).ShouldBeOfType<NotFoundResult>();
        (await controller.PreviewRefund(storeBPaymentId, new PreviewRefundRequestDto { Amount = 25m }, CancellationToken.None)).ShouldBeOfType<NotFoundResult>();
        (await controller.CapturePayment(storeBPaymentId, new CapturePaymentDto { Amount = 50m }, CancellationToken.None)).ShouldBeOfType<NotFoundResult>();
        (await controller.VoidPayment(storeBPaymentId, new VoidPaymentDto { Reason = "Void" }, CancellationToken.None)).ShouldBeOfType<NotFoundResult>();

        // Verify zero payment operations ran against Store B
        paymentServiceMock.Verify(x => x.GetPaymentsForInvoiceAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        paymentServiceMock.Verify(x => x.RecordManualPaymentAsync(It.IsAny<RecordManualPaymentParameters>(), It.IsAny<CancellationToken>()), Times.Never);
        paymentServiceMock.Verify(x => x.ProcessRefundAsync(It.IsAny<ProcessRefundParameters>(), It.IsAny<CancellationToken>()), Times.Never);
        paymentServiceMock.Verify(x => x.RecordManualRefundAsync(It.IsAny<RecordManualRefundParameters>(), It.IsAny<CancellationToken>()), Times.Never);
        paymentServiceMock.Verify(x => x.PreviewRefundAsync(It.IsAny<PreviewRefundParameters>(), It.IsAny<CancellationToken>()), Times.Never);
        paymentServiceMock.Verify(x => x.CapturePaymentAsync(It.IsAny<CapturePaymentParameters>(), It.IsAny<CancellationToken>()), Times.Never);
        paymentServiceMock.Verify(x => x.VoidAuthorizationAsync(It.IsAny<VoidPaymentParameters>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SEC02_ActionsApiController_StoreAScopedStaff_Gets404OnStoreBInvoiceOrOrder()
    {
        // Arrange
        var storeAId = Guid.NewGuid();
        var storeBId = Guid.NewGuid();
        var storeBInvoiceId = Guid.NewGuid();
        var storeBOrderId = Guid.NewGuid();

        var storeContext = new StoreContext();
        storeContext.SetStore(storeAId, "store-a", isDefaultStore: false, isMultiStoreActive: true, isAllStoresScope: false);

        var storeBInvoice = new Invoice { Id = storeBInvoiceId, StoreId = storeBId };
        var storeBOrder = new Order { Id = storeBOrderId, InvoiceId = storeBInvoiceId, Invoice = storeBInvoice };

        var invoiceServiceMock = new Mock<IInvoiceService>();
        invoiceServiceMock
            .Setup(x => x.GetInvoiceAsync(storeBInvoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(storeBInvoice);
        invoiceServiceMock
            .Setup(x => x.GetOrderWithDetailsAsync(storeBOrderId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(storeBOrder);

        var serverActionMock = new Mock<IMerchelloAction>();
        serverActionMock.SetupGet(x => x.Metadata).Returns(new ActionMetadata
        {
            Key = "test.order-action",
            DisplayName = "Test Order Action",
            Category = ActionCategory.Order,
            Behavior = ActionBehavior.ServerSide
        });

        var downloadActionMock = new Mock<IMerchelloAction>();
        downloadActionMock.SetupGet(x => x.Metadata).Returns(new ActionMetadata
        {
            Key = "test.order-download",
            DisplayName = "Test Order Download",
            Category = ActionCategory.Order,
            Behavior = ActionBehavior.Download
        });

        var actionResolverMock = new Mock<IActionResolver>();
        actionResolverMock.Setup(x => x.GetAction("test.order-action")).Returns(serverActionMock.Object);
        actionResolverMock.Setup(x => x.GetAction("test.order-download")).Returns(downloadActionMock.Object);

        var permissionServiceMock = new Mock<Merchello.Authorization.Services.Interfaces.IMerchelloCurrentUserPermissionService>();
        permissionServiceMock.Setup(x => x.HasPermission(It.IsAny<string>())).Returns(true);

        var controller = new ActionsApiController(
            actionResolverMock.Object,
            currentUserPermissionService: permissionServiceMock.Object,
            invoiceService: invoiceServiceMock.Object,
            storeContext: storeContext);

        // Act
        var executeInvoiceResult = await controller.ExecuteAction(
            new ExecuteActionDto { ActionKey = "test.order-action", InvoiceId = storeBInvoiceId },
            CancellationToken.None);
        var executeOrderResult = await controller.ExecuteAction(
            new ExecuteActionDto { ActionKey = "test.order-action", OrderId = storeBOrderId },
            CancellationToken.None);
        var downloadInvoiceResult = await controller.DownloadAction(
            new ExecuteActionDto { ActionKey = "test.order-download", InvoiceId = storeBInvoiceId },
            CancellationToken.None);

        // Assert
        executeInvoiceResult.ShouldBeOfType<NotFoundObjectResult>();
        executeOrderResult.ShouldBeOfType<NotFoundObjectResult>();
        downloadInvoiceResult.ShouldBeOfType<NotFoundObjectResult>();
        serverActionMock.Verify(x => x.ExecuteAsync(It.IsAny<ActionContext>(), It.IsAny<CancellationToken>()), Times.Never);
        downloadActionMock.Verify(x => x.ExecuteAsync(It.IsAny<ActionContext>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SEC02_GetInvoicesByBillingEmailAsync_FiltersStrictlyToActiveStoreScope()
    {
        // Arrange - Two stores with invoices sharing the same billing email
        const string sharedEmail = "shared-customer@example.com";
        var storeAId = Guid.NewGuid();
        var storeBId = Guid.NewGuid();

        var dataBuilder = _fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer(sharedEmail, "Shared", "Customer");
        var invoiceA = dataBuilder.CreateInvoice(sharedEmail, total: 100m, customer: customer);
        invoiceA.StoreId = storeAId;
        var invoiceB = dataBuilder.CreateInvoice(sharedEmail, total: 200m, customer: customer);
        invoiceB.StoreId = storeBId;
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Act - Scope active store to Store A
        using (_storeContext.BeginScope(storeAId, "store-a", isDefaultStore: false))
        {
            var results = await _invoiceService.GetInvoicesByBillingEmailAsync(sharedEmail);

            // Assert - Must return ONLY Store A's invoice
            var only = results.ShouldHaveSingleItem();
            only.Id.ShouldBe(invoiceA.Id);
            only.StoreId.ShouldBe(storeAId);
        }
    }

    // =====================================================
    // FE-03: Reject Mismatched StoreKey on Settings Save
    // =====================================================

    [Fact]
    public async Task FE03_SaveStoreConfiguration_MismatchedStoreKey_RejectedByServiceAndController()
    {
        // Arrange - Seed Store A ("store-a") and Store B ("store-b")
        var storeA = new MerchelloStore
        {
            StoreKey = "store-a",
            DisplayName = "Store A",
            StoreName = "Store A Original",
            StoreCurrencyCode = "USD",
            IsDefault = false,
            IsActive = true
        };
        var storeB = new MerchelloStore
        {
            StoreKey = "store-b",
            DisplayName = "Store B",
            StoreName = "Store B Original",
            StoreCurrencyCode = "GBP",
            IsDefault = false,
            IsActive = true
        };
        _fixture.DbContext.MerchelloStores.AddRange(storeA, storeB);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var storeAPayload = new StoreConfigurationDto
        {
            StoreKey = "store-a",
            Store = new StoreConfigurationStorePanelDto
            {
                Name = "Store A Overwrite Attempt",
                StoreCurrencyCode = "USD"
            }
        };

        // Act 1 - Service rejects Store A payload while Store B is active
        var realStoreSettingsService = new MerchelloStoreSettingsService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<ICacheService>(),
            Mock.Of<IOptionsMonitor<MerchelloSettings>>(m => m.CurrentValue == new MerchelloSettings()),
            Mock.Of<IOptionsMonitor<CheckoutSettings>>(m => m.CurrentValue == new CheckoutSettings()),
            Mock.Of<IOptionsMonitor<AbandonedCheckoutSettings>>(m => m.CurrentValue == new AbandonedCheckoutSettings()),
            Mock.Of<IOptionsMonitor<InvoiceReminderSettings>>(m => m.CurrentValue == new InvoiceReminderSettings()),
            Mock.Of<IOptionsMonitor<EmailSettings>>(m => m.CurrentValue == new EmailSettings()),
            _fixture.MockHttpContext,
            Mock.Of<IMediaUrlResolver>(),
            NullLogger<MerchelloStoreSettingsService>.Instance,
            storeContext: _storeContext);

        using (_storeContext.BeginScope(storeB.Id, "store-b", isDefaultStore: false))
        {
            var serviceResult = await realStoreSettingsService.SaveStoreConfigurationAsync(storeAPayload);
            serviceResult.Success.ShouldBeFalse();
            serviceResult.Messages.ShouldContain(m =>
                m.Message != null && m.Message.Contains("Store configuration conflict", StringComparison.OrdinalIgnoreCase));

            // Act 2 - Controller returns 409 Conflict for mismatched StoreKey without invoking service
            var storeSettingsServiceMock = new Mock<IMerchelloStoreSettingsService>();
            var controller = new SettingsApiController(
                Options.Create(new MerchelloSettings()),
                new ConfigurationBuilder().Build(),
                Mock.Of<ILocalityCatalog>(),
                null!,
                storeSettingsServiceMock.Object,
                NullLogger<SettingsApiController>.Instance,
                storeContext: _storeContext);

            var controllerResult = await controller.SaveStoreConfiguration(storeAPayload, CancellationToken.None);
            controllerResult.ShouldBeOfType<ConflictObjectResult>();
            storeSettingsServiceMock.Verify(
                x => x.SaveStoreConfigurationAsync(It.IsAny<StoreConfigurationDto>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        // Assert - Store B was NOT overwritten in the database
        _fixture.DbContext.ChangeTracker.Clear();
        var persistedStoreB = await _fixture.DbContext.MerchelloStores
            .AsNoTracking()
            .SingleAsync(s => s.Id == storeB.Id);
        persistedStoreB.StoreName.ShouldBe("Store B Original");
        persistedStoreB.StoreCurrencyCode.ShouldBe("GBP");
    }

    // =====================================================
    // Helpers
    // =====================================================

    private async Task<Basket> CreatePersistedBasketWithLineItemAsync(ICheckoutService checkoutService)
    {
        var basket = checkoutService.CreateBasket("GBP", "£");
        basket.LineItems.Add(new LineItem
        {
            Id = Guid.NewGuid(),
            Name = "Audit Widget",
            Sku = "AUDIT-WDG-1",
            Quantity = 1,
            Amount = 49.99m,
            LineItemType = LineItemType.Product
        });

        _fixture.DbContext.Baskets.Add(basket);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return basket;
    }

    private static AddressDto BuildAddressDto(string email) => new()
    {
        Name = "Test Buyer",
        AddressOne = "123 High Street",
        TownCity = "London",
        PostalCode = "SW1A 1AA",
        Country = "United Kingdom",
        CountryCode = "GB",
        CountyState = "London",
        RegionCode = "LDN",
        Email = email,
        Phone = "02079460000"
    };
}
