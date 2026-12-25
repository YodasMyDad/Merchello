using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Upsells.Dtos;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;
using Merchello.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Xunit;
using AddOutcome = Merchello.Core.Shared.OperationResult<Merchello.Core.Upsells.Dtos.PostPurchaseResultDto>;

namespace Merchello.Tests.Controllers;

public class PostPurchaseUpsellControllerTests
{
    private readonly Mock<IPostPurchaseUpsellService> _service = new();
    private readonly Guid _invoiceId = Guid.NewGuid();

    [Fact]
    public async Task AddToOrder_ItemAdded_Returns200()
    {
        var dto = new PostPurchaseResultDto { Success = true };

        (await AddAsync(AddOutcome.Ok(dto)))
            .ShouldBeOfType<OkObjectResult>().Value.ShouldBeSameAs(dto);
    }

    [Fact]
    public async Task AddToOrder_PaymentStillProcessing_Returns409WithTheMessage()
    {
        var dto = new PostPurchaseResultDto { Success = false, ErrorMessage = "Still being processed." };

        (await AddAsync(AddOutcome.Ok(dto)))
            .ShouldBeOfType<ConflictObjectResult>().Value.ShouldBeSameAs(dto);
    }

    [Fact]
    public async Task AddToOrder_PaymentFailed_Returns400()
    {
        (await AddAsync(AddOutcome.Fail("Declined.")))
            .ShouldBeOfType<BadRequestObjectResult>().Value.ShouldBe("Declined.");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // Holds the cookie of the order, but typed the address of somebody else's account
    public async Task GetUpsells_ShowsTheSavedCard_OnlyToTheSignedInAccountHolder(bool isAccountHolder)
    {
        var offers = new PostPurchaseUpsellsDto
        {
            InvoiceId = _invoiceId,
            SavedPaymentMethod = new StorefrontSavedMethodDto { CardBrand = "Visa", Last4 = "4242" }
        };
        _service.Setup(x => x.GetAvailableUpsellsAsync(_invoiceId, It.IsAny<CancellationToken>())).ReturnsAsync(offers);

        var answer = (await CreateController(isAccountHolder).GetUpsells(_invoiceId, CancellationToken.None)).Result;

        if (isAccountHolder)
        {
            answer.ShouldBeOfType<OkObjectResult>().Value.ShouldBeSameAs(offers);
        }
        else
        {
            answer.ShouldBeOfType<NotFoundResult>();
        }
    }

    private async Task<IActionResult> AddAsync(AddOutcome outcome)
    {
        _service
            .Setup(x => x.AddToOrderAsync(It.IsAny<AddPostPurchaseUpsellParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(outcome);

        var result = await CreateController().AddToOrder(
            _invoiceId,
            new AddPostPurchaseUpsellDto { ProductId = Guid.NewGuid(), Quantity = 1, UpsellRuleId = Guid.NewGuid() },
            CancellationToken.None);
        return result.Result!;
    }

    private PostPurchaseUpsellController CreateController(bool isSignedIn = true)
    {
        var memberKey = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var members = new Mock<IMemberManager>();
        members.Setup(x => x.GetCurrentMemberAsync())
            .ReturnsAsync(isSignedIn ? new MemberIdentityUser(1) { Key = memberKey } : null);
        var customers = new Mock<ICustomerService>();
        customers.Setup(x => x.GetByMemberKeyAsync(memberKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Customer { Id = customerId });
        var invoices = new Mock<IInvoiceService>();
        invoices.Setup(x => x.GetInvoiceAsync(_invoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Invoice { Id = _invoiceId, CustomerId = customerId });

        var dataProtection = new EphemeralDataProtectionProvider();
        var cookieName = StorefrontCookieHelper.ResolveCookieName(Constants.Cookies.ConfirmationToken, null);
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers["X-Requested-With"] = "fetch";
        httpContext.Request.Headers.Cookie =
            $"{cookieName}={ConfirmationTokenHelper.CreateToken(dataProtection, _invoiceId)}";

        return new PostPurchaseUpsellController(
            _service.Object,
            Mock.Of<IMediaService>(),
            new MediaUrlGeneratorCollection(() => []),
            dataProtection,
            invoices.Object,
            customers.Object,
            members.Object,
            NullLogger<PostPurchaseUpsellController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };
    }
}
