using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.AddressLookup.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// Wave 4 regression tests for SEC-01:
/// - CheckoutApiController.SignOut clears both ConfirmationToken and MerchBasketId cookies.
/// - CheckoutService.GetBasket never exposes, merges, reassigns, or deletes Customer A's basket
///   when Customer B arrives with a stale MerchBasketId cookie.
/// </summary>
[Collection("Integration Tests")]
public class Wave4CheckoutSecurityTests
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICheckoutService _checkoutService;
    private readonly IEFCoreScopeProvider<MerchelloDbContext> _scopeProvider;

    public Wave4CheckoutSecurityTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.MockHttpContext.ClearSession();
        _checkoutService = fixture.GetService<ICheckoutService>();
        _scopeProvider = fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
    }

    [Fact]
    public async Task SignOut_ClearsBothConfirmationTokenAndBasketIdCookies()
    {
        var checkoutMemberServiceMock = new Mock<ICheckoutMemberService>();
        checkoutMemberServiceMock
            .Setup(x => x.SignOutAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var controller = new CheckoutApiController(
            _checkoutService,
            Mock.Of<ICheckoutSessionService>(),
            Mock.Of<ICheckoutValidator>(),
            checkoutMemberServiceMock.Object,
            Mock.Of<ICheckoutDiscountService>(),
            Mock.Of<IAddressLookupService>(),
            Mock.Of<IRateLimiter>(),
            Mock.Of<IStorefrontContextService>(),
            Mock.Of<ICheckoutDtoMapper>(),
            Mock.Of<ICurrencyConversionService>(),
            Mock.Of<ICurrencyService>(),
            Options.Create(new MerchelloSettings()),
            NullLogger<CheckoutApiController>.Instance);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Scheme = "https";
        httpContext.Request.Headers["X-Requested-With"] = "fetch";
        httpContext.Items["merchello:Basket"] = new Basket { Id = Guid.NewGuid() };
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        // Act
        var actionResult = await controller.SignOut(CancellationToken.None);

        // Assert
        actionResult.ShouldBeOfType<OkObjectResult>();
        checkoutMemberServiceMock.Verify(x => x.SignOutAsync(It.IsAny<CancellationToken>()), Times.Once);
        httpContext.Items.ContainsKey("merchello:Basket").ShouldBeFalse();

        var setCookieHeaders = httpContext.Response.Headers.SetCookie.ToArray();
        setCookieHeaders.ShouldContain(h => h != null && h.StartsWith($"{Constants.Cookies.ConfirmationToken}=;", StringComparison.Ordinal));
        setCookieHeaders.ShouldContain(h => h != null && h.StartsWith($"{Constants.Cookies.BasketId}=;", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetBasket_CustomerBWithCustomerABasketCookie_DoesNotReturnMergeReassignOrDeleteCustomerABasket()
    {
        // Arrange - Create Customer A with an owned basket containing a product, and Customer B
        var dataBuilder = _fixture.CreateDataBuilder();
        var customerA = dataBuilder.CreateCustomer("customer-a@example.com", "Alice", "Owner");
        var customerB = dataBuilder.CreateCustomer("customer-b@example.com", "Bob", "Other");
        await dataBuilder.SaveChangesAsync();

        var basketA = _checkoutService.CreateBasket("USD", "$");
        basketA.CustomerId = customerA.Id;
        basketA.LineItems.Add(new Core.Accounting.Models.LineItem
        {
            Id = Guid.NewGuid(),
            Name = "Alice Private Item",
            Sku = "ALICE-01",
            Quantity = 2,
            Amount = 50m,
            LineItemType = Core.Accounting.Models.LineItemType.Product
        });
        await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basketA });

        // Simulate Customer B arriving on a shared browser with Customer A's stale MerchBasketId cookie
        var httpContext = _fixture.MockHttpContext.HttpContext!;
        try
        {
            httpContext.Items.Clear();
            httpContext.Request.Headers.Cookie = $"{Constants.Cookies.BasketId}={basketA.Id}";

            // Act 1 - Customer B has no basket yet
            var resultWithoutOwnBasket = await _checkoutService.GetBasket(new GetBasketParameters
            {
                CustomerId = customerB.Id
            });

            // Assert 1 - Customer B must NOT receive or claim Customer A's basket
            resultWithoutOwnBasket.ShouldBeNull();

            // Create Customer B's own basket and repeat with Customer A's cookie still present
            var basketB = _checkoutService.CreateBasket("USD", "$");
            basketB.CustomerId = customerB.Id;
            basketB.LineItems.Add(new Core.Accounting.Models.LineItem
            {
                Id = Guid.NewGuid(),
                Name = "Bob Own Item",
                Sku = "BOB-01",
                Quantity = 1,
                Amount = 25m,
                LineItemType = Core.Accounting.Models.LineItemType.Product
            });
            await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basketB });
            httpContext.Items.Clear();
            httpContext.Request.Headers.Cookie = $"{Constants.Cookies.BasketId}={basketA.Id}";

            // Act 2 - Customer B already has a basket while cookie points to Customer A's basket
            var resultWithOwnBasket = await _checkoutService.GetBasket(new GetBasketParameters
            {
                CustomerId = customerB.Id
            });

            // Assert 2 - Customer B gets ONLY their own basket; Customer A's basket is untouched (not merged, not reassigned, not deleted)
            resultWithOwnBasket.ShouldNotBeNull();
            resultWithOwnBasket!.Id.ShouldBe(basketB.Id);
            resultWithOwnBasket.LineItems.Select(li => li.Sku).ShouldBe(["BOB-01"]);

            using var verifyScope = _scopeProvider.CreateScope();
            var persistedBasketA = await verifyScope.ExecuteWithContextAsync(async db =>
                await db.Baskets.AsNoTracking().FirstOrDefaultAsync(b => b.Id == basketA.Id));
            verifyScope.Complete();

            persistedBasketA.ShouldNotBeNull();
            persistedBasketA!.CustomerId.ShouldBe(customerA.Id);
            persistedBasketA.LineItems.Select(li => li.Sku).ShouldBe(["ALICE-01"]);

            // Act 3 - S04-03: Unauthenticated caller (resolvedCustomerId == null) presenting a customer-owned
            // MerchBasketId cookie MUST NOT load Customer A's basket or PII.
            httpContext.Items.Clear();
            httpContext.Request.Headers.Cookie = $"{Constants.Cookies.BasketId}={basketA.Id}";
            var unauthenticatedOwnedBasket = await _checkoutService.GetBasket(new GetBasketParameters
            {
                CustomerId = null
            });
            unauthenticatedOwnedBasket.ShouldBeNull();

            // Act 4 - Unauthenticated caller presenting a genuine guest basket (CustomerId == null, e.g. cloned
            // guest recovery basket) still retrieves it by cookie.
            var guestBasket = _checkoutService.CreateBasket("USD", "$");
            guestBasket.CustomerId = null;
            guestBasket.LineItems.Add(new Core.Accounting.Models.LineItem
            {
                Id = Guid.NewGuid(),
                Name = "Guest Item",
                Sku = "GUEST-01",
                Quantity = 1,
                Amount = 15m,
                LineItemType = Core.Accounting.Models.LineItemType.Product
            });
            await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = guestBasket });

            httpContext.Items.Clear();
            httpContext.Request.Headers.Cookie = $"{Constants.Cookies.BasketId}={guestBasket.Id}";
            var guestRecoveryBasket = await _checkoutService.GetBasket(new GetBasketParameters
            {
                CustomerId = null
            });
            guestRecoveryBasket.ShouldNotBeNull();
            guestRecoveryBasket!.Id.ShouldBe(guestBasket.Id);
        }
        finally
        {
            httpContext.Items.Clear();
            httpContext.Request.Headers.Remove("Cookie");
        }
    }

    [Fact]
    public async Task S04_03_GetBasket_UnauthenticatedCallerWithMemberOwnedTaxExemptBasketCookie_ReturnsNull()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var memberCustomer = dataBuilder.CreateCustomer("vip-b2b@example.com", "VIP", "Buyer");
        memberCustomer.MemberKey = Guid.NewGuid();
        memberCustomer.TaxExempt = true;
        memberCustomer.HasAccountTerms = true;
        await dataBuilder.SaveChangesAsync();

        var memberBasket = _checkoutService.CreateBasket("USD", "$");
        memberBasket.CustomerId = memberCustomer.Id;
        memberBasket.BillingAddress = dataBuilder.CreateTestAddress("vip-b2b@example.com", "GB", "VIP", "Buyer");
        memberBasket.ShippingAddress = dataBuilder.CreateTestAddress("vip-b2b@example.com", "GB", "VIP", "Buyer");
        memberBasket.LineItems.Add(new Core.Accounting.Models.LineItem
        {
            Id = Guid.NewGuid(),
            Name = "VIP Wholesale Pack",
            Sku = "VIP-01",
            Quantity = 1,
            Amount = 500m,
            LineItemType = Core.Accounting.Models.LineItemType.Product
        });
        await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = memberBasket });

        var httpContext = _fixture.MockHttpContext.HttpContext!;
        try
        {
            httpContext.Items.Clear();
            httpContext.Request.Headers.Cookie = $"{Constants.Cookies.BasketId}={memberBasket.Id}";

            // Unauthenticated caller (GetCurrentMemberKeyAsync returns null) must NOT load member's basket
            var loaded = await _checkoutService.GetBasket(new GetBasketParameters());
            loaded.ShouldBeNull();
        }
        finally
        {
            httpContext.Items.Clear();
            httpContext.Request.Headers.Remove("Cookie");
        }
    }
}
