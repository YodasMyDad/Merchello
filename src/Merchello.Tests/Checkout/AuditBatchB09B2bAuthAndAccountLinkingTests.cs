using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Factories;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.DigitalProducts.Models;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Web.Common.Security;
using Xunit;

namespace Merchello.Tests.Checkout;

[Collection("Integration Tests")]
public class AuditBatchB09B2bAuthAndAccountLinkingTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICheckoutService _checkoutService;
    private readonly ICheckoutSessionService _checkoutSessionService;
    private readonly IInvoiceService _invoiceService;
    private readonly ICustomerService _customerService;
    private readonly ICustomerAccountService _customerAccountService;

    public AuditBatchB09B2bAuthAndAccountLinkingTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _checkoutService = fixture.GetService<ICheckoutService>();
        _checkoutSessionService = fixture.GetService<ICheckoutSessionService>();
        _invoiceService = fixture.GetService<IInvoiceService>();
        _customerService = fixture.GetService<ICustomerService>();
        _customerAccountService = fixture.GetService<ICustomerAccountService>();
    }

    [Fact]
    public async Task XB03_AnonymousGuestCheckoutWithB2bEmail_DoesNotReceiveAccountTermsDueDate_AndPurchaseOrderIsBlocked()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var memberKey = Guid.NewGuid();
        var b2bCustomer = dataBuilder.CreateCustomer("ap@acme-corp.example", "Acme", "Corp");
        b2bCustomer.MemberKey = memberKey;
        b2bCustomer.HasAccountTerms = true;
        b2bCustomer.PaymentTermsDays = 60;
        b2bCustomer.CreditLimit = 100m;

        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var productRoot = dataBuilder.CreateProductRoot("Industrial Valve");
        var product = dataBuilder.CreateProduct("Valve 1", productRoot, price: 80m);
        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10);
        await dataBuilder.SaveChangesAsync();

        // 1. Anonymous guest basket using B2B customer's email -> CreateOrderFromBasketAsync MUST NOT stamp DueDate
        var anonBasket = _checkoutService.CreateBasket("USD", "$");
        var lineItem = _checkoutService.CreateLineItem(product, 1);
        await _checkoutService.AddToBasketAsync(anonBasket, lineItem, "US");
        anonBasket.BillingAddress = new Address
        {
            Name = "Attacker",
            Email = b2bCustomer.Email,
            AddressOne = "1 Fraud Way",
            TownCity = "Austin",
            PostalCode = "78701",
            Country = "United States",
            CountryCode = "US"
        };
        anonBasket.ShippingAddress = new Address
        {
            Name = "Attacker",
            Email = b2bCustomer.Email,
            AddressOne = "1 Fraud Way",
            TownCity = "Austin",
            PostalCode = "78701",
            Country = "United States",
            CountryCode = "US"
        };
        await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = anonBasket });

        var session = await _checkoutSessionService.GetSessionAsync(anonBasket.Id);
        session.BillingAddress = anonBasket.BillingAddress;
        session.ShippingAddress = anonBasket.ShippingAddress;
        session.SelectedShippingOptions = new Dictionary<Guid, string>
        {
            [warehouse.Id] = $"so:{shippingOption.Id}"
        };

        var guestInvoiceResult = await _invoiceService.CreateOrderFromBasketAsync(anonBasket, session);
        guestInvoiceResult.Success.ShouldBeTrue();
        guestInvoiceResult.ResultObject!.DueDate.ShouldBeNull();

        // 1b. Authenticated B2B member-linked basket DOES receive account-terms DueDate
        var authBasket = _checkoutService.CreateBasket("USD", "$", b2bCustomer.Id);
        var authLineItem = _checkoutService.CreateLineItem(product, 1);
        await _checkoutService.AddToBasketAsync(authBasket, authLineItem, "US");
        authBasket.BillingAddress = new Address
        {
            Name = "Acme AP",
            Email = b2bCustomer.Email,
            AddressOne = "100 Main St",
            TownCity = "Austin",
            PostalCode = "78701",
            Country = "United States",
            CountryCode = "US"
        };
        authBasket.ShippingAddress = new Address
        {
            Name = "Acme Warehouse",
            Email = b2bCustomer.Email,
            AddressOne = "100 Main St",
            TownCity = "Austin",
            PostalCode = "78701",
            Country = "United States",
            CountryCode = "US"
        };
        await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = authBasket });

        var authSession = await _checkoutSessionService.GetSessionAsync(authBasket.Id);
        authSession.BillingAddress = authBasket.BillingAddress;
        authSession.ShippingAddress = authBasket.ShippingAddress;
        authSession.SelectedShippingOptions = new Dictionary<Guid, string>
        {
            [warehouse.Id] = $"so:{shippingOption.Id}"
        };

        var authInvoiceResult = await _invoiceService.CreateOrderFromBasketAsync(authBasket, authSession);
        authInvoiceResult.Success.ShouldBeTrue();
        authInvoiceResult.ResultObject!.DueDate.ShouldNotBeNull();

        // 2. Anonymous ProcessDirectPaymentAsync with purchaseorder for B2B email MUST return 403 Forbidden
        var manualProviderMock = new Mock<IPaymentProvider>();
        manualProviderMock.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = Constants.PaymentProviders.Aliases.Manual,
            DisplayName = "Manual"
        });
        manualProviderMock.Setup(p => p.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition
            {
                Alias = Constants.PaymentProviders.Aliases.PurchaseOrder,
                DisplayName = "Purchase Order",
                IntegrationType = PaymentIntegrationType.DirectForm,
                ShowInCheckoutByDefault = true
            }
        ]);

        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock.Setup(m => m.GetProviderAsync(Constants.PaymentProviders.Aliases.Manual, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(manualProviderMock.Object, new PaymentProviderSetting
            {
                ProviderAlias = Constants.PaymentProviders.Aliases.Manual,
                IsEnabled = true
            }));

        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock.Setup(m => m.GetCurrentMemberAsync()).ReturnsAsync((MemberIdentityUser?)null);

        var checkoutServiceMock = new Mock<ICheckoutService>();
        checkoutServiceMock.Setup(c => c.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(anonBasket);
        checkoutServiceMock.Setup(c => c.BasketHasDigitalProductsAsync(It.IsAny<BasketHasDigitalProductsParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var sessionServiceMock = new Mock<ICheckoutSessionService>();
        sessionServiceMock.Setup(s => s.GetSessionAsync(anonBasket.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(session);

        var statementServiceMock = new Mock<IStatementService>();
        statementServiceMock.Setup(s => s.GetOutstandingBalanceDuringCheckoutAsync(
                b2bCustomer.Id, It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OutstandingBalanceDto
            {
                TotalOutstanding = 60m,
                TotalOverdue = 0m,
                InvoiceCount = 1,
                OverdueCount = 0,
                CurrencyCode = "USD",
                CreditLimit = 100m
            });

        var guardService = new CheckoutPaymentGuardService(
            _fixture.GetService<IPaymentService>(),
            _checkoutService,
            _checkoutSessionService,
            _customerService,
            Mock.Of<IPostPurchaseUpsellService>(),
            Mock.Of<IMediaService>(),
            new MediaUrlGeneratorCollection(() => []),
            memberManagerMock.Object,
            _fixture.GetService<IHttpContextAccessor>(),
            NullLogger<CheckoutPaymentGuardService>.Instance,
            new EphemeralDataProtectionProvider(),
            _fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings()));

        var orchestration = new CheckoutPaymentsOrchestrationService(
            providerManagerMock.Object,
            _fixture.GetService<IPaymentService>(),
            _fixture.GetService<ISavedPaymentMethodService>(),
            _invoiceService,
            checkoutServiceMock.Object,
            sessionServiceMock.Object,
            _customerService,
            _fixture.GetService<IStorefrontContextService>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            memberManagerMock.Object,
            _fixture.GetService<IHttpContextAccessor>(),
            guardService,
            Mock.Of<ICheckoutExpressPaymentService>(),
            Mock.Of<ICheckoutSavedPaymentService>(),
            NullLogger<CheckoutPaymentsOrchestrationService>.Instance,
            statementService: statementServiceMock.Object);

        var anonPoResult = await orchestration.ProcessDirectPaymentAsync(new ProcessDirectPaymentDto
        {
            ProviderAlias = Constants.PaymentProviders.Aliases.Manual,
            MethodAlias = Constants.PaymentProviders.Aliases.PurchaseOrder,
            FormData = new Dictionary<string, string> { ["purchaseOrderNumber"] = "PO-SPOOF-1" }
        });

        anonPoResult.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
        manualProviderMock.Verify(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()), Times.Never);

        // 3. Authenticated B2B member exceeding CreditLimit (60 outstanding + 80 basket > 100 limit) MUST be rejected with 400
        anonBasket.CustomerId = b2bCustomer.Id;
        anonBasket.Total = 80m;
        var memberIdentity = new MemberIdentityUser(1) { Key = memberKey, Email = b2bCustomer.Email, UserName = b2bCustomer.Email };
        memberManagerMock.Setup(m => m.GetCurrentMemberAsync()).ReturnsAsync(memberIdentity);

        var overLimitPoResult = await orchestration.ProcessDirectPaymentAsync(new ProcessDirectPaymentDto
        {
            ProviderAlias = Constants.PaymentProviders.Aliases.Manual,
            MethodAlias = Constants.PaymentProviders.Aliases.PurchaseOrder,
            FormData = new Dictionary<string, string> { ["purchaseOrderNumber"] = "PO-OVER-LIMIT" }
        });

        overLimitPoResult.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);
        var overLimitDto = overLimitPoResult.Payload.ShouldBeOfType<ProcessPaymentResultDto>();
        overLimitDto.ErrorMessage!.ShouldContain("credit limit", Case.Insensitive);
    }

    [Fact]
    public async Task S10_08_HasCustomerHistoryAsync_ProtectsPreProvisionedB2bVipTaggedAndDiscountTargetedCustomers()
    {
        var dataBuilder = _fixture.CreateDataBuilder();

        var freshGuest = dataBuilder.CreateCustomer("brand-new@example.com", "New", "Guest");

        var b2bTermsCustomer = dataBuilder.CreateCustomer("b2b-terms@example.com", "B2B", "Buyer");
        b2bTermsCustomer.HasAccountTerms = true;
        b2bTermsCustomer.PaymentTermsDays = 30;
        b2bTermsCustomer.CreditLimit = 25000m;

        var taggedVipCustomer = dataBuilder.CreateCustomer("vip-tag@example.com", "VIP", "Buyer");
        taggedVipCustomer.SetTags(["Wholesale", "VIP"]);

        var segmentCustomer = dataBuilder.CreateCustomer("segment-member@example.com", "Seg", "Buyer");
        var segment = new CustomerSegment
        {
            Id = Guid.NewGuid(),
            Name = "VIP Manual",
            SegmentType = CustomerSegmentType.Manual
        };
        _fixture.DbContext.CustomerSegments.Add(segment);
        _fixture.DbContext.CustomerSegmentMembers.Add(new CustomerSegmentMember
        {
            Id = Guid.NewGuid(),
            SegmentId = segment.Id,
            CustomerId = segmentCustomer.Id,
            DateAdded = DateTime.UtcNow
        });

        var downloadCustomer = dataBuilder.CreateCustomer("download-owner@example.com", "Down", "Loader");
        var dlInvoice = dataBuilder.CreateInvoice("other@example.com", total: 10m);
        _fixture.DbContext.DownloadLinks.Add(new DownloadLink
        {
            Id = Guid.NewGuid(),
            InvoiceId = dlInvoice.Id,
            LineItemId = Guid.NewGuid(),
            CustomerId = downloadCustomer.Id,
            MediaId = "media-1",
            FileName = "ebook.pdf",
            DownloadUrl = "/downloads/token",
            DateCreated = DateTime.UtcNow
        });

        var discountTargetedCustomer = dataBuilder.CreateCustomer("targeted-discount@example.com", "Special", "Deal");
        await dataBuilder.SaveChangesAsync();

        var discountService = _fixture.GetService<IDiscountService>();
        var discountResult = await discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "VIP Personal 40% Off",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.Percentage,
            Value = 40m,
            EligibilityRules =
            [
                new CreateDiscountEligibilityRuleParameters
                {
                    EligibilityType = DiscountEligibilityType.SpecificCustomers,
                    EligibilityIds = [discountTargetedCustomer.Id]
                }
            ]
        });
        discountResult.Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        (await _customerService.HasCustomerHistoryAsync(freshGuest.Id)).ShouldBeFalse();
        (await _customerService.HasCustomerHistoryAsync(b2bTermsCustomer.Id)).ShouldBeTrue();
        (await _customerService.HasCustomerHistoryAsync(taggedVipCustomer.Id)).ShouldBeTrue();
        (await _customerService.HasCustomerHistoryAsync(segmentCustomer.Id)).ShouldBeTrue();
        (await _customerService.HasCustomerHistoryAsync(downloadCustomer.Id)).ShouldBeTrue();
        (await _customerService.HasCustomerHistoryAsync(discountTargetedCustomer.Id)).ShouldBeTrue();
    }

    [Fact]
    public async Task S10_10_ReorderAsync_BlocksMandatorySelectAddons_AndDoesNotMisreportRejectedAdds()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer("reorder@example.com", "Re", "Order");
        var warehouse = dataBuilder.CreateWarehouse("WH");

        var rootWithMandatorySelect = dataBuilder.CreateProductRoot("Custom Equipment");
        rootWithMandatorySelect.ProductOptions =
        [
            new ProductOption
            {
                Id = Guid.NewGuid(),
                Name = "Mandatory Installation Tier",
                Alias = "install-tier",
                IsVariant = false,
                InputType = OptionInputType.Select,
                IsRequired = true,
                ProductOptionValues =
                [
                    new ProductOptionValue { Id = Guid.NewGuid(), Name = "Standard Install", PriceAdjustment = 50m }
                ]
            }
        ];
        var productWithAddon = dataBuilder.CreateProduct("Equip Base", rootWithMandatorySelect, price: 200m);
        dataBuilder.AddWarehouseToProductRoot(rootWithMandatorySelect, warehouse);
        dataBuilder.CreateProductWarehouse(productWithAddon, warehouse, stock: 10);

        var invoice = dataBuilder.CreateInvoice(customer.Email, total: 250m, customer: customer);
        var order = dataBuilder.CreateOrder(invoice, warehouse, dataBuilder.CreateShippingOption("Ship", warehouse, 0m));
        dataBuilder.CreateLineItem(order, productWithAddon, quantity: 1, amount: 200m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var reorderResult = await _customerAccountService.ReorderAsync(customer.Id, invoice.Id);
        reorderResult.Success.ShouldBeFalse();
        reorderResult.AddedItemCount.ShouldBe(0);
        reorderResult.UnavailableItems.Count.ShouldBe(1);
    }

    [Fact]
    public async Task S04_08_ResetPasswordAsync_ValidatesPasswordBeforeMemberLookup_PreventingAccountEnumeration()
    {
        var existingMember = new MemberIdentityUser(1)
        {
            Key = Guid.NewGuid(),
            Email = "exists@example.com",
            UserName = "exists@example.com"
        };

        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock.Setup(m => m.FindByEmailAsync("exists@example.com")).ReturnsAsync(existingMember);
        memberManagerMock.Setup(m => m.FindByEmailAsync("missing@example.com")).ReturnsAsync((MemberIdentityUser?)null);
        memberManagerMock.Setup(m => m.ValidatePasswordAsync("x"))
            .ReturnsAsync(IdentityResult.Failed(new IdentityError { Code = "PasswordTooShort", Description = "Password must be at least 10 characters." }));

        var memberService = new CheckoutMemberService(
            memberManagerMock.Object,
            Mock.Of<IMemberSignInManager>(),
            Mock.Of<IMemberGroupService>(),
            _customerService,
            new CustomerFactory(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            Options.Create(new MerchelloSettings()),
            Options.Create(new IdentityOptions()),
            _fixture.GetService<IHttpContextAccessor>(),
            NullLogger<CheckoutMemberService>.Instance);

        var existingResult = await memberService.ResetPasswordAsync(new ResetPasswordParameters
        {
            Email = "exists@example.com",
            Token = "bad-token",
            NewPassword = "x"
        });

        var missingResult = await memberService.ResetPasswordAsync(new ResetPasswordParameters
        {
            Email = "missing@example.com",
            Token = "bad-token",
            NewPassword = "x"
        });

        existingResult.Success.ShouldBeFalse();
        missingResult.Success.ShouldBeFalse();
        existingResult.ErrorMessage.ShouldBe(missingResult.ErrorMessage);
        existingResult.ValidationErrors.ShouldBe(missingResult.ValidationErrors);
        memberManagerMock.Verify(m => m.FindByEmailAsync(It.IsAny<string>()), Times.Never);
    }
}
