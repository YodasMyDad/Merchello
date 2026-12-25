using System.Net;
using System.Text;
using Merchello.Controllers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Factories;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Merchello.Widgets.Models;
using Merchello.Widgets.ViewComponents;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Web.Common.Security;
using Xunit;

namespace Merchello.Tests.MilestoneP2;

[Collection("Integration Tests")]
public class CustomerAccountPortalTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public CustomerAccountPortalTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task CustomerAddressService_CrudAndDefaultClearingAndIdorProtectionWork()
    {
        var addressService = _fixture.GetService<ICustomerAddressService>();
        var dataBuilder = _fixture.CreateDataBuilder();
        var alice = dataBuilder.CreateCustomer("alice@example.com");
        var bob = dataBuilder.CreateCustomer("bob@example.com");
        await dataBuilder.SaveChangesAsync();

        var create1 = await addressService.CreateAsync(alice.Id, new CreateCustomerAddressDto
        {
            Label = "Home",
            AddressType = AddressType.Both,
            IsDefault = true,
            Name = "Alice Smith",
            AddressOne = "1 Main St",
            TownCity = "Austin",
            PostalCode = "78701",
            CountryCode = "US"
        });
        create1.Success.ShouldBeTrue();
        var addr1 = create1.ResultObject!;
        addr1.IsDefault.ShouldBeTrue();
        addr1.AddressTypeLabel.ShouldBe(nameof(AddressType.Both));
        addr1.DateUpdated.ShouldNotBe(default);

        // Creating a second default Shipping address clears the overlapping default on addr1
        var create2 = await addressService.CreateAsync(alice.Id, new CreateCustomerAddressDto
        {
            Label = "Work",
            AddressType = AddressType.Shipping,
            IsDefault = true,
            Name = "Alice Smith",
            AddressOne = "2 Office Way",
            TownCity = "Austin",
            PostalCode = "78702",
            CountryCode = "US"
        });
        create2.Success.ShouldBeTrue();
        var addr2 = create2.ResultObject!;

        var allAlice = await addressService.GetByCustomerIdAsync(alice.Id);
        allAlice.Count.ShouldBe(2);
        allAlice.Single(a => a.Id == addr1.Id).IsDefault.ShouldBeFalse();
        allAlice.Single(a => a.Id == addr2.Id).IsDefault.ShouldBeTrue();

        // IDOR check: Bob cannot read, update, set default, or delete Alice's address
        (await addressService.GetByIdAsync(bob.Id, addr1.Id)).ShouldBeNull();
        (await addressService.UpdateAsync(bob.Id, addr1.Id, new UpdateCustomerAddressDto { AddressOne = "Hacked" })).Success.ShouldBeFalse();
        (await addressService.SetDefaultAsync(bob.Id, addr1.Id)).Success.ShouldBeFalse();
        (await addressService.DeleteAsync(bob.Id, addr1.Id)).ShouldBeFalse();

        // Alice updates & deletes her own address cleanly
        var updateRes = await addressService.UpdateAsync(alice.Id, addr1.Id, new UpdateCustomerAddressDto
        {
            Label = "Home Updated",
            AddressOne = "99 Elm St",
            TownCity = "Austin",
            PostalCode = "78701",
            CountryCode = "US",
            AddressType = AddressType.Both,
            IsDefault = true
        });
        updateRes.Success.ShouldBeTrue();
        updateRes.ResultObject!.Label.ShouldBe("Home Updated");

        var deleteRes = await addressService.DeleteAsync(alice.Id, addr2.Id);
        deleteRes.ShouldBeTrue();
        (await addressService.GetByCustomerIdAsync(alice.Id)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task CustomerAccountService_ProfileOrderHistoryIdorAndGiftCardsWork()
    {
        var accountService = _fixture.GetService<ICustomerAccountService>();
        var giftCardService = _fixture.GetService<IGiftCardService>();
        var dataBuilder = _fixture.CreateDataBuilder();

        var warehouse = dataBuilder.CreateWarehouse();
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var alice = dataBuilder.CreateCustomer("portal-alice@example.com");
        var bob = dataBuilder.CreateCustomer("portal-bob@example.com");
        var aliceInvoice = dataBuilder.CreateInvoice(alice.Email, total: 120m, customer: alice);
        dataBuilder.CreateOrder(aliceInvoice, warehouse, shippingOption);
        var bobInvoice = dataBuilder.CreateInvoice(bob.Email, total: 55m, customer: bob);
        dataBuilder.CreateOrder(bobInvoice, warehouse, shippingOption);
        await dataBuilder.SaveChangesAsync();

        await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 40m,
            CurrencyCode = "USD",
            ActivateImmediately = true,
            IssuedToCustomerId = alice.Id,
            RecipientEmail = alice.Email
        });

        // Profile update
        var updatedProfile = await accountService.UpdateProfileAsync(alice.Id, new UpdateCustomerProfileDto
        {
            FirstName = "Alice",
            LastName = "Wonder",
            AcceptsMarketing = true
        });
        updatedProfile.Success.ShouldBeTrue();
        updatedProfile.ResultObject!.FirstName.ShouldBe("Alice");
        updatedProfile.ResultObject.AcceptsMarketing.ShouldBeTrue();

        // Order history strictly scoped to Alice
        var history = await accountService.GetOrderHistoryAsync(alice.Id, page: 1, pageSize: 10);
        history.TotalOrders.ShouldBe(1);
        history.Orders.Single().Id.ShouldBe(aliceInvoice.Id);

        // Alice can inspect her own order, NOT Bob's (IDOR protection)
        (await accountService.GetOrderDetailAsync(alice.Id, aliceInvoice.Id)).ShouldNotBeNull();
        (await accountService.GetOrderDetailAsync(alice.Id, bobInvoice.Id)).ShouldBeNull();

        // Gift cards scoped to Alice with masked code
        var cards = await accountService.GetGiftCardsAsync(alice.Id, alice.Email);
        cards.Count.ShouldBe(1);
        cards[0].MaskedCode.ShouldContain("****");
        cards[0].CurrentBalance.ShouldBe(40m);
    }

    [Fact]
    public async Task CustomerAddressService_FullFieldsRoundTrip_AndLegacyNullFieldsRemainCompatible()
    {
        var addressService = _fixture.GetService<ICustomerAddressService>();
        var dataBuilder = _fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer("address-full@example.com");
        await dataBuilder.SaveChangesAsync();

        // Create with full optional fields (Company, AddressTwo, CountyState, RegionCode, Phone)
        var created = await addressService.CreateAsync(customer.Id, new CreateCustomerAddressDto
        {
            Label = "HQ",
            AddressType = AddressType.Both,
            IsDefault = true,
            Name = "Jane Doe",
            Company = "Acme Corp",
            AddressOne = "100 Congress Ave",
            AddressTwo = "Suite 400",
            TownCity = "Austin",
            CountyState = "Texas",
            RegionCode = "tx",
            PostalCode = "78701",
            Country = "United States",
            CountryCode = "us",
            Phone = "+1 512 555 0199"
        });
        created.Success.ShouldBeTrue();
        var dto = created.ResultObject!;
        dto.Company.ShouldBe("Acme Corp");
        dto.AddressTwo.ShouldBe("Suite 400");
        dto.CountyState.ShouldBe("Texas");
        dto.RegionCode.ShouldBe("TX");
        dto.CountryCode.ShouldBe("US");
        dto.Phone.ShouldBe("+1 512 555 0199");

        // Legacy address with null optional fields still loads and updates cleanly
        var legacy = await addressService.CreateAsync(customer.Id, new CreateCustomerAddressDto
        {
            Name = "Legacy Buyer",
            AddressOne = "1 Old Rd",
            TownCity = "London",
            PostalCode = "EC1A 1BB",
            Country = "United Kingdom",
            CountryCode = "GB"
        });
        legacy.Success.ShouldBeTrue();
        legacy.ResultObject!.Company.ShouldBeNull();
        legacy.ResultObject.AddressTwo.ShouldBeNull();
        legacy.ResultObject.RegionCode.ShouldBeNull();
        legacy.ResultObject.Phone.ShouldBeNull();

        // Updating clears optional fields when empty strings are sent, while preserving AddressType when omitted
        var cleared = await addressService.UpdateAsync(customer.Id, dto.Id, new UpdateCustomerAddressDto
        {
            Company = "",
            AddressTwo = "",
            CountyState = "",
            RegionCode = "",
            Phone = ""
        });
        cleared.Success.ShouldBeTrue();
        cleared.ResultObject!.AddressType.ShouldBe(AddressType.Both);
        cleared.ResultObject.Company.ShouldBe("");
        cleared.ResultObject.AddressTwo.ShouldBe("");
        cleared.ResultObject.RegionCode.ShouldBe("");
        cleared.ResultObject.Phone.ShouldBe("");
    }

    [Fact]
    public async Task CustomerAccountService_GetOrderHistoryAsync_PaginatesDeterministically()
    {
        var accountService = _fixture.GetService<ICustomerAccountService>();
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse();
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var customer = dataBuilder.CreateCustomer("paged-orders@example.com");

        for (var i = 0; i < 5; i++)
        {
            var inv = dataBuilder.CreateInvoice(customer.Email, total: 10m + i, customer: customer);
            inv.DateCreated = new DateTime(2026, 1, 1 + i, 12, 0, 0, DateTimeKind.Utc);
            dataBuilder.CreateOrder(inv, warehouse, shippingOption);
        }
        await dataBuilder.SaveChangesAsync();

        var page1 = await accountService.GetOrderHistoryAsync(customer.Id, page: 1, pageSize: 2);
        var page2 = await accountService.GetOrderHistoryAsync(customer.Id, page: 2, pageSize: 2);
        var page3 = await accountService.GetOrderHistoryAsync(customer.Id, page: 3, pageSize: 2);

        page1.TotalOrders.ShouldBe(5);
        page1.Page.ShouldBe(1);
        page1.PageSize.ShouldBe(2);
        page1.Orders.Count.ShouldBe(2);

        page2.TotalOrders.ShouldBe(5);
        page2.Orders.Count.ShouldBe(2);

        page3.TotalOrders.ShouldBe(5);
        page3.Orders.Count.ShouldBe(1);

        var allIds = page1.Orders.Concat(page2.Orders).Concat(page3.Orders).Select(o => o.Id).ToList();
        allIds.Distinct().Count().ShouldBe(5);
    }

    [Fact]
    public async Task DownloadInvoicePdf_EnforcesOwnerIdor_AnonymizedGuard_StoreScope_LegacyNullStore_AndRateLimit()
    {
        var accountService = _fixture.GetService<ICustomerAccountService>();
        var customerService = _fixture.GetService<ICustomerService>();
        var addressService = _fixture.GetService<ICustomerAddressService>();
        var documentRenderer = _fixture.GetService<IOrderDocumentRenderer>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var dataBuilder = _fixture.CreateDataBuilder();

        var warehouse = dataBuilder.CreateWarehouse();
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var aliceMemberKey = Guid.NewGuid();
        var bobMemberKey = Guid.NewGuid();
        var anonMemberKey = Guid.NewGuid();

        var alice = dataBuilder.CreateCustomer("pdf-alice@example.com");
        alice.MemberKey = aliceMemberKey;
        var bob = dataBuilder.CreateCustomer("pdf-bob@example.com");
        bob.MemberKey = bobMemberKey;
        var anonymized = dataBuilder.CreateCustomer("pdf-anon@example.com");
        anonymized.MemberKey = anonMemberKey;
        anonymized.IsAnonymized = true;

        // Legacy invoice with StoreId = null (upgrade compatibility)
        var aliceLegacyInvoice = dataBuilder.CreateInvoice(alice.Email, total: 95m, customer: alice);
        aliceLegacyInvoice.StoreId = null;
        dataBuilder.CreateOrder(aliceLegacyInvoice, warehouse, shippingOption);

        // Invoice owned by Alice on Store B (must be inaccessible when Store A is active)
        var otherStoreId = Guid.NewGuid();
        var aliceOtherStoreInvoice = dataBuilder.CreateInvoice(alice.Email, total: 140m, customer: alice);
        aliceOtherStoreInvoice.StoreId = otherStoreId;
        dataBuilder.CreateOrder(aliceOtherStoreInvoice, warehouse, shippingOption);

        var bobInvoice = dataBuilder.CreateInvoice(bob.Email, total: 40m, customer: bob);
        dataBuilder.CreateOrder(bobInvoice, warehouse, shippingOption);
        await dataBuilder.SaveChangesAsync();

        CustomerAccountApiController CreateController(Guid? memberKey, AtomicRateLimiter? limiter = null)
        {
            var memberManager = new Mock<IMemberManager>();
            memberManager
                .Setup(m => m.GetCurrentMemberAsync())
                .ReturnsAsync(memberKey.HasValue
                    ? new MemberIdentityUser(1) { Key = memberKey.Value, Email = "member@example.com", UserName = "member@example.com" }
                    : null);

            var controller = new CustomerAccountApiController(
                memberManager.Object,
                customerService,
                accountService,
                addressService,
                storeContext: storeContext,
                rateLimiter: limiter,
                orderDocumentRenderer: documentRenderer);

            var httpContext = new DefaultHttpContext();
            httpContext.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.77");
            controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
            return controller;
        }

        // 1. Unauthenticated -> 401
        var unauthRes = await CreateController(null).DownloadInvoicePdf(aliceLegacyInvoice.Id);
        unauthRes.ShouldBeOfType<UnauthorizedObjectResult>();

        // 2. Signed-in member whose customer was erased -> 404 like a member without a customer, never the order
        var anonRes = await CreateController(anonMemberKey).DownloadInvoicePdf(aliceLegacyInvoice.Id);
        anonRes.ShouldBeOfType<NotFoundObjectResult>().Value!.ToString()!.ShouldContain("no_customer");

        // 3. Cross-customer IDOR (Bob requesting Alice's invoice) -> 404
        var idorRes = await CreateController(bobMemberKey).DownloadInvoicePdf(aliceLegacyInvoice.Id);
        idorRes.ShouldBeOfType<NotFoundResult>();

        // 4. Alice downloads her own legacy null-StoreId invoice -> 200 application/pdf with real PDF bytes + private no-store header
        var aliceController = CreateController(aliceMemberKey);
        var okRes = await aliceController.DownloadInvoicePdf(aliceLegacyInvoice.Id);
        var fileRes = okRes.ShouldBeOfType<FileContentResult>();
        fileRes.ContentType.ShouldBe("application/pdf");
        fileRes.FileDownloadName.ShouldEndWith(".pdf");
        Encoding.ASCII.GetString(fileRes.FileContents, 0, 5).ShouldBe("%PDF-");
        aliceController.Response.Headers["Cache-Control"].ToString().ShouldBe("private, no-store, no-cache, must-revalidate, max-age=0");
        aliceController.Response.Headers["Pragma"].ToString().ShouldBe("no-cache");
        aliceController.Response.Headers["Expires"].ToString().ShouldBe("0");
        aliceController.Response.Headers["X-Content-Type-Options"].ToString().ShouldBe("nosniff");

        // 5. Store scope isolation: while scoped to Store A, Alice cannot download her Store B invoice -> 404
        using (storeContext.BeginScope(Guid.NewGuid(), "store-a", isDefaultStore: false))
        {
            var crossStoreRes = await CreateController(aliceMemberKey).DownloadInvoicePdf(aliceOtherStoreInvoice.Id);
            crossStoreRes.ShouldBeOfType<NotFoundResult>();
        }

        // 6. Rate limiting: 21st PDF request within 1 minute -> 429
        using var limiter = new AtomicRateLimiter();
        var limitedController = CreateController(aliceMemberKey, limiter);
        for (var i = 0; i < 20; i++)
        {
            var r = await limitedController.DownloadInvoicePdf(aliceLegacyInvoice.Id);
            r.ShouldBeOfType<FileContentResult>();
        }
        var throttled = await limitedController.DownloadInvoicePdf(aliceLegacyInvoice.Id);
        throttled.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);
    }

    [Fact]
    public async Task AccountAuthEndpoints_SignOutAndChangePassword_WorkAndEnforceValidationAndRateLimit()
    {
        var memberKey = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock
            .Setup(m => m.GetCurrentMemberAsync())
            .ReturnsAsync(new MemberIdentityUser(1) { Key = memberKey, Email = "auth@example.com", UserName = "auth@example.com" });

        var customerServiceMock = new Mock<ICustomerService>();
        customerServiceMock
            .Setup(c => c.GetByMemberKeyAsync(memberKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Customer { Id = customerId, MemberKey = memberKey, Email = "auth@example.com", IsAnonymized = false });

        var checkoutMemberMock = new Mock<ICheckoutMemberService>();
        checkoutMemberMock
            .Setup(m => m.ChangePasswordAsync(It.IsAny<ChangePasswordParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChangePasswordResultDto { Success = true });

        using var limiter = new AtomicRateLimiter();
        var controller = new CustomerAccountApiController(
            memberManagerMock.Object,
            customerServiceMock.Object,
            Mock.Of<ICustomerAccountService>(),
            Mock.Of<ICustomerAddressService>(),
            rateLimiter: limiter,
            checkoutMemberService: checkoutMemberMock.Object);

        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.88");
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("shop.example.com");
        httpContext.Request.Headers.Origin = "https://shop.example.com";
        httpContext.Request.Headers["X-Requested-With"] = "fetch";
        httpContext.Items["merchello:Basket"] = new object();
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        // SignOut clears session & basket cache
        var signOutRes = await controller.SignOut();
        signOutRes.ShouldBeOfType<OkObjectResult>();
        checkoutMemberMock.Verify(m => m.SignOutAsync(It.IsAny<CancellationToken>()), Times.Once);
        httpContext.Items.ContainsKey("merchello:Basket").ShouldBeFalse();
        var deletedCookies = httpContext.Response.Headers.SetCookie.ToString();
        deletedCookies.ShouldContain("MerchBasketId=;");
        deletedCookies.ShouldContain("MerchOwnBasketId=;", customMessage: "a cart put aside for a quote must not stay with the next shopper");

        // ChangePassword rejects blank & mismatched inputs WITHOUT consuming rate-limit quota
        var blankRes = await controller.ChangePassword(new ChangePasswordRequestDto
        {
            CurrentPassword = "",
            NewPassword = "NewPassword1!",
            ConfirmPassword = "NewPassword1!"
        });
        blankRes.ShouldBeOfType<BadRequestObjectResult>();

        var mismatchRes = await controller.ChangePassword(new ChangePasswordRequestDto
        {
            CurrentPassword = "OldPassword1!",
            NewPassword = "NewPassword1!",
            ConfirmPassword = "DifferentPassword1!"
        });
        mismatchRes.ShouldBeOfType<BadRequestObjectResult>();
        checkoutMemberMock.Verify(
            m => m.ChangePasswordAsync(It.IsAny<ChangePasswordParameters>(), It.IsAny<CancellationToken>()),
            Times.Never);

        // ChangePassword succeeds for matching payload (1st rate-limited attempt)
        var okRes = await controller.ChangePassword(new ChangePasswordRequestDto
        {
            CurrentPassword = "OldPassword1!",
            NewPassword = "NewPassword1!",
            ConfirmPassword = "NewPassword1!"
        });
        okRes.ShouldBeOfType<OkObjectResult>();
        checkoutMemberMock.Verify(
            m => m.ChangePasswordAsync(
                It.Is<ChangePasswordParameters>(p =>
                    p.MemberKey == memberKey &&
                    p.CurrentPassword == "OldPassword1!" &&
                    p.NewPassword == "NewPassword1!"),
                It.IsAny<CancellationToken>()),
            Times.Once);

        // Remaining 4 valid attempts succeed (blank/mismatch did NOT consume quota), 6th valid attempt is 429 rate limited
        for (var i = 0; i < 4; i++)
        {
            var r = await controller.ChangePassword(new ChangePasswordRequestDto
            {
                CurrentPassword = "OldPassword1!",
                NewPassword = "NewPassword1!",
                ConfirmPassword = "NewPassword1!"
            });
            r.ShouldBeOfType<OkObjectResult>();
        }
        var throttled = await controller.ChangePassword(new ChangePasswordRequestDto
        {
            CurrentPassword = "OldPassword1!",
            NewPassword = "NewPassword1!",
            ConfirmPassword = "NewPassword1!"
        });
        throttled.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);
    }

    [Fact]
    public async Task CheckoutMemberService_ChangePasswordAsync_ValidatesComplexity_ChecksMemberOwnership_AndRefreshesSignIn()
    {
        var memberKey = Guid.NewGuid();
        var member = new MemberIdentityUser(1)
        {
            Key = memberKey,
            Email = "member@example.com",
            UserName = "member@example.com"
        };

        var memberManagerMock = new Mock<IMemberManager>();
        var signInManagerMock = new Mock<IMemberSignInManager>();
        var service = new CheckoutMemberService(
            memberManagerMock.Object,
            signInManagerMock.Object,
            Mock.Of<IMemberGroupService>(),
            Mock.Of<ICustomerService>(),
            new CustomerFactory(),
            Mock.Of<IMerchelloNotificationPublisher>(),
            Options.Create(new MerchelloSettings()),
            Options.Create(new IdentityOptions()),
            new HttpContextAccessor(),
            NullLogger<CheckoutMemberService>.Instance);

        // 1. Weak password fails validation before calling ChangePasswordAsync
        memberManagerMock
            .Setup(m => m.ValidatePasswordAsync("weak"))
            .ReturnsAsync(IdentityResult.Failed(new IdentityError { Code = "PasswordTooShort", Description = "Password must be at least 10 characters." }));

        var weakResult = await service.ChangePasswordAsync(new ChangePasswordParameters
        {
            MemberKey = memberKey,
            CurrentPassword = "OldPassword1!",
            NewPassword = "weak"
        });
        weakResult.Success.ShouldBeFalse();
        weakResult.ValidationErrors.ShouldContain("Password must be at least 10 characters.");

        // 2. Member key mismatch fails closed
        memberManagerMock
            .Setup(m => m.ValidatePasswordAsync("StrongNewPass123!"))
            .ReturnsAsync(IdentityResult.Success);
        memberManagerMock
            .Setup(m => m.GetCurrentMemberAsync())
            .ReturnsAsync(member);

        var mismatchMemberResult = await service.ChangePasswordAsync(new ChangePasswordParameters
        {
            MemberKey = Guid.NewGuid(),
            CurrentPassword = "OldPassword1!",
            NewPassword = "StrongNewPass123!"
        });
        mismatchMemberResult.Success.ShouldBeFalse();
        memberManagerMock.Verify(
            m => m.ChangePasswordAsync(It.IsAny<MemberIdentityUser>(), It.IsAny<string>(), It.IsAny<string>()),
            Times.Never);

        // 3. Wrong current password returns clear error
        memberManagerMock
            .Setup(m => m.ChangePasswordAsync(member, "WrongPass!", "StrongNewPass123!"))
            .ReturnsAsync(IdentityResult.Failed(new IdentityError { Code = "PasswordMismatch", Description = "Incorrect password." }));

        var wrongCurrentResult = await service.ChangePasswordAsync(new ChangePasswordParameters
        {
            MemberKey = memberKey,
            CurrentPassword = "WrongPass!",
            NewPassword = "StrongNewPass123!"
        });
        wrongCurrentResult.Success.ShouldBeFalse();
        wrongCurrentResult.ErrorMessage.ShouldBe("Current password is incorrect.");

        // 4. Valid current + strong new password succeeds and refreshes sign-in
        memberManagerMock
            .Setup(m => m.ChangePasswordAsync(member, "OldPassword1!", "StrongNewPass123!"))
            .ReturnsAsync(IdentityResult.Success);

        var okResult = await service.ChangePasswordAsync(new ChangePasswordParameters
        {
            MemberKey = memberKey,
            CurrentPassword = "OldPassword1!",
            NewPassword = "StrongNewPass123!"
        });
        okResult.Success.ShouldBeTrue();
        signInManagerMock.Verify(s => s.SignInAsync(member, false, null), Times.Once);
    }

    [Fact]
    public async Task StorefrontSavedPaymentMethodsController_SetDefaultAndDelete_EnforceOwnerIdorAndRateLimits()
    {
        var savedMethodService = _fixture.GetService<ISavedPaymentMethodService>();
        var customerService = _fixture.GetService<ICustomerService>();
        var dataBuilder = _fixture.CreateDataBuilder();

        var aliceKey = Guid.NewGuid();
        var bobKey = Guid.NewGuid();
        var alice = dataBuilder.CreateCustomer("vault-ctrl-alice@example.com");
        alice.MemberKey = aliceKey;
        var bob = dataBuilder.CreateCustomer("vault-ctrl-bob@example.com");
        bob.MemberKey = bobKey;
        var aliceCard1 = dataBuilder.CreateSavedPaymentMethod(alice, isDefault: true, displayLabel: "Visa 4242");
        var aliceCard2 = dataBuilder.CreateSavedPaymentMethod(alice, isDefault: false, displayLabel: "Mastercard 5555");
        await dataBuilder.SaveChangesAsync();

        StorefrontSavedPaymentMethodsController CreateVaultController(
            Guid memberKey,
            AtomicRateLimiter? limiter = null,
            bool includeCsrf = true)
        {
            var memberManager = new Mock<IMemberManager>();
            memberManager
                .Setup(m => m.GetCurrentMemberAsync())
                .ReturnsAsync(new MemberIdentityUser(1) { Key = memberKey, Email = "vault@example.com", UserName = "vault@example.com" });

            var controller = new StorefrontSavedPaymentMethodsController(
                savedMethodService,
                customerService,
                Mock.Of<IPaymentProviderManager>(),
                memberManager.Object,
                limiter);
            var httpContext = new DefaultHttpContext();
            httpContext.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.91");
            httpContext.Request.Scheme = "https";
            httpContext.Request.Host = new HostString("shop.example.com");
            if (includeCsrf)
            {
                httpContext.Request.Headers.Origin = "https://shop.example.com";
                httpContext.Request.Headers["X-Requested-With"] = "fetch";
            }
            controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
            return controller;
        }

        // P0-01: Missing CSRF header returns 403 Forbidden
        var csrfBlocked = await CreateVaultController(aliceKey, includeCsrf: false).SetDefault(aliceCard2.Id);
        csrfBlocked.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status403Forbidden);

        // Bob cannot set default or delete Alice's card -> 404
        (await CreateVaultController(bobKey).SetDefault(aliceCard2.Id)).ShouldBeOfType<NotFoundObjectResult>();
        (await CreateVaultController(bobKey).Delete(aliceCard2.Id)).ShouldBeOfType<NotFoundObjectResult>();

        // Alice can set default and delete her own card -> 200
        (await CreateVaultController(aliceKey).SetDefault(aliceCard2.Id)).ShouldBeOfType<OkObjectResult>();
        (await savedMethodService.GetPaymentMethodAsync(aliceCard2.Id))!.IsDefault.ShouldBeTrue();
        (await savedMethodService.GetPaymentMethodAsync(aliceCard1.Id))!.IsDefault.ShouldBeFalse();

        (await CreateVaultController(aliceKey).Delete(aliceCard1.Id)).ShouldBeOfType<OkObjectResult>();
        (await savedMethodService.GetPaymentMethodAsync(aliceCard1.Id)).ShouldBeNull();

        // Rate limit enforced on SetDefault (16th call -> 429)
        using var limiter = new AtomicRateLimiter();
        var limitedCtrl = CreateVaultController(aliceKey, limiter);
        for (var i = 0; i < 15; i++)
        {
            (await limitedCtrl.SetDefault(aliceCard2.Id)).ShouldBeOfType<OkObjectResult>();
        }
        var throttled = await limitedCtrl.SetDefault(aliceCard2.Id);
        throttled.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);
    }

    [Fact]
    public async Task P1_05_DownloadInvoicePdf_EnforcesPdfContentType_FallsBackFromHtmlTemplate_AndHandlesRendererExceptions()
    {
        var accountService = _fixture.GetService<ICustomerAccountService>();
        var customerService = _fixture.GetService<ICustomerService>();
        var addressService = _fixture.GetService<ICustomerAddressService>();
        var documentTemplateService = _fixture.GetService<IDocumentTemplateService>();
        var realRenderer = _fixture.GetService<IOrderDocumentRenderer>();
        var dataBuilder = _fixture.CreateDataBuilder();

        var warehouse = dataBuilder.CreateWarehouse();
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var memberKey = Guid.NewGuid();
        var customer = dataBuilder.CreateCustomer("pdf-hardening@example.com");
        customer.MemberKey = memberKey;
        var invoice = dataBuilder.CreateInvoice(customer.Email, total: 75m, customer: customer);
        dataBuilder.CreateOrder(invoice, warehouse, shippingOption);
        await dataBuilder.SaveChangesAsync();

        // Configure an HTML-output default invoice template to verify ForcePdf fallback renders real PDF bytes
        var existingTemplate = await documentTemplateService.GetByAliasAsync(Core.Accounting.Services.DocumentTemplateService.InvoicePdfAlias);
        if (existingTemplate != null && existingTemplate.Id != Guid.Empty)
        {
            var updateRes = await documentTemplateService.UpdateAsync(new UpdateDocumentTemplateParameters
            {
                Id = existingTemplate.Id,
                Alias = Core.Accounting.Services.DocumentTemplateService.InvoicePdfAlias,
                Name = existingTemplate.Name,
                TemplateType = DocumentTemplateType.Print,
                EntityType = DocumentEntityType.Invoice,
                OutputFormat = DocumentOutputFormat.Html,
                TemplateContent = "<h1>Invoice {{InvoiceNumber}}</h1><p>Total: {{Total}}</p>",
                IsDefault = true
            });
            updateRes.Success.ShouldBeTrue();
        }
        else
        {
            var createRes = await documentTemplateService.CreateAsync(new CreateDocumentTemplateParameters
            {
                Alias = Core.Accounting.Services.DocumentTemplateService.InvoicePdfAlias,
                Name = "Custom HTML Invoice",
                TemplateType = DocumentTemplateType.Print,
                EntityType = DocumentEntityType.Invoice,
                OutputFormat = DocumentOutputFormat.Html,
                TemplateContent = "<h1>Invoice {{InvoiceNumber}}</h1><p>Total: {{Total}}</p>",
                IsDefault = true
            });
            createRes.Success.ShouldBeTrue();
        }

        CustomerAccountApiController CreateController(IOrderDocumentRenderer renderer)
        {
            var memberManager = new Mock<IMemberManager>();
            memberManager
                .Setup(m => m.GetCurrentMemberAsync())
                .ReturnsAsync(new MemberIdentityUser(1) { Key = memberKey, Email = customer.Email, UserName = customer.Email });

            var controller = new CustomerAccountApiController(
                memberManager.Object,
                customerService,
                accountService,
                addressService,
                orderDocumentRenderer: renderer,
                logger: NullLogger<CustomerAccountApiController>.Instance);

            controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
            return controller;
        }

        // 1. HTML-configured default template must STILL produce genuine application/pdf via ForcePdf fallback
        var fallbackCtrl = CreateController(realRenderer);
        var fallbackRes = await fallbackCtrl.DownloadInvoicePdf(invoice.Id);
        var pdfFile = fallbackRes.ShouldBeOfType<FileContentResult>();
        pdfFile.ContentType.ShouldBe("application/pdf");
        Encoding.ASCII.GetString(pdfFile.FileContents, 0, 5).ShouldBe("%PDF-");
        fallbackCtrl.Response.Headers["X-Content-Type-Options"].ToString().ShouldBe("nosniff");

        // 2. Stubborn non-PDF renderer returning text/html is rejected with 500 JSON (never leaked)
        var htmlOnlyRenderer = new Mock<IOrderDocumentRenderer>();
        htmlOnlyRenderer
            .Setup(r => r.RenderInvoicePdfAsync(invoice.Id, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RenderedDocumentResult
            {
                Content = Encoding.UTF8.GetBytes("<html><script>alert(1)</script></html>"),
                ContentType = "text/html; charset=utf-8",
                FileName = "evil.html"
            });
        htmlOnlyRenderer
            .Setup(r => r.RenderBatchPrintAsync(It.IsAny<RenderOrderDocumentParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RenderedDocumentResult
            {
                Content = Encoding.UTF8.GetBytes("<html>still html</html>"),
                ContentType = "text/html; charset=utf-8",
                FileName = "evil.html"
            });

        var nonPdfRes = await CreateController(htmlOnlyRenderer.Object).DownloadInvoicePdf(invoice.Id);
        nonPdfRes.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status500InternalServerError);

        // 3. Renderer exception is caught and returns structured 500 JSON
        var throwingRenderer = new Mock<IOrderDocumentRenderer>();
        throwingRenderer
            .Setup(r => r.RenderInvoicePdfAsync(invoice.Id, null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Broken logo stream"));

        var errRes = await CreateController(throwingRenderer.Object).DownloadInvoicePdf(invoice.Id);
        errRes.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status500InternalServerError);
    }

    [Fact]
    public async Task P1_06_SignOut_SucceedsForUnlinkedAndAnonymizedMembers()
    {
        var unlinkedKey = Guid.NewGuid();
        var anonKey = Guid.NewGuid();

        foreach (var (memberKey, customer) in new (Guid, Customer?)[]
        {
            (unlinkedKey, null),
            (anonKey, new Customer { Id = Guid.NewGuid(), MemberKey = anonKey, Email = "anon@example.invalid", IsAnonymized = true })
        })
        {
            var memberManagerMock = new Mock<IMemberManager>();
            memberManagerMock
                .Setup(m => m.GetCurrentMemberAsync())
                .ReturnsAsync(new MemberIdentityUser(1) { Key = memberKey, Email = "member@example.com", UserName = "member@example.com" });

            var customerServiceMock = new Mock<ICustomerService>();
            customerServiceMock
                .Setup(c => c.GetByMemberKeyAsync(memberKey, It.IsAny<CancellationToken>()))
                .ReturnsAsync(customer);

            var checkoutMemberMock = new Mock<ICheckoutMemberService>();
            var controller = new CustomerAccountApiController(
                memberManagerMock.Object,
                customerServiceMock.Object,
                Mock.Of<ICustomerAccountService>(),
                Mock.Of<ICustomerAddressService>(),
                checkoutMemberService: checkoutMemberMock.Object);

            var httpContext = new DefaultHttpContext();
            httpContext.Request.Scheme = "https";
            httpContext.Request.Host = new HostString("shop.example.com");
            httpContext.Request.Headers.Origin = "https://shop.example.com";
            httpContext.Request.Headers["X-Requested-With"] = "fetch";
            controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

            var res = await controller.SignOut();
            res.ShouldBeOfType<OkObjectResult>();
            checkoutMemberMock.Verify(m => m.SignOutAsync(It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    [Fact]
    public async Task P2_02_CustomerAccountService_FormatsZeroDecimalAndThreeDecimalCurrenciesCorrectly()
    {
        var accountService = _fixture.GetService<ICustomerAccountService>();
        var documentRenderer = _fixture.GetService<IOrderDocumentRenderer>();
        var dataBuilder = _fixture.CreateDataBuilder();

        var warehouse = dataBuilder.CreateWarehouse();
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var customer = dataBuilder.CreateCustomer("multicurrency-portal@example.com");

        var jpyInvoice = dataBuilder.CreateInvoice(customer.Email, total: 5000m, customer: customer);
        jpyInvoice.CurrencyCode = "JPY";
        jpyInvoice.CurrencySymbol = "¥";
        jpyInvoice.SubTotal = 5000m;
        jpyInvoice.Tax = 0m;
        jpyInvoice.Discount = 0m;
        var jpyOrder = dataBuilder.CreateOrder(jpyInvoice, warehouse, shippingOption);
        jpyOrder.ShippingCost = 0m;
        dataBuilder.CreateLineItem(jpyOrder, name: "Matcha Set", quantity: 2, amount: 2500m);

        var kwdInvoice = dataBuilder.CreateInvoice(customer.Email, total: 12.345m, customer: customer);
        kwdInvoice.CurrencyCode = "KWD";
        kwdInvoice.CurrencySymbol = "KD";
        kwdInvoice.Total = 12.345m;
        kwdInvoice.SubTotal = 12.345m;
        kwdInvoice.Tax = 0m;
        kwdInvoice.Discount = 0m;
        var kwdOrder = dataBuilder.CreateOrder(kwdInvoice, warehouse, shippingOption);
        kwdOrder.ShippingCost = 0m;
        dataBuilder.CreateLineItem(kwdOrder, name: "Oud Perfume", quantity: 1, amount: 12.345m);

        await dataBuilder.SaveChangesAsync();

        var history = await accountService.GetOrderHistoryAsync(customer.Id, page: 1, pageSize: 10);
        history.Orders.Single(o => o.Id == jpyInvoice.Id).FormattedTotal.ShouldBe("¥5,000");
        history.Orders.Single(o => o.Id == kwdInvoice.Id).FormattedTotal.ShouldBe("KD12.345");

        var jpyDetail = await accountService.GetOrderDetailAsync(customer.Id, jpyInvoice.Id);
        jpyDetail.ShouldNotBeNull();
        jpyDetail.FormattedSubTotal.ShouldBe("¥5,000");
        jpyDetail.FormattedTotal.ShouldBe("¥5,000");
        jpyDetail.LineItems.Single().FormattedUnitPrice.ShouldBe("¥2,500");
        jpyDetail.LineItems.Single().FormattedTotal.ShouldBe("¥5,000");

        var kwdDetail = await accountService.GetOrderDetailAsync(customer.Id, kwdInvoice.Id);
        kwdDetail.ShouldNotBeNull();
        kwdDetail.FormattedSubTotal.ShouldBe("KD12.345");
        kwdDetail.FormattedTotal.ShouldBe("KD12.345");
        kwdDetail.LineItems.Single().FormattedUnitPrice.ShouldBe("KD12.345");
        kwdDetail.LineItems.Single().FormattedTotal.ShouldBe("KD12.345");

        // Verify Invoice PDF also renders cleanly for both zero-decimal and 3-decimal currencies
        var jpyPdf = await documentRenderer.RenderInvoicePdfAsync(jpyInvoice.Id);
        jpyPdf.ShouldNotBeNull();
        jpyPdf.ContentType.ShouldBe("application/pdf");
        var kwdPdf = await documentRenderer.RenderInvoicePdfAsync(kwdInvoice.Id);
        kwdPdf.ShouldNotBeNull();
        kwdPdf.ContentType.ShouldBe("application/pdf");
    }

    [Fact]
    public async Task P2_04_CustomerAddressService_ValidatesUpdateRequiredFields_MaxLengths_PostalOptional_AndBlocksAnonymized()
    {
        var addressService = _fixture.GetService<ICustomerAddressService>();
        var dataBuilder = _fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer("addr-validation@example.com");
        var anonCustomer = dataBuilder.CreateCustomer("addr-anon@example.com");
        await dataBuilder.SaveChangesAsync();

        // 1. Postal-code-optional countries (Ireland, Hong Kong, UAE) succeed without PostalCode
        var ieCreate = await addressService.CreateAsync(customer.Id, new CreateCustomerAddressDto
        {
            Name = "Siobhan Murphy",
            AddressOne = "1 O'Connell Street",
            TownCity = "Dublin",
            PostalCode = "",
            Country = "Ireland",
            CountryCode = "IE"
        });
        ieCreate.Success.ShouldBeTrue();
        var ieAddr = ieCreate.ResultObject!;

        // 2. Max-length overflow returns clean validation error instead of DB truncation exception
        var tooLongPostal = await addressService.CreateAsync(customer.Id, new CreateCustomerAddressDto
        {
            Name = "Jane Doe",
            AddressOne = "1 Main St",
            TownCity = "Austin",
            PostalCode = new string('9', 25),
            CountryCode = "US"
        });
        tooLongPostal.Success.ShouldBeFalse();
        tooLongPostal.Messages.ShouldContain(m => m.Message!.Contains("20"));

        // 3. UpdateAsync rejects whitespace required fields & over-length values
        var blankNameUpdate = await addressService.UpdateAsync(customer.Id, ieAddr.Id, new UpdateCustomerAddressDto
        {
            Name = "   "
        });
        blankNameUpdate.Success.ShouldBeFalse();

        var switchToUsWithoutPostal = await addressService.UpdateAsync(customer.Id, ieAddr.Id, new UpdateCustomerAddressDto
        {
            CountryCode = "US"
        });
        switchToUsWithoutPostal.Success.ShouldBeFalse();

        var overlongNameUpdate = await addressService.UpdateAsync(customer.Id, ieAddr.Id, new UpdateCustomerAddressDto
        {
            Name = new string('A', 201)
        });
        overlongNameUpdate.Success.ShouldBeFalse();

        // 4. Anonymized customer cannot Update or Delete addresses (Phase 3 coordination)
        var anonAddrRes = await addressService.CreateAsync(anonCustomer.Id, new CreateCustomerAddressDto
        {
            Name = "Soon Anon",
            AddressOne = "10 Privacy Rd",
            TownCity = "London",
            PostalCode = "SW1A 1AA",
            CountryCode = "GB"
        });
        anonAddrRes.Success.ShouldBeTrue();
        var anonAddrId = anonAddrRes.ResultObject!.Id;

        anonCustomer.IsAnonymized = true;
        await dataBuilder.SaveChangesAsync();

        var anonUpdate = await addressService.UpdateAsync(anonCustomer.Id, anonAddrId, new UpdateCustomerAddressDto
        {
            AddressOne = "Mutated After Erasure"
        });
        anonUpdate.Success.ShouldBeFalse();

        var anonDelete = await addressService.DeleteAsync(anonCustomer.Id, anonAddrId);
        anonDelete.ShouldBeFalse();
    }

    [Fact]
    public async Task P1_04_SavedPaymentMethods_IdempotentDuplicateSave_AutoPromoteDefault_StoreScope_AndFailClosedRedirect()
    {
        var savedMethodService = _fixture.GetService<ISavedPaymentMethodService>();
        var customerService = _fixture.GetService<ICustomerService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var dataBuilder = _fixture.CreateDataBuilder();

        var memberKey = Guid.NewGuid();
        var customer = dataBuilder.CreateCustomer("vault-p104@example.com");
        customer.MemberKey = memberKey;
        await dataBuilder.SaveChangesAsync();

        // 1. Duplicate SaveFromCheckoutAsync updates idempotently instead of throwing DbUpdateException 500
        var firstSave = await savedMethodService.SaveFromCheckoutAsync(new SavePaymentMethodFromCheckoutParameters
        {
            CustomerId = customer.Id,
            ProviderAlias = "stripe",
            ProviderMethodId = "pm_dup_123",
            ProviderCustomerId = "cus_dup_123",
            MethodType = SavedPaymentMethodType.Card,
            CardBrand = "visa",
            Last4 = "4242",
            ExpiryMonth = 12,
            ExpiryYear = 2028,
            SetAsDefault = false
        });
        firstSave.Success.ShouldBeTrue();

        var duplicateSave = await savedMethodService.SaveFromCheckoutAsync(new SavePaymentMethodFromCheckoutParameters
        {
            CustomerId = customer.Id,
            ProviderAlias = "stripe",
            ProviderMethodId = "pm_dup_123",
            ProviderCustomerId = "cus_dup_123",
            MethodType = SavedPaymentMethodType.Card,
            CardBrand = "visa",
            Last4 = "4242",
            ExpiryMonth = 12,
            ExpiryYear = 2030,
            SetAsDefault = true
        });
        duplicateSave.Success.ShouldBeTrue();
        duplicateSave.ResultObject!.Id.ShouldBe(firstSave.ResultObject!.Id);
        duplicateSave.ResultObject.ExpiryYear.ShouldBe(2030);
        duplicateSave.ResultObject.IsDefault.ShouldBeTrue();

        // 2. Deleting default card auto-promotes remaining card in same scope
        var secondCard = await savedMethodService.SaveFromCheckoutAsync(new SavePaymentMethodFromCheckoutParameters
        {
            CustomerId = customer.Id,
            ProviderAlias = "stripe",
            ProviderMethodId = "pm_backup_456",
            ProviderCustomerId = "cus_dup_123",
            MethodType = SavedPaymentMethodType.Card,
            CardBrand = "mastercard",
            Last4 = "5555",
            ExpiryMonth = 12,
            ExpiryYear = 2029,
            SetAsDefault = false
        });
        secondCard.Success.ShouldBeTrue();

        var deleteDefaultRes = await savedMethodService.DeleteAsync(firstSave.ResultObject.Id);
        deleteDefaultRes.Success.ShouldBeTrue();
        (await savedMethodService.GetPaymentMethodAsync(secondCard.ResultObject!.Id))!.IsDefault.ShouldBeTrue();

        // 3. Store-scope isolation on SetDefault/Delete: card owned by Store B cannot be mutated under Store A
        var storeAId = Guid.NewGuid();
        var storeBId = Guid.NewGuid();
        var storeBCard = dataBuilder.CreateSavedPaymentMethod(customer, isDefault: false, displayLabel: "Store B Visa");
        storeBCard.StoreId = storeBId;
        await dataBuilder.SaveChangesAsync();

        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock
            .Setup(m => m.GetCurrentMemberAsync())
            .ReturnsAsync(new MemberIdentityUser(1) { Key = memberKey, Email = customer.Email, UserName = customer.Email });

        var vaultController = new StorefrontSavedPaymentMethodsController(
            savedMethodService,
            customerService,
            Mock.Of<IPaymentProviderManager>(),
            memberManagerMock.Object);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("shop-a.example.com");
        httpContext.Request.Headers.Origin = "https://shop-a.example.com";
        httpContext.Request.Headers["X-Requested-With"] = "fetch";
        vaultController.ControllerContext = new ControllerContext { HttpContext = httpContext };

        using (storeContext.BeginScope(storeAId, "store-a", isDefaultStore: false))
        {
            (await vaultController.SetDefault(storeBCard.Id)).ShouldBeOfType<NotFoundObjectResult>();
            (await vaultController.Delete(storeBCard.Id)).ShouldBeOfType<NotFoundObjectResult>();
        }

        // 4. Fail-closed redirect validation when Request.Host is missing
        var noHostContext = new DefaultHttpContext();
        noHostContext.Request.Headers["X-Requested-With"] = "fetch";
        vaultController.ControllerContext = new ControllerContext { HttpContext = noHostContext };
        var badRedirectRes = await vaultController.CreateSetupSession(new VaultSetupRequestDto
        {
            ProviderAlias = "stripe",
            ReturnUrl = "https://evil.example/steal"
        });
        badRedirectRes.ShouldBeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public void P3_01_MerchelloAccountPortalViewComponent_ExposesOrdersPageSizeAndCulture()
    {
        var component = new MerchelloAccountPortalViewComponent();
        var result = component.Invoke(
            apiBase: "/api/merchello/account",
            loginUrl: "/sign-in",
            returnUrl: "/account",
            logoutRedirectUrl: "/",
            ordersPageSize: 15,
            culture: "da-DK");

        var viewResult = result.ShouldBeOfType<Microsoft.AspNetCore.Mvc.ViewComponents.ViewViewComponentResult>();
        var model = viewResult.ViewData!.Model.ShouldBeOfType<MerchelloAccountPortalViewModel>();
        model.OrdersPageSize.ShouldBe(15);
        model.Culture.ShouldBe("da-DK");
    }
}
