using System.Net;
using System.Text;
using Merchello.Controllers;
using Merchello.Core.Accounting.Services.Interfaces;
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
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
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

        // 2. Anonymized member -> 401
        var anonRes = await CreateController(anonMemberKey).DownloadInvoicePdf(aliceLegacyInvoice.Id);
        anonRes.ShouldBeOfType<UnauthorizedObjectResult>();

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
        aliceController.Response.Headers["Cache-Control"].ToString().ShouldBe("private, no-store");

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

        // ChangePassword rejects mismatched confirmation without calling service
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

        // ChangePassword succeeds for matching payload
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

        // Remaining attempts up to 5 total (already used 2 above) succeed, 6th is 429 rate limited
        for (var i = 0; i < 3; i++)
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

        StorefrontSavedPaymentMethodsController CreateVaultController(Guid memberKey, AtomicRateLimiter? limiter = null)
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
            controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
            return controller;
        }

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
}
