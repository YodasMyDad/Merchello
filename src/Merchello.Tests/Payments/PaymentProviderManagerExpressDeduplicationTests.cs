using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Stripe;
using Merchello.Core.Shared.Reflection;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Payments;

[Collection("Integration Tests")]
public class PaymentProviderManagerExpressDeduplicationTests(ServiceTestFixture fixture)
    : IClassFixture<ServiceTestFixture>
{
    private PaymentProviderManager CreateManager(List<PaymentProviderSetting> providerSettings)
    {
        var scopeMock = new Mock<IEfCoreScope<MerchelloDbContext>>();
        scopeMock
            .Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<List<PaymentProviderSetting>>>>()))
            .ReturnsAsync(() => providerSettings.ToList());
        scopeMock.Setup(s => s.Complete()).Returns(true);

        var scopeProviderMock = new Mock<IEFCoreScopeProvider<MerchelloDbContext>>();
        scopeProviderMock
            .Setup(p => p.CreateScope(
                It.IsAny<Umbraco.Cms.Core.Scoping.RepositoryCacheMode>(),
                It.IsAny<bool?>()))
            .Returns(scopeMock.Object);

        var scopeFactory = fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>();
        var extensionManager = fixture.GetService<ExtensionManager>();

        return new PaymentProviderManager(
            extensionManager,
            scopeFactory,
            scopeProviderMock.Object,
            NullLogger<PaymentProviderManager>.Instance);
    }

    private static PaymentProviderSetting CreateSetting(string alias, string displayName, int sortOrder) =>
        new()
        {
            Id = Guid.NewGuid(),
            ProviderAlias = alias,
            DisplayName = displayName,
            IsEnabled = true,
            IsTestMode = true,
            SortOrder = sortOrder
        };

    [Fact]
    public void StripePaymentProvider_HidesUnsupportedRedirectExpressWalletsByDefault()
    {
        var stripe = new StripePaymentProvider(
            fixture.GetService<Merchello.Core.Shared.Services.Interfaces.ICurrencyService>(),
            NullLogger<StripePaymentProvider>.Instance);

        var methods = stripe.GetAvailablePaymentMethods().ToDictionary(m => m.Alias, StringComparer.OrdinalIgnoreCase);

        methods["applepay"].ShowInCheckoutByDefault.ShouldBeTrue();
        methods["googlepay"].ShowInCheckoutByDefault.ShouldBeTrue();
        methods["link"].ShowInCheckoutByDefault.ShouldBeTrue();

        methods["amazonpay"].ShowInCheckoutByDefault.ShouldBeFalse();
        methods["paypal"].ShowInCheckoutByDefault.ShouldBeFalse();
        methods["klarna"].ShowInCheckoutByDefault.ShouldBeFalse();
    }

    [Fact]
    public async Task StripeAndPayPalEnabled_ReturnsBothStripeExpressWalletsAndPayPalTogether()
    {
        await using var manager = CreateManager(
        [
            CreateSetting("stripe", "Stripe", sortOrder: 0),
            CreateSetting("paypal", "PayPal", sortOrder: 1)
        ]);

        var express = (await manager.GetExpressCheckoutMethodsAsync()).ToList();

        express.Select(m => $"{m.ProviderAlias}:{m.MethodAlias}").ShouldBe(
        [
            "stripe:applepay",
            "stripe:googlepay",
            "stripe:link",
            "paypal:paypal"
        ]);

        var preview = await manager.GetCheckoutPreviewAsync();
        preview.ExpressMethods.Select(m => $"{m.ProviderAlias}:{m.MethodAlias}").ShouldBe(
        [
            "stripe:applepay",
            "stripe:googlepay",
            "stripe:link",
            "paypal:paypal"
        ]);
        preview.HiddenMethods.Any(m =>
            string.Equals(m.ProviderAlias, "paypal", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(m.MethodAlias, "paypal", StringComparison.OrdinalIgnoreCase))
            .ShouldBeFalse();
        preview.StandardMethods.Any(m =>
            string.Equals(m.ProviderAlias, "paypal", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(m.MethodAlias, "paylater", StringComparison.OrdinalIgnoreCase))
            .ShouldBeTrue();
    }

    [Fact]
    public async Task PayPalBeforeStripe_PreservesProviderOrderAndShowsBothInExpressCheckout()
    {
        await using var manager = CreateManager(
        [
            CreateSetting("paypal", "PayPal", sortOrder: 0),
            CreateSetting("stripe", "Stripe", sortOrder: 1)
        ]);

        var express = (await manager.GetExpressCheckoutMethodsAsync()).ToList();

        express.Select(m => $"{m.ProviderAlias}:{m.MethodAlias}").ShouldBe(
        [
            "paypal:paypal",
            "stripe:applepay",
            "stripe:googlepay",
            "stripe:link"
        ]);
    }

    [Fact]
    public async Task StripeAndBraintreeEnabled_DeduplicatesOverlappingWalletTypesByProviderPriority()
    {
        await using var manager = CreateManager(
        [
            CreateSetting("stripe", "Stripe", sortOrder: 0),
            CreateSetting("braintree", "Braintree", sortOrder: 1)
        ]);

        var express = (await manager.GetExpressCheckoutMethodsAsync()).ToList();

        express.Select(m => $"{m.ProviderAlias}:{m.MethodAlias}").ShouldBe(
        [
            "stripe:applepay",
            "stripe:googlepay",
            "stripe:link",
            "braintree:paypal",
            "braintree:venmo"
        ]);

        var preview = await manager.GetCheckoutPreviewAsync();
        preview.ExpressMethods.Select(m => $"{m.ProviderAlias}:{m.MethodAlias}").ShouldBe(
        [
            "stripe:applepay",
            "stripe:googlepay",
            "stripe:link",
            "braintree:paypal",
            "braintree:venmo"
        ]);

        var hiddenBraintreeApplePay = preview.HiddenMethods.Single(m =>
            m.ProviderAlias == "braintree" && m.MethodAlias == "applepay");
        hiddenBraintreeApplePay.IsActive.ShouldBeFalse();
        hiddenBraintreeApplePay.OutrankedBy.ShouldBe("Stripe");

        var hiddenBraintreeGooglePay = preview.HiddenMethods.Single(m =>
            m.ProviderAlias == "braintree" && m.MethodAlias == "googlepay");
        hiddenBraintreeGooglePay.IsActive.ShouldBeFalse();
        hiddenBraintreeGooglePay.OutrankedBy.ShouldBe("Stripe");
    }

    [Fact]
    public async Task PayPalBeforeBraintree_PayPalWinsPayPalExpressWhileBraintreeKeepsOtherWallets()
    {
        await using var manager = CreateManager(
        [
            CreateSetting("paypal", "PayPal", sortOrder: 0),
            CreateSetting("braintree", "Braintree", sortOrder: 1)
        ]);

        var express = (await manager.GetExpressCheckoutMethodsAsync()).ToList();

        express.Select(m => $"{m.ProviderAlias}:{m.MethodAlias}").ShouldBe(
        [
            "paypal:paypal",
            "braintree:applepay",
            "braintree:googlepay",
            "braintree:venmo"
        ]);

        var preview = await manager.GetCheckoutPreviewAsync();
        var hiddenBraintreePayPal = preview.HiddenMethods.Single(m =>
            m.ProviderAlias == "braintree" && m.MethodAlias == "paypal");
        hiddenBraintreePayPal.IsActive.ShouldBeFalse();
        hiddenBraintreePayPal.OutrankedBy.ShouldBe("PayPal");
    }
}
