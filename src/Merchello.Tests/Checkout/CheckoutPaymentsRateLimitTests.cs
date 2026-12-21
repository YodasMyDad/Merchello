using System.Net;
using Merchello.Controllers;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Shared.RateLimiting;
using Merchello.Models;
using Merchello.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// Regression tests for Audit Batch B08 (S04-02):
/// Ensures the 4 previously unthrottled [AllowAnonymous] endpoints in CheckoutPaymentsApiController
/// enforce IP rate limiting and return 429 without invoking downstream orchestration/carrier/mTLS calls.
/// </summary>
public class CheckoutPaymentsRateLimitTests
{
    [Fact]
    public async Task S04_02_GetExpressCheckoutConfig_RateLimitsAboveThresholdWithoutInvokingOrchestration()
    {
        var orchestrationMock = new Mock<ICheckoutPaymentsOrchestrationService>();
        orchestrationMock
            .Setup(s => s.GetExpressCheckoutConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExpressCheckoutConfigDto { Currency = "USD" });

        var controller = CreateController(orchestrationMock.Object, new AtomicRateLimiter(), "198.51.100.1");

        for (var i = 0; i < 30; i++)
        {
            var result = await controller.GetExpressCheckoutConfig();
            result.ShouldBeOfType<OkObjectResult>();
        }

        var throttled = await controller.GetExpressCheckoutConfig();
        var objectResult = throttled.ShouldBeOfType<ObjectResult>();
        objectResult.StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);
        orchestrationMock.Verify(s => s.GetExpressCheckoutConfigAsync(It.IsAny<CancellationToken>()), Times.Exactly(30));

        // Different IP gets independent bucket
        SetRemoteIp(controller, "198.51.100.2");
        (await controller.GetExpressCheckoutConfig()).ShouldBeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task S04_02_QuoteExpressCheckout_RateLimitsAboveThresholdWithoutInvokingOrchestration()
    {
        var orchestrationMock = new Mock<ICheckoutPaymentsOrchestrationService>();
        orchestrationMock
            .Setup(s => s.QuoteExpressCheckoutAsync(It.IsAny<ExpressQuoteRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CheckoutApiResult.Ok(new ExpressQuoteResponseDto()));

        var controller = CreateController(orchestrationMock.Object, new AtomicRateLimiter(), "198.51.100.10");
        var dto = new ExpressQuoteRequestDto { CountryCode = "US" };

        for (var i = 0; i < 30; i++)
        {
            var res = await controller.QuoteExpressCheckout(dto);
            res.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status200OK);
        }

        var throttled = await controller.QuoteExpressCheckout(dto);
        throttled.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);
        orchestrationMock.Verify(
            s => s.QuoteExpressCheckoutAsync(It.IsAny<ExpressQuoteRequestDto>(), It.IsAny<CancellationToken>()),
            Times.Exactly(30));
    }

    [Fact]
    public async Task S04_02_ValidateWorldPayApplePayMerchant_RateLimitsAboveThresholdWithoutInvokingOrchestration()
    {
        var orchestrationMock = new Mock<ICheckoutPaymentsOrchestrationService>();
        orchestrationMock
            .Setup(s => s.ValidateWorldPayApplePayMerchantAsync(It.IsAny<ApplePayValidationRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CheckoutApiResult.Ok(new { merchantSessionIdentifier = "sess_1" }));

        var controller = CreateController(orchestrationMock.Object, new AtomicRateLimiter(), "198.51.100.20");
        var dto = new ApplePayValidationRequestDto { ValidationUrl = "https://apple-pay-gateway.apple.com/paymentservices/startSession" };

        for (var i = 0; i < 30; i++)
        {
            var res = await controller.ValidateWorldPayApplePayMerchant(dto);
            res.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status200OK);
        }

        var throttled = await controller.ValidateWorldPayApplePayMerchant(dto);
        throttled.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);
        orchestrationMock.Verify(
            s => s.ValidateWorldPayApplePayMerchantAsync(It.IsAny<ApplePayValidationRequestDto>(), It.IsAny<CancellationToken>()),
            Times.Exactly(30));
    }

    [Fact]
    public async Task S04_02_SelectPaymentMethod_RateLimitsAboveThresholdWithoutInvokingOrchestration()
    {
        var orchestrationMock = new Mock<ICheckoutPaymentsOrchestrationService>();
        orchestrationMock
            .Setup(s => s.SelectPaymentMethodAsync(It.IsAny<SelectPaymentMethodDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CheckoutApiResult.Ok(new CheckoutBasketDto()));

        var controller = CreateController(orchestrationMock.Object, new AtomicRateLimiter(), "198.51.100.30");
        var dto = new SelectPaymentMethodDto { ProviderAlias = "stripe", MethodAlias = "cards" };

        for (var i = 0; i < 30; i++)
        {
            var res = await controller.SelectPaymentMethod(dto);
            res.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status200OK);
        }

        var throttled = await controller.SelectPaymentMethod(dto);
        throttled.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);
        orchestrationMock.Verify(
            s => s.SelectPaymentMethodAsync(It.IsAny<SelectPaymentMethodDto>(), It.IsAny<CancellationToken>()),
            Times.Exactly(30));
    }

    [Fact]
    public async Task UpdatePaymentSessionVault_RateLimitsAboveThresholdWithoutInvokingOrchestration()
    {
        var orchestrationMock = new Mock<ICheckoutPaymentsOrchestrationService>();
        orchestrationMock
            .Setup(s => s.UpdatePaymentSessionVaultAsync(It.IsAny<UpdatePaymentSessionVaultDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CheckoutApiResult.Ok(new UpdatePaymentSessionVaultResultDto { Success = true, SavePaymentMethod = true }));

        var controller = CreateController(orchestrationMock.Object, new AtomicRateLimiter(), "198.51.100.31");
        var dto = new UpdatePaymentSessionVaultDto
        {
            ProviderAlias = "stripe",
            MethodAlias = "cards-elements",
            SessionId = "pi_rate_limit",
            SavePaymentMethod = true
        };

        for (var i = 0; i < 30; i++)
        {
            var res = await controller.UpdatePaymentSessionVault(dto);
            res.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status200OK);
        }

        var throttled = await controller.UpdatePaymentSessionVault(dto);
        throttled.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);
        orchestrationMock.Verify(
            s => s.UpdatePaymentSessionVaultAsync(It.IsAny<UpdatePaymentSessionVaultDto>(), It.IsAny<CancellationToken>()),
            Times.Exactly(30));
    }

    private static CheckoutPaymentsApiController CreateController(
        ICheckoutPaymentsOrchestrationService orchestrationService,
        AtomicRateLimiter rateLimiter,
        string ipAddress)
    {
        var controller = new CheckoutPaymentsApiController(
            orchestrationService,
            rateLimiter: rateLimiter);
        SetRemoteIp(controller, ipAddress);
        return controller;
    }

    private static void SetRemoteIp(ControllerBase controller, string ipAddress)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(ipAddress);
        ctx.Request.Headers["X-Requested-With"] = "fetch";
        controller.ControllerContext = new ControllerContext { HttpContext = ctx };
    }
}
