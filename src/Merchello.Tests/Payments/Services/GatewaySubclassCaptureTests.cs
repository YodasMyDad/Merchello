using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Providers.WorldPay;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Services;

/// <summary>A shop on 2.14.2 can inherit from a built-in provider and override how it captures.</summary>
[Collection("Integration Tests")]
public class GatewaySubclassCaptureTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public GatewaySubclassCaptureTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task TheCaptureOfAShopsOwnSubclass_IsStillUsed()
    {
        var provider = new ShopWorldPay(_fixture.GetService<ICurrencyService>());
        CaptureTestDriver.Use(_fixture, provider);
        var (_, payment) = await CaptureTestDriver.AuthorizeAsync(_fixture, 100m);

        var result = await _fixture.GetService<IPaymentService>().CapturePaymentAsync(new CapturePaymentParameters { PaymentId = payment.Id });

        provider.Calls.ShouldBe(1, CaptureTestDriver.Text(result));
    }

    /// <summary>These have the older capture too, but only to pass it on. With it a lost answer could be captured twice.</summary>
    [Fact]
    public void ABuiltInProvider_UsesItsOwnSafeCapture()
    {
        var providers = typeof(IPaymentCaptureProvider).Assembly.GetTypes()
            .Where(type => type is { IsAbstract: false, IsInterface: false } && type.IsAssignableTo(typeof(IPaymentCaptureProvider)))
            .ToList();

        providers.Count.ShouldBe(13);
        providers.Where(OverriddenCapture.IsUsedBy).ShouldBeEmpty();
        OverriddenCapture.IsUsedBy(typeof(ShopWorldPay)).ShouldBeTrue();
        OverriddenCapture.IsUsedBy(typeof(ModernShopWorldPay)).ShouldBeFalse();
        OverriddenCapture.IsUsedBy(typeof(SlowCaptureGateway)).ShouldBeFalse();
    }

    private sealed class ModernShopWorldPay(ICurrencyService currencies)
        : WorldPayPaymentProvider(NullLogger<WorldPayPaymentProvider>.Instance, currencies, new Mock<IHttpClientFactory>().Object), IPaymentCaptureProvider
    {
        public override Task<PaymentCaptureResult> CapturePaymentAsync(string transactionId, decimal? amount = null, string? currencyCode = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(PaymentCaptureResult.Failure("Not used"));

        Task<PaymentCaptureResult> IPaymentCaptureProvider.CapturePaymentAsync(PaymentCaptureRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(PaymentCaptureResult.Successful("mine", request.Amount ?? 100m));
    }

    private sealed class ShopWorldPay(ICurrencyService currencies)
        : WorldPayPaymentProvider(NullLogger<WorldPayPaymentProvider>.Instance, currencies, new Mock<IHttpClientFactory>().Object)
    {
        public int Calls { get; private set; }

        public override Task<PaymentCaptureResult> CapturePaymentAsync(string transactionId, decimal? amount = null, string? currencyCode = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(PaymentCaptureResult.Successful("mine", amount ?? 100m));
        }
    }
}
