using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Authorization.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Models.Membership.Permissions;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Security;

[Collection("Integration Tests")]
public class RefundAuthorizationServiceTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public RefundAuthorizationServiceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    private static IUser CreateCappedUser(string capToken)
    {
        var group = new Mock<IReadOnlyUserGroup>();
        group.SetupGet(g => g.Alias).Returns("support");
        group.SetupGet(g => g.Permissions).Returns(new HashSet<string>(
            [MerchelloPermissions.Orders.Read, MerchelloPermissions.Payments.Refund],
            StringComparer.OrdinalIgnoreCase));
        group.SetupGet(g => g.GranularPermissions).Returns(new HashSet<IGranularPermission>
        {
            new MerchelloRefundCapGranularPermission { Permission = capToken }
        });

        var user = new Mock<IUser>();
        user.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        user.SetupGet(u => u.Username).Returns("support-agent");
        user.SetupGet(u => u.AllowedSections).Returns([Constants.Sections.Merchello]);
        user.SetupGet(u => u.Groups).Returns([group.Object]);
        return user.Object;
    }

    private RefundAuthorizationService CreateService(
        MerchelloAuthorizationEnforcementMode mode = MerchelloAuthorizationEnforcementMode.Enforce,
        IExchangeRateCache? exchangeRateCacheOverride = null)
    {
        var authOptions = new MerchelloAuthorizationOptions { EnforcementMode = mode };
        var monitor = new Mock<IOptionsMonitor<MerchelloAuthorizationOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(authOptions);

        var evaluator = new MerchelloPermissionEvaluator(monitor.Object);
        return new RefundAuthorizationService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            evaluator,
            _fixture.GetService<ICurrencyService>(),
            exchangeRateCacheOverride ?? _fixture.GetService<IExchangeRateCache>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            monitor.Object,
            _fixture.GetService<ILogger<RefundAuthorizationService>>());
    }

    private async Task<(Invoice Invoice, Payment Payment)> SeedInvoiceWithPaymentAsync(
        string currencyCode,
        decimal paymentAmount,
        decimal? amountInStoreCurrency = null,
        decimal? pricingExchangeRate = null,
        decimal existingRefundAmount = 0m,
        decimal? existingRefundStoreAmount = null)
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("buyer@example.com");
        var invoice = builder.CreateInvoice(
            customerEmail: customer.Email,
            total: paymentAmount,
            customer: customer);
        invoice.CurrencyCode = currencyCode;
        invoice.StoreCurrencyCode = "USD";
        invoice.PricingExchangeRate = pricingExchangeRate;

        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Amount = paymentAmount,
            CurrencyCode = currencyCode,
            AmountInStoreCurrency = amountInStoreCurrency,
            PaymentType = PaymentType.Payment,
            PaymentSuccess = true,
            TransactionId = $"tx-{Guid.NewGuid():N}",
            DateCreated = DateTime.UtcNow
        };
        invoice.Payments ??= [];
        invoice.Payments.Add(payment);

        if (existingRefundAmount > 0)
        {
            var refund = new Payment
            {
                Id = Guid.NewGuid(),
                InvoiceId = invoice.Id,
                ParentPaymentId = payment.Id,
                Amount = -existingRefundAmount,
                CurrencyCode = currencyCode,
                AmountInStoreCurrency = existingRefundStoreAmount.HasValue ? -existingRefundStoreAmount.Value : null,
                PaymentType = PaymentType.PartialRefund,
                PaymentSuccess = true,
                TransactionId = $"ref-{Guid.NewGuid():N}",
                DateCreated = DateTime.UtcNow
            };
            invoice.Payments.Add(refund);
        }

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return (invoice, payment);
    }

    [Fact]
    public async Task AuthorizeRefundAsync_SameCurrency_AllowsWithinCapAndBlocksAboveCap()
    {
        var (_, payment) = await SeedInvoiceWithPaymentAsync("USD", 500m, 500m);
        var user = CreateCappedUser("cap:100");
        var service = CreateService();

        var allowed = await service.AuthorizeRefundAsync(new AuthorizeRefundParameters
        {
            User = user,
            PaymentId = payment.Id,
            RequestedAmount = 100m
        });
        allowed.IsAllowed.ShouldBeTrue();
        allowed.RequestedAmountInStoreCurrency.ShouldBe(100m);

        var blocked = await service.AuthorizeRefundAsync(new AuthorizeRefundParameters
        {
            User = user,
            PaymentId = payment.Id,
            RequestedAmount = 100.01m
        });
        blocked.IsAllowed.ShouldBeFalse();
        blocked.AllowedByAuditMode.ShouldBeFalse();
        blocked.DenialReason.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task AuthorizeRefundAsync_MultiCurrency_UsesLockedPricingExchangeRate()
    {
        // PricingExchangeRate = 1.25 (presentment-to-store in Merchello: 1 EUR = 1.25 USD -> store = presentment * 1.25)
        var (_, payment) = await SeedInvoiceWithPaymentAsync(
            currencyCode: "EUR",
            paymentAmount: 200m,
            amountInStoreCurrency: 250m,
            pricingExchangeRate: 1.25m);

        var user = CreateCappedUser("cap:100");
        var service = CreateService();

        // 80 EUR -> 100 USD (allowed at cap 100)
        var allowed = await service.AuthorizeRefundAsync(new AuthorizeRefundParameters
        {
            User = user,
            PaymentId = payment.Id,
            RequestedAmount = 80m
        });
        allowed.IsAllowed.ShouldBeTrue();
        allowed.RequestedAmountInStoreCurrency.ShouldBe(100m);

        // 90 EUR -> 112.50 USD (blocked above cap 100)
        var blocked = await service.AuthorizeRefundAsync(new AuthorizeRefundParameters
        {
            User = user,
            PaymentId = payment.Id,
            RequestedAmount = 90m
        });
        blocked.IsAllowed.ShouldBeFalse();
        blocked.RequestedAmountInStoreCurrency.ShouldBe(112.50m);
    }

    [Fact]
    public async Task AuthorizeRefundAsync_PerInvoiceCumulativeCap_PreventsSplitRefundBypass()
    {
        // 70 USD already refunded on invoice; requesting 40 USD more = 110 USD cumulative > 100 USD cap
        var (_, payment) = await SeedInvoiceWithPaymentAsync(
            currencyCode: "USD",
            paymentAmount: 300m,
            amountInStoreCurrency: 300m,
            existingRefundAmount: 70m,
            existingRefundStoreAmount: 70m);

        var user = CreateCappedUser("cap:100|invoice");
        var service = CreateService();

        var blocked = await service.AuthorizeRefundAsync(new AuthorizeRefundParameters
        {
            User = user,
            PaymentId = payment.Id,
            RequestedAmount = 40m
        });

        blocked.IsAllowed.ShouldBeFalse();
        blocked.EffectiveCap.EnforcePerInvoiceCumulative.ShouldBeTrue();
        blocked.ExistingRefundedInStoreCurrency.ShouldBe(70m);
        blocked.DenialReason!.ShouldContain("cumulative");
    }

    [Fact]
    public async Task AuthorizeRefundAsync_FailsClosed_WhenForeignCurrencyCannotBeConverted()
    {
        var (_, payment) = await SeedInvoiceWithPaymentAsync(
            currencyCode: "JPY",
            paymentAmount: 10000m,
            amountInStoreCurrency: null,
            pricingExchangeRate: null);

        var unavailableRates = new Mock<IExchangeRateCache>();
        unavailableRates
            .Setup(x => x.GetRateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((decimal?)null);

        var user = CreateCappedUser("cap:100");
        var service = CreateService(exchangeRateCacheOverride: unavailableRates.Object);

        var decision = await service.AuthorizeRefundAsync(new AuthorizeRefundParameters
        {
            User = user,
            PaymentId = payment.Id,
            RequestedAmount = 1000m
        });

        decision.IsAllowed.ShouldBeFalse();
        decision.DenialReason!.ShouldContain("convert");
    }

    [Fact]
    public async Task AuthorizeRefundAsync_AuditOnlyMode_AllowsOverCapRequest()
    {
        var (_, payment) = await SeedInvoiceWithPaymentAsync("USD", 500m, 500m);
        var user = CreateCappedUser("cap:50");
        var service = CreateService(MerchelloAuthorizationEnforcementMode.AuditOnly);

        var decision = await service.AuthorizeRefundAsync(new AuthorizeRefundParameters
        {
            User = user,
            PaymentId = payment.Id,
            RequestedAmount = 200m
        });

        decision.IsAllowed.ShouldBeTrue();
        decision.AllowedByAuditMode.ShouldBeTrue();
    }
}
