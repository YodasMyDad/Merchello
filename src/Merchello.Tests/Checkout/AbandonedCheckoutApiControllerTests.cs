using Merchello.Controllers;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Email.Dtos;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

public class AbandonedCheckoutApiControllerTests
{
    private readonly Mock<IAbandonedCheckoutService> _abandonedCheckoutServiceMock;
    private readonly Mock<IMerchelloNotificationPublisher> _notificationPublisherMock;
    private readonly Mock<ICurrencyService> _currencyServiceMock;
    private readonly AbandonedCheckoutApiController _controller;

    public AbandonedCheckoutApiControllerTests()
    {
        _abandonedCheckoutServiceMock = new Mock<IAbandonedCheckoutService>();
        _notificationPublisherMock = new Mock<IMerchelloNotificationPublisher>();
        _currencyServiceMock = new Mock<ICurrencyService>();
        _controller = new AbandonedCheckoutApiController(
            _abandonedCheckoutServiceMock.Object,
            _notificationPublisherMock.Object,
            _currencyServiceMock.Object);
    }

    [Fact]
    public async Task ResendRecoveryEmail_DelegatesToServiceAndReturnsOk()
    {
        var checkoutId = Guid.NewGuid();
        var dto = new ResendRecoveryEmailResultDto
        {
            Success = true,
            Message = "Recovery email #1 triggered",
            RecoveryEmailsSent = 1
        };

        _abandonedCheckoutServiceMock
            .Setup(x => x.ResendRecoveryEmailAsync(checkoutId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<ResendRecoveryEmailResultDto> { ResultObject = dto });

        var result = await _controller.ResendRecoveryEmail(checkoutId, CancellationToken.None);

        var ok = result.ShouldBeOfType<OkObjectResult>();
        ok.Value.ShouldBe(dto);
        _abandonedCheckoutServiceMock.Verify(
            x => x.ResendRecoveryEmailAsync(checkoutId, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ResendRecoveryEmail_WhenNotFound_ReturnsNotFound()
    {
        var checkoutId = Guid.NewGuid();
        var crudResult = new CrudResult<ResendRecoveryEmailResultDto>();
        crudResult.Messages.Add(new ResultMessage
        {
            Message = "Abandoned checkout not found.",
            ResultMessageType = ResultMessageType.Error
        });

        _abandonedCheckoutServiceMock
            .Setup(x => x.ResendRecoveryEmailAsync(checkoutId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(crudResult);

        var result = await _controller.ResendRecoveryEmail(checkoutId, CancellationToken.None);

        result.ShouldBeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task ResendRecoveryEmail_WhenRejectedByValidation_ReturnsBadRequest()
    {
        var checkoutId = Guid.NewGuid();
        var crudResult = new CrudResult<ResendRecoveryEmailResultDto>();
        crudResult.Messages.Add(new ResultMessage
        {
            Message = "Customer has unsubscribed from recovery emails.",
            ResultMessageType = ResultMessageType.Error
        });

        _abandonedCheckoutServiceMock
            .Setup(x => x.ResendRecoveryEmailAsync(checkoutId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(crudResult);

        var result = await _controller.ResendRecoveryEmail(checkoutId, CancellationToken.None);

        result.ShouldBeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task GetRecoveryLink_ReturnsExistingLinkWithoutRotatingToken()
    {
        var checkoutId = Guid.NewGuid();
        var checkout = CreateAbandonedCheckout(checkoutId, 1);

        _abandonedCheckoutServiceMock
            .Setup(x => x.GetByIdAsync(checkoutId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(checkout);
        _abandonedCheckoutServiceMock
            .Setup(x => x.GetExistingRecoveryLinkAsync(checkoutId, It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://example.com/checkout/recover/existing-token");

        var result = await _controller.GetRecoveryLink(checkoutId, CancellationToken.None);

        var ok = result.ShouldBeOfType<OkObjectResult>();
        var payload = ok.Value.ShouldBeOfType<RegenerateRecoveryLinkResultDto>();
        payload.RecoveryLink.ShouldBe("https://example.com/checkout/recover/existing-token");
        _abandonedCheckoutServiceMock.Verify(
            x => x.GetExistingRecoveryLinkAsync(checkoutId, It.IsAny<CancellationToken>()),
            Times.Once);
        _abandonedCheckoutServiceMock.Verify(
            x => x.GenerateRecoveryLinkAsync(It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData(AbandonedCheckoutStatus.Converted)]
    [InlineData(AbandonedCheckoutStatus.Expired)]
    public async Task RegenerateRecoveryLink_BlocksTerminalStatuses(AbandonedCheckoutStatus terminalStatus)
    {
        var checkoutId = Guid.NewGuid();
        var checkout = CreateAbandonedCheckout(checkoutId, 1);
        checkout.Status = terminalStatus;

        _abandonedCheckoutServiceMock
            .Setup(x => x.GetByIdAsync(checkoutId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(checkout);

        var result = await _controller.RegenerateRecoveryLink(checkoutId, CancellationToken.None);

        result.ShouldBeOfType<BadRequestObjectResult>();
        _abandonedCheckoutServiceMock.Verify(
            x => x.GenerateRecoveryLinkAsync(It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task RegenerateRecoveryLink_ForcesTokenRotationForAbandonedCheckout()
    {
        var checkoutId = Guid.NewGuid();
        var checkout = CreateAbandonedCheckout(checkoutId, 1);

        _abandonedCheckoutServiceMock
            .Setup(x => x.GetByIdAsync(checkoutId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(checkout);
        _abandonedCheckoutServiceMock
            .Setup(x => x.GenerateRecoveryLinkAsync(checkoutId, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://example.com/checkout/recover/new-token");

        var result = await _controller.RegenerateRecoveryLink(checkoutId, CancellationToken.None);

        var ok = result.ShouldBeOfType<OkObjectResult>();
        var payload = ok.Value.ShouldBeOfType<RegenerateRecoveryLinkResultDto>();
        payload.RecoveryLink.ShouldBe("https://example.com/checkout/recover/new-token");
        _abandonedCheckoutServiceMock.Verify(
            x => x.GenerateRecoveryLinkAsync(checkoutId, true, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ExpireAbandonedCheckout_DelegatesToService()
    {
        var checkoutId = Guid.NewGuid();
        _abandonedCheckoutServiceMock
            .Setup(x => x.ExpireAsync(checkoutId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<bool> { ResultObject = true });

        var result = await _controller.ExpireAbandonedCheckout(checkoutId, CancellationToken.None);

        result.ShouldBeOfType<OkObjectResult>();
        _abandonedCheckoutServiceMock.Verify(
            x => x.ExpireAsync(checkoutId, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task GetDeliveries_ReturnsCheckoutEmailDeliveries()
    {
        var checkoutId = Guid.NewGuid();
        var checkout = CreateAbandonedCheckout(checkoutId, 1);
        var deliveries = new List<EmailDeliveryDto>
        {
            new()
            {
                Id = Guid.NewGuid(),
                Topic = "checkout.abandoned.first",
                EmailRecipients = "customer@test.com",
                StatusDisplay = "Succeeded"
            }
        };

        _abandonedCheckoutServiceMock
            .Setup(x => x.GetByIdAsync(checkoutId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(checkout);
        _abandonedCheckoutServiceMock
            .Setup(x => x.GetDeliveriesForCheckoutAsync(checkoutId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(deliveries);

        var result = await _controller.GetDeliveries(checkoutId, CancellationToken.None);

        var ok = result.ShouldBeOfType<OkObjectResult>();
        ok.Value.ShouldBe(deliveries);
    }

    private static AbandonedCheckout CreateAbandonedCheckout(Guid id, int recoveryEmailsSent)
    {
        return new AbandonedCheckout
        {
            Id = id,
            BasketId = Guid.NewGuid(),
            Email = "customer@test.com",
            CustomerName = "Test Customer",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateAbandoned = DateTime.UtcNow.AddHours(-2),
            BasketTotal = 99.99m,
            CurrencyCode = "GBP",
            CurrencySymbol = "GBP ",
            RecoveryEmailsSent = recoveryEmailsSent
        };
    }
}
