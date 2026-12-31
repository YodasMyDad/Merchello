using Merchello.Controllers;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Parameters;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.Controllers;

/// <summary>
/// The portal and the Backoffice are told the new renewal total first, and only save it once it comes back confirmed.
/// </summary>
public class SubscriptionPriceChangeControllerTests
{
    private readonly Guid _subscriptionId = Guid.NewGuid();
    private readonly Mock<ISubscriptionService> _subscriptions = new();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADearerAddress_IsAnsweredWithTheNewTotal_AndSavedWhenItIsConfirmed(bool isPortal)
    {
        var priceChange = new SubscriptionRenewalPriceChangeDto { CurrentRenewalTotal = 14m, NewRenewalTotal = 19m };
        SetUpAnswer(null, new SubscriptionRenewalChangeResult { RequiredConfirmation = priceChange });
        SetUpAnswer(19m, new SubscriptionRenewalChangeResult { ResultObject = new Subscription() });
        _subscriptions
            .Setup(s => s.GetDetailByIdAsync(_subscriptionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubscriptionDetailDto { Id = _subscriptionId });

        (await SaveAsync(isPortal, confirmedTotal: null))
            .ShouldBeOfType<ConflictObjectResult>().Value.ShouldBeSameAs(priceChange);
        (await SaveAsync(isPortal, confirmedTotal: 19m))
            .ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<SubscriptionDetailDto>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARefusedAddress_IsNotAQuestionAboutThePrice(bool isPortal)
    {
        var refused = new SubscriptionRenewalChangeResult();
        refused.AddErrorMessage("We cannot deliver there.");
        SetUpAnswer(null, refused);

        (await SaveAsync(isPortal, confirmedTotal: null)).ShouldBeOfType<BadRequestObjectResult>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnotherQuantity_IsAnsweredWithTheRealTotal_OnlyWhenATotalWasSent(bool isPortal)
    {
        var priceChange = new SubscriptionRenewalPriceChangeDto { CurrentRenewalTotal = 14m, NewRenewalTotal = 34m };
        SetUpQuantityAnswer(14m, new SubscriptionRenewalChangeResult { RequiredConfirmation = priceChange });
        SetUpQuantityAnswer(34m, new SubscriptionRenewalChangeResult { ResultObject = new Subscription() });
        SetUpQuantityAnswer(null, new SubscriptionRenewalChangeResult { ResultObject = new Subscription() });

        (await SaveQuantityAsync(isPortal, 14m)).ShouldBeOfType<ConflictObjectResult>().Value.ShouldBeSameAs(priceChange);
        (await SaveQuantityAsync(isPortal, 34m)).ShouldBeOfType<OkObjectResult>();
        (await SaveQuantityAsync(isPortal, null)).ShouldBeOfType<OkObjectResult>();
    }

    private void SetUpQuantityAnswer(decimal? confirmedTotal, SubscriptionRenewalChangeResult answer) =>
        _subscriptions
            .Setup(s => s.UpdateQuantityAsync(
                It.Is<UpdateSubscriptionQuantityParameters>(p =>
                    p.SubscriptionId == _subscriptionId && p.Quantity == 3 && p.ConfirmedRenewalTotal == confirmedTotal),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(answer);

    private Task<IActionResult> SaveQuantityAsync(bool isPortal, decimal? confirmedTotal)
    {
        var dto = new UpdateSubscriptionQuantityDto { Quantity = 3, ConfirmedRenewalTotal = confirmedTotal };
        return isPortal
            ? CreatePortalController().UpdateSubscriptionQuantity(_subscriptionId, dto)
            : new SubscriptionsApiController(_subscriptions.Object).UpdateSubscriptionQuantity(_subscriptionId, dto);
    }

    private void SetUpAnswer(decimal? confirmedTotal, SubscriptionRenewalChangeResult answer) =>
        _subscriptions
            .Setup(s => s.UpdateShippingAddressAsync(
                It.Is<UpdateSubscriptionShippingAddressParameters>(p =>
                    p.SubscriptionId == _subscriptionId &&
                    p.ShippingAddress.CountryCode == "FR" &&
                    p.ConfirmedRenewalTotal == confirmedTotal),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(answer);

    private Task<IActionResult> SaveAsync(bool isPortal, decimal? confirmedTotal)
    {
        var dto = new UpdateSubscriptionShippingAddressDto
        {
            ShippingAddress = new AddressDto { AddressOne = "1 Rue de la Paix", TownCity = "Paris", CountryCode = "FR" },
            ConfirmedRenewalTotal = confirmedTotal
        };
        return isPortal
            ? CreatePortalController().UpdateSubscriptionShippingAddress(_subscriptionId, dto)
            : new SubscriptionsApiController(_subscriptions.Object).UpdateSubscriptionShippingAddress(_subscriptionId, dto);
    }

    private CustomerAccountApiController CreatePortalController()
    {
        var customer = new Customer { Id = Guid.NewGuid(), MemberKey = Guid.NewGuid(), Email = "ada@example.com" };
        var members = new Mock<IMemberManager>();
        members.Setup(m => m.GetCurrentMemberAsync()).ReturnsAsync(
            new MemberIdentityUser(1) { Key = customer.MemberKey.Value, Email = customer.Email, UserName = customer.Email });
        var customers = new Mock<ICustomerService>();
        customers
            .Setup(c => c.GetByMemberKeyAsync(customer.MemberKey.Value, It.IsAny<CancellationToken>()))
            .ReturnsAsync(customer);
        _subscriptions
            .Setup(s => s.GetByIdAsync(_subscriptionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Subscription { Id = _subscriptionId, CustomerId = customer.Id });

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("shop.example.com");
        httpContext.Request.Headers.Origin = "https://shop.example.com";
        httpContext.Request.Headers["X-Requested-With"] = "fetch";
        return new CustomerAccountApiController(
            members.Object,
            customers.Object,
            Mock.Of<ICustomerAccountService>(),
            Mock.Of<ICustomerAddressService>(),
            subscriptionService: _subscriptions.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };
    }
}
