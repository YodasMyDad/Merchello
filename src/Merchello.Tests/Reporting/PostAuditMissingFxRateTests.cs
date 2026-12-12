using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Customers.Models;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Reporting.Services;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Subscriptions.Factories;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Reporting;

/// <summary>
/// Post-audit M-04: a missing exchange rate must never be treated as 1:1 across different currencies.
/// Unconvertible amounts are excluded from converted totals and a warning is logged per source currency.
/// </summary>
[Collection("Integration Tests")]
public class PostAuditMissingFxRateTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public PostAuditMissingFxRateTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task M04_AllStoresReporting_MissingJpyRate_ExcludesJpyStoreSalesAndLogsOneWarningPerReport()
    {
        var (storeContext, _, now) = await SeedGbpAndJpyStoreInvoicesAsync();

        var fxCacheMock = new Mock<IExchangeRateCache>();
        fxCacheMock
            .Setup(x => x.GetRateAsync("JPY", "GBP", It.IsAny<CancellationToken>()))
            .ReturnsAsync((decimal?)null);
        var logger = new CapturingLogger<ReportingService>();
        var reportingService = CreateReportingService(storeContext, fxCacheMock.Object, logger);

        using (storeContext.BeginAllStoresScope())
        {
            // £100 GBP-store sale + ¥1,000,000 JPY-store sale with no JPY->GBP rate: never £1,000,100.
            var dashboard = await reportingService.GetDashboardStatsAsync();
            dashboard.RevenueThisMonth.ShouldBe(100m);
            dashboard.OrdersThisMonth.ShouldBe(2);
            var warning = logger.Warnings.ShouldHaveSingleItem();
            warning.ShouldContain("JPY");
            warning.ShouldContain("GBP");
            warning.ShouldContain("1000000");
            logger.Warnings.Clear();

            var breakdown = await reportingService.GetSalesBreakdownAsync(now.AddDays(-1), now.AddDays(1));
            breakdown.GrossSales.ShouldBe(100m);
            breakdown.TotalSales.ShouldBe(100m);
            logger.Warnings.ShouldHaveSingleItem().ShouldContain("JPY");
            logger.Warnings.Clear();

            var timeSeries = await reportingService.GetSalesTimeSeriesWithTotalsAsync(now.AddDays(-1), now.AddDays(1));
            timeSeries.PeriodTotal.ShouldBe(100m);
            logger.Warnings.ShouldHaveSingleItem().ShouldContain("JPY");
            logger.Warnings.Clear();

            // Average order value must not be diluted by (or inflated with) the unconvertible order.
            var averageOrderValue = await reportingService.GetAverageOrderValueTimeSeriesWithTotalsAsync(now.AddDays(-1), now.AddDays(1));
            averageOrderValue.PeriodTotal.ShouldBe(100m);
            logger.Warnings.Clear();

            var summary = await reportingService.GetAnalyticsSummaryAsync(now.AddDays(-1), now.AddDays(1));
            summary.GrossSales.ShouldBe(100m);
            summary.TotalOrders.ShouldBe(2);
            logger.Warnings.ShouldHaveSingleItem().ShouldContain("JPY");
            logger.Warnings.Clear();

            var orderStats = await reportingService.GetOrderStatsAsync();
            orderStats.TotalOutstandingValue.ShouldBe(100m);
            logger.Warnings.ShouldHaveSingleItem().ShouldContain("JPY");
        }
    }

    [Fact]
    public async Task M04_AllStoresReporting_NoExchangeRateCache_NeverAssumesOneToOne()
    {
        var (storeContext, _, now) = await SeedGbpAndJpyStoreInvoicesAsync();
        var logger = new CapturingLogger<ReportingService>();
        var reportingService = CreateReportingService(storeContext, exchangeRateCache: null, logger);

        using (storeContext.BeginAllStoresScope())
        {
            var dashboard = await reportingService.GetDashboardStatsAsync();
            dashboard.RevenueThisMonth.ShouldBe(100m);

            var breakdown = await reportingService.GetSalesBreakdownAsync(now.AddDays(-1), now.AddDays(1));
            breakdown.TotalSales.ShouldBe(100m);
        }

        logger.Warnings.Count.ShouldBe(2);
    }

    [Fact]
    public async Task M04_AllStoresReporting_RatePresent_ConvertsAsBefore()
    {
        var (storeContext, _, now) = await SeedGbpAndJpyStoreInvoicesAsync();

        var fxCacheMock = new Mock<IExchangeRateCache>();
        fxCacheMock
            .Setup(x => x.GetRateAsync("JPY", "GBP", It.IsAny<CancellationToken>()))
            .ReturnsAsync(0.005m);
        var logger = new CapturingLogger<ReportingService>();
        var reportingService = CreateReportingService(storeContext, fxCacheMock.Object, logger);

        using (storeContext.BeginAllStoresScope())
        {
            // £100 + ¥1,000,000 x 0.005 = £5,100
            (await reportingService.GetDashboardStatsAsync()).RevenueThisMonth.ShouldBe(5100m);
            (await reportingService.GetSalesBreakdownAsync(now.AddDays(-1), now.AddDays(1))).TotalSales.ShouldBe(5100m);
            (await reportingService.GetSalesTimeSeriesWithTotalsAsync(now.AddDays(-1), now.AddDays(1))).PeriodTotal.ShouldBe(5100m);
            (await reportingService.GetAnalyticsSummaryAsync(now.AddDays(-1), now.AddDays(1))).GrossSales.ShouldBe(5100m);
            (await reportingService.GetOrderStatsAsync()).TotalOutstandingValue.ShouldBe(5100m);
        }

        logger.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task M04_SingleStoreReporting_ForeignInvoiceWithoutLockedRate_IsExcludedInsteadOfCountedOneToOne()
    {
        // Legacy import shape: ¥10,000 order in a GBP store with no PricingExchangeRate / *InStoreCurrency.
        var builder = _fixture.CreateDataBuilder();
        var now = DateTime.UtcNow;
        var gbpInvoice = CreateInvoice(builder, now, storeId: null, currencyCode: "GBP", storeCurrencyCode: "GBP", amount: 100m, customer: null);
        gbpInvoice.TotalInStoreCurrency = 100m;
        CreateInvoice(builder, now, storeId: null, currencyCode: "JPY", storeCurrencyCode: "GBP", amount: 10000m, customer: null);
        await builder.SaveChangesAsync();

        var logger = new CapturingLogger<ReportingService>();
        var reportingService = CreateReportingService(storeContext: null, exchangeRateCache: null, logger);

        var dashboard = await reportingService.GetDashboardStatsAsync();
        dashboard.RevenueThisMonth.ShouldBe(100m);
        logger.Warnings.ShouldHaveSingleItem().ShouldContain("JPY");
        logger.Warnings.Clear();

        var breakdown = await reportingService.GetSalesBreakdownAsync(now.AddDays(-1), now.AddDays(1));
        breakdown.TotalSales.ShouldBe(100m);

        var orderStats = await reportingService.GetOrderStatsAsync();
        orderStats.TotalOutstandingValue.ShouldBe(100m);
    }

    [Fact]
    public async Task M04_Statements_MissingRate_ExcludeUnconvertibleInvoicesAndLogWarning()
    {
        var (storeContext, customer, _) = await SeedGbpAndJpyStoreInvoicesAsync();

        var fxCacheMock = new Mock<IExchangeRateCache>();
        fxCacheMock
            .Setup(x => x.GetRateAsync("JPY", "GBP", It.IsAny<CancellationToken>()))
            .ReturnsAsync((decimal?)null);
        var logger = new CapturingLogger<StatementService>();
        var statementService = CreateStatementService(storeContext, fxCacheMock.Object, logger);

        using (storeContext.BeginAllStoresScope())
        {
            var balances = await statementService.GetOutstandingBalancesAsync([customer.Id]);
            balances[customer.Id].TotalOutstanding.ShouldBe(100m);
            balances[customer.Id].CurrencyCode.ShouldBe("GBP");
            logger.Warnings.ShouldHaveSingleItem().ShouldContain("JPY");
            logger.Warnings.Clear();

            var statement = await statementService.GetStatementDataAsync(new GenerateStatementParameters
            {
                CustomerId = customer.Id
            });
            statement.CurrencyCode.ShouldBe("GBP");
            statement.ClosingBalance.ShouldBe(100m);
            statement.Aging.Total.ShouldBe(100m);
            statement.Lines.ShouldAllBe(l => l.Debit != 1000000m);
            logger.Warnings.ShouldHaveSingleItem().ShouldContain("JPY");
        }

        // No exchange-rate cache at all (optional constructor dependency) must behave the same, never 1:1.
        var statementServiceWithoutCache = CreateStatementService(storeContext, exchangeRateCache: null, new CapturingLogger<StatementService>());
        using (storeContext.BeginAllStoresScope())
        {
            var balances = await statementServiceWithoutCache.GetOutstandingBalancesAsync([customer.Id]);
            balances[customer.Id].TotalOutstanding.ShouldBe(100m);
        }
    }

    [Fact]
    public async Task M04_Statements_RatePresent_ConvertsAsBefore()
    {
        var (storeContext, customer, _) = await SeedGbpAndJpyStoreInvoicesAsync();

        var fxCacheMock = new Mock<IExchangeRateCache>();
        fxCacheMock
            .Setup(x => x.GetRateAsync("JPY", "GBP", It.IsAny<CancellationToken>()))
            .ReturnsAsync(0.005m);
        var logger = new CapturingLogger<StatementService>();
        var statementService = CreateStatementService(storeContext, fxCacheMock.Object, logger);

        using (storeContext.BeginAllStoresScope())
        {
            var balances = await statementService.GetOutstandingBalancesAsync([customer.Id]);
            balances[customer.Id].TotalOutstanding.ShouldBe(5100m);

            var statement = await statementService.GetStatementDataAsync(new GenerateStatementParameters
            {
                CustomerId = customer.Id
            });
            statement.ClosingBalance.ShouldBe(5100m);
            statement.Aging.Total.ShouldBe(5100m);
        }

        logger.Warnings.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false, 100)]
    [InlineData(true, 167)]
    public async Task M04_SubscriptionMetrics_MissingRateExcludesForeignStoreMrr_RatePresentConverts(
        bool ratePresent,
        int expectedMrr)
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        var storeBResult = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Japan Store",
            StoreKey = "jp-store-mrr",
            StoreCurrencyCode = "JPY"
        });
        storeBResult.Success.ShouldBeTrue();
        var storeB = storeBResult.ResultObject!;
        var storeA = (await multiStoreService.GetDefaultStoreAsync())!;

        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(email: "mrr-buyer@test.com");
        var root = builder.CreateProductRoot("Subscription Product");
        var variant = builder.CreateProduct("Subscription Variant", root);
        await builder.SaveChangesAsync();

        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                // Store A (USD): $100/month. Store B (JPY): ¥10,000/month.
                db.Subscriptions.Add(CreateSubscription(storeA.Id, customer.Id, variant.Id, "sub_post_audit_us", 100m, "USD"));
                db.Subscriptions.Add(CreateSubscription(storeB.Id, customer.Id, variant.Id, "sub_post_audit_jp", 10000m, "JPY"));
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        var fxCacheMock = new Mock<IExchangeRateCache>();
        fxCacheMock
            .Setup(x => x.GetRateAsync("JPY", "USD", It.IsAny<CancellationToken>()))
            .ReturnsAsync(ratePresent ? 0.0067m : (decimal?)null);
        var logger = new CapturingLogger<SubscriptionService>();

        var subscriptionService = new SubscriptionService(
            scopeProvider,
            _fixture.GetService<SubscriptionFactory>(),
            _fixture.GetService<InvoiceFactory>(),
            _fixture.GetService<PaymentFactory>(),
            _fixture.GetService<IPaymentProviderManager>(),
            _fixture.GetService<ICurrencyService>(),
            fxCacheMock.Object,
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            logger,
            storeSettingsService: null,
            storeContext: storeContext);

        using (storeContext.BeginAllStoresScope())
        {
            var metrics = await subscriptionService.GetMetricsAsync();

            // Rate missing: $100 only (never $10,100). Rate 0.0067: $100 + $67 = $167.
            metrics.StoreCurrencyCode.ShouldBe("USD");
            metrics.MonthlyRecurringRevenueInStoreCurrency.ShouldBe((decimal)expectedMrr);
            metrics.ActiveCount.ShouldBe(2);
        }

        if (ratePresent)
        {
            logger.Warnings.ShouldBeEmpty();
        }
        else
        {
            var warning = logger.Warnings.ShouldHaveSingleItem();
            warning.ShouldContain("JPY");
            warning.ShouldContain("10000");
        }
    }

    private async Task<(IStoreContext StoreContext, Customer Customer, DateTime Now)> SeedGbpAndJpyStoreInvoicesAsync()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();

        var storeBResult = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Japan Store",
            StoreKey = $"jp-store-{Guid.NewGuid():N}"[..20],
            StoreCurrencyCode = "JPY"
        });
        storeBResult.Success.ShouldBeTrue();
        var storeB = storeBResult.ResultObject!;
        var storeA = (await multiStoreService.GetDefaultStoreAsync())!;

        var now = DateTime.UtcNow;
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(email: "fx-buyer@test.com", firstName: "Fx", lastName: "Buyer");

        // GBP store: £100 unpaid invoice.
        var gbpInvoice = CreateInvoice(builder, now, storeA.Id, "GBP", "GBP", 100m, customer);
        gbpInvoice.SubTotalInStoreCurrency = 100m;
        gbpInvoice.TaxInStoreCurrency = 0m;
        gbpInvoice.TotalInStoreCurrency = 100m;

        // JPY store: ¥1,000,000 unpaid invoice (locked store-currency amounts are JPY).
        var jpyInvoice = CreateInvoice(builder, now, storeB.Id, "JPY", "JPY", 1000000m, customer);
        jpyInvoice.SubTotalInStoreCurrency = 1000000m;
        jpyInvoice.TaxInStoreCurrency = 0m;
        jpyInvoice.TotalInStoreCurrency = 1000000m;

        await builder.SaveChangesAsync();
        return (storeContext, customer, now);
    }

    private static Invoice CreateInvoice(
        TestDataBuilder builder,
        DateTime createdUtc,
        Guid? storeId,
        string currencyCode,
        string storeCurrencyCode,
        decimal amount,
        Customer? customer)
    {
        var invoice = builder.CreateInvoice(
            customerEmail: customer == null ? $"fx-{Guid.NewGuid():N}@test.com" : null,
            total: amount,
            customer: customer);
        invoice.StoreId = storeId;
        invoice.DateCreated = createdUtc;
        invoice.CurrencyCode = currencyCode;
        invoice.StoreCurrencyCode = storeCurrencyCode;
        invoice.SubTotal = amount;
        invoice.AdjustedSubTotal = amount;
        invoice.Tax = 0m;
        invoice.Total = amount;
        return invoice;
    }

    private static Subscription CreateSubscription(
        Guid storeId,
        Guid customerId,
        Guid productId,
        string providerSubscriptionId,
        decimal amount,
        string currencyCode) =>
        new()
        {
            StoreId = storeId,
            CustomerId = customerId,
            ProductId = productId,
            PlanName = $"{currencyCode} Plan",
            PaymentProviderAlias = "stripe",
            ProviderSubscriptionId = providerSubscriptionId,
            Status = SubscriptionStatus.Active,
            BillingInterval = BillingInterval.Monthly,
            BillingIntervalCount = 1,
            Quantity = 1,
            Amount = amount,
            AmountInStoreCurrency = amount,
            CurrencyCode = currencyCode
        };

    private ReportingService CreateReportingService(
        IStoreContext? storeContext,
        IExchangeRateCache? exchangeRateCache,
        ILogger<ReportingService> logger) =>
        new(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IPaymentService>(),
            _fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "GBP" }),
            storeSettingsService: null,
            storeContext: storeContext,
            exchangeRateCache: exchangeRateCache,
            logger: logger);

    private StatementService CreateStatementService(
        IStoreContext? storeContext,
        IExchangeRateCache? exchangeRateCache,
        ILogger<StatementService> logger) =>
        new(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IPaymentService>(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<IPdfService>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "GBP" }),
            storeSettingsService: null,
            storeContext: storeContext,
            exchangeRateCache: exchangeRateCache,
            logger: logger);

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}
