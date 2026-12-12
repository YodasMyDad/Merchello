using Merchello.Core;
using Merchello.Core.Accounting;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Reporting.Services;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Reporting;

/// <summary>
/// Regression tests for Audit Batch B19:
/// - S07-06: Gross VAT double-counting &amp; PaymentFee omission in ReportingService.GetSalesBreakdownAsync
/// - S07-07: Refunded invoices and uncaptured Authorized payments in ReportingService &amp; StatementService
/// - S07-15: Multi-currency reporting/statement/subscription MRR conversion &amp; store-scoped dashboard ProductCount
/// - S07-20: SQL-level unpaid pre-filtering in InvoiceReminderService
/// - S07-21: Store-scoped duplicate alias check in CustomOrderStatusService.UpdateAsync
/// </summary>
[Collection("Integration Tests")]
public class AuditBatchB19ReportingStatementsRemindersTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB19ReportingStatementsRemindersTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task S07_06_SalesBreakdown_GrossPricingAndPaymentFee_DoesNotDoubleCountVatAndMatchesTimeSeries()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("UK Warehouse", "GB");
        var shippingOption = builder.CreateShippingOption("Standard UK", warehouse, fixedCost: 12m);

        var now = DateTime.UtcNow;

        // 1. Gross-priced UK invoice: £120 product (inc 20% VAT -> net £100, VAT £20), COGS £60, free shipping
        var grossOnly = builder.CreateInvoice(customerEmail: "uk1@test.com", total: 120m);
        grossOnly.DateCreated = now;
        grossOnly.CurrencyCode = "GBP";
        grossOnly.StoreCurrencyCode = "GBP";
        grossOnly.PricesIncludeTax = true;
        grossOnly.SubTotal = 120m;
        grossOnly.Discount = 0m;
        grossOnly.Tax = 20m;
        grossOnly.Total = 120m;

        var grossOnlyOrder = builder.CreateOrder(invoice: grossOnly, warehouse: warehouse, shippingOption: shippingOption, status: OrderStatus.Completed);
        grossOnlyOrder.ShippingCost = 0m;
        builder.CreateLineItem(grossOnlyOrder, name: "UK Jacket", quantity: 1, amount: 120m, cost: 60m);

        // 2. Gross-priced UK invoice with £24 gross discount (£96 inc 20% VAT -> net £80, VAT £16),
        //    £12 gross shipping (inc 20% VAT -> net £10, VAT £2), £3 payment fee -> Total £111
        var grossComplex = builder.CreateInvoice(customerEmail: "uk2@test.com", total: 111m);
        grossComplex.DateCreated = now;
        grossComplex.CurrencyCode = "GBP";
        grossComplex.StoreCurrencyCode = "GBP";
        grossComplex.PricesIncludeTax = true;
        grossComplex.SubTotal = 120m;
        grossComplex.Discount = 24m;
        grossComplex.Tax = 18m; // £16 product VAT + £2 shipping VAT
        grossComplex.PaymentFee = 3m;
        grossComplex.Total = 111m; // £96 + £12 + £3
        grossComplex.ExtendedData[Constants.ExtendedDataKeys.EffectiveShippingTaxRate] = 20m;
        grossComplex.ExtendedData[Constants.ExtendedDataKeys.ShippingPricesIncludeTaxOverride] = true; // gross shipping (never assumed by default)

        var grossComplexOrder = builder.CreateOrder(invoice: grossComplex, warehouse: warehouse, shippingOption: shippingOption, status: OrderStatus.Completed);
        grossComplexOrder.ShippingCost = 12m;
        builder.CreateLineItem(grossComplexOrder, name: "UK Boots", quantity: 1, amount: 120m, cost: 40m);

        // 3. Net-priced invoice with £5 payment fee -> SubTotal 50, Tax 10, Fee 5, Total 65
        var netWithFee = builder.CreateInvoice(customerEmail: "net@test.com", total: 65m);
        netWithFee.DateCreated = now;
        netWithFee.CurrencyCode = "GBP";
        netWithFee.StoreCurrencyCode = "GBP";
        netWithFee.PricesIncludeTax = false;
        netWithFee.SubTotal = 50m;
        netWithFee.Discount = 0m;
        netWithFee.Tax = 10m;
        netWithFee.PaymentFee = 5m;
        netWithFee.Total = 65m;

        var netOrder = builder.CreateOrder(invoice: netWithFee, warehouse: warehouse, shippingOption: shippingOption, status: OrderStatus.Completed);
        netOrder.ShippingCost = 0m;
        builder.CreateLineItem(netOrder, name: "Accessory", quantity: 1, amount: 50m, cost: 20m);

        await builder.SaveChangesAsync();

        var reportingService = new ReportingService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IPaymentService>(),
            _fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "GBP" }));

        var breakdown = await reportingService.GetSalesBreakdownAsync(now.AddDays(-1), now.AddDays(1));
        var timeSeries = await reportingService.GetSalesTimeSeriesWithTotalsAsync(now.AddDays(-1), now.AddDays(1));

        // Ex-VAT GrossSales = 100 + 100 + 50 = 250
        // Ex-VAT Discounts = 0 + 20 + 0 = 20
        // NetSales = 250 - 20 = 230
        // Ex-VAT Shipping = 0 + 10 + 0 = 10
        // Taxes = 20 + 18 + 10 = 48
        // PaymentFees = 0 + 3 + 5 = 8
        // TotalSales = 230 + 10 + 8 + 48 = 296 == 120 + 111 + 65 == timeSeries.PeriodTotal
        // TotalCost = 60 + 40 + 20 = 120
        // GrossProfit = 230 - 120 = 110 (not inflated by embedded VAT!)
        breakdown.GrossSales.ShouldBe(250m);
        breakdown.Discounts.ShouldBe(20m);
        breakdown.NetSales.ShouldBe(230m);
        breakdown.ShippingCharges.ShouldBe(10m);
        breakdown.Taxes.ShouldBe(48m);
        breakdown.TotalSales.ShouldBe(296m);
        timeSeries.PeriodTotal.ShouldBe(296m);
        breakdown.TotalCost.ShouldBe(120m);
        breakdown.GrossProfit.ShouldBe(110m);
    }

    [Fact]
    public async Task S07_07_ReportingAndStatements_ExcludeRefundedInvoicesAndExcludeUncapturedAuthorizedPayments()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(email: "ar-buyer@test.com", firstName: "AR", lastName: "Buyer");
        var now = DateTime.UtcNow;

        // 1. Fully paid & fully refunded invoice (NOT unpaid AR)
        var refundedInv = builder.CreateInvoice(total: 100m, customer: customer);
        refundedInv.InvoiceNumber = "INV-B19-REFUNDED";
        refundedInv.DateCreated = now.AddDays(-10);
        refundedInv.DueDate = now.AddDays(-2);
        var p1 = builder.CreatePayment(refundedInv, amount: 100m, currencyCode: "USD");
        p1.PaymentType = PaymentType.Payment;
        p1.CaptureStatus = PaymentCaptureStatus.Captured;
        p1.PaymentSuccess = true;
        var r1 = builder.CreatePayment(refundedInv, amount: -100m, currencyCode: "USD");
        r1.PaymentType = PaymentType.Refund;
        r1.PaymentSuccess = true;

        // 2. Fully paid & partially refunded invoice (NOT unpaid AR)
        var partRefundedInv = builder.CreateInvoice(total: 100m, customer: customer);
        partRefundedInv.InvoiceNumber = "INV-B19-PARTREF";
        partRefundedInv.DateCreated = now.AddDays(-8);
        partRefundedInv.DueDate = now.AddDays(-1);
        var p2 = builder.CreatePayment(partRefundedInv, amount: 100m, currencyCode: "USD");
        p2.PaymentType = PaymentType.Payment;
        p2.CaptureStatus = PaymentCaptureStatus.Captured;
        p2.PaymentSuccess = true;
        var r2 = builder.CreatePayment(partRefundedInv, amount: -30m, currencyCode: "USD");
        r2.PaymentType = PaymentType.PartialRefund;
        r2.PaymentSuccess = true;

        // 3. Uncaptured Authorized payment invoice (MUST still be counted as unpaid AR = $80!)
        var authorizedInv = builder.CreateInvoice(total: 80m, customer: customer);
        authorizedInv.InvoiceNumber = "INV-B19-AUTH";
        authorizedInv.DateCreated = now.AddDays(-5);
        authorizedInv.DueDate = now.AddDays(-1);
        var pAuth = builder.CreatePayment(authorizedInv, amount: 80m, currencyCode: "USD");
        pAuth.PaymentType = PaymentType.Payment;
        pAuth.CaptureStatus = PaymentCaptureStatus.Authorized;
        pAuth.PaymentSuccess = true;

        // 4. Voided payment invoice (MUST still be counted as unpaid AR = $45!)
        var voidedInv = builder.CreateInvoice(total: 45m, customer: customer);
        voidedInv.InvoiceNumber = "INV-B19-VOID";
        voidedInv.DateCreated = now.AddDays(-4);
        voidedInv.DueDate = now.AddDays(5);
        var pVoid = builder.CreatePayment(voidedInv, amount: 45m, currencyCode: "USD");
        pVoid.PaymentType = PaymentType.Payment;
        pVoid.CaptureStatus = PaymentCaptureStatus.Voided;
        pVoid.PaymentSuccess = true;

        await builder.SaveChangesAsync();

        var reportingService = new ReportingService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IPaymentService>(),
            _fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "GBP" })); // builder invoices are GBP-store invoices

        var orderStats = await reportingService.GetOrderStatsAsync();
        orderStats.OutstandingInvoiceCount.ShouldBe(2);
        orderStats.OverdueInvoiceCount.ShouldBe(1);
        orderStats.TotalOutstandingValue.ShouldBe(125m); // 80 + 45

        var statementService = new StatementService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IPaymentService>(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<IPdfService>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }));

        var pagedOutstanding = await statementService.GetOutstandingInvoicesPagedAsync(new OutstandingInvoicesQueryParameters
        {
            CustomerId = customer.Id,
            AccountCustomersOnly = false
        });
        pagedOutstanding.TotalItems.ShouldBe(2);
        pagedOutstanding.Items.Select(i => i.InvoiceNumber).ShouldBe(["INV-B19-AUTH", "INV-B19-VOID"], ignoreOrder: true);

        var statement = await statementService.GetStatementDataAsync(new GenerateStatementParameters
        {
            CustomerId = customer.Id
        });

        // Statement lines must NOT credit uncaptured Authorized or Voided payments, so ClosingBalance == Aging.Total == 125m
        statement.Lines.Where(l => l.Reference is "INV-B19-AUTH" or "INV-B19-VOID" && l.Type == "Payment").ShouldBeEmpty();
        statement.ClosingBalance.ShouldBe(125m);
        statement.Aging.Total.ShouldBe(125m);
    }

    [Fact]
    public async Task S07_15_AllStoresMultiCurrencyReportingStatementsSubscriptions_ConvertsViaFxAndScopesDashboardProducts()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();

        // Create Store B (GBP) — automatically seeds Default Store A (USD)
        var storeBResult = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "UK Store",
            StoreKey = "uk-store-b19",
            StoreCurrencyCode = "GBP"
        });
        storeBResult.Success.ShouldBeTrue();
        var storeB = storeBResult.ResultObject!;
        var storeA = (await multiStoreService.GetDefaultStoreAsync())!;

        var now = DateTime.UtcNow;
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(email: "global-buyer@test.com", firstName: "Global", lastName: "Buyer");

        // Create 3 products globally, assign only 1 to Store B
        var prod1 = builder.CreateProductRoot("Global Product 1");
        var variant1 = builder.CreateProduct("Global Variant 1", prod1);
        var prod2 = builder.CreateProductRoot("Global Product 2");
        var prod3 = builder.CreateProductRoot("UK Assigned Product");
        var variant3 = builder.CreateProduct("UK Assigned Variant", prod3);

        // Store A invoice: $100 USD
        var invUsd = builder.CreateInvoice(total: 100m, customer: customer);
        invUsd.StoreId = storeA.Id;
        invUsd.DateCreated = now;
        invUsd.CurrencyCode = "USD";
        invUsd.StoreCurrencyCode = "USD";
        invUsd.SubTotal = 100m;
        invUsd.Tax = 0m;
        invUsd.Total = 100m;
        invUsd.SubTotalInStoreCurrency = 100m;
        invUsd.TaxInStoreCurrency = 0m;
        invUsd.TotalInStoreCurrency = 100m;

        // Store B invoice: £100 GBP (at 1 GBP = 1.25 USD -> $125 USD)
        var invGbp = builder.CreateInvoice(total: 100m, customer: customer);
        invGbp.StoreId = storeB.Id;
        invGbp.DateCreated = now;
        invGbp.CurrencyCode = "GBP";
        invGbp.StoreCurrencyCode = "GBP";
        invGbp.SubTotal = 100m;
        invGbp.Tax = 0m;
        invGbp.Total = 100m;
        invGbp.SubTotalInStoreCurrency = 100m;
        invGbp.TaxInStoreCurrency = 0m;
        invGbp.TotalInStoreCurrency = 100m;

        // Subscriptions: Store A $100/mo USD + Store B £100/mo GBP -> $225/mo USD
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        await builder.SaveChangesAsync();

        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                var trackedStoreB = await db.MerchelloStores.FindAsync(storeB.Id);
                trackedStoreB!.RestrictCatalogToAssignedProducts = true;

                db.MerchelloStoreProducts.Add(new MerchelloStoreProduct
                {
                    StoreId = storeB.Id,
                    ProductRootId = prod3.Id
                });

                db.Subscriptions.Add(new Subscription
                {
                    StoreId = storeA.Id,
                    CustomerId = customer.Id,
                    ProductId = variant1.Id,
                    PlanName = "US Plan",
                    PaymentProviderAlias = "stripe",
                    ProviderSubscriptionId = "sub_b19_us_1",
                    Status = SubscriptionStatus.Active,
                    BillingInterval = BillingInterval.Monthly,
                    BillingIntervalCount = 1,
                    Quantity = 1,
                    Amount = 100m,
                    AmountInStoreCurrency = 100m,
                    CurrencyCode = "USD"
                });

                db.Subscriptions.Add(new Subscription
                {
                    StoreId = storeB.Id,
                    CustomerId = customer.Id,
                    ProductId = variant3.Id,
                    PlanName = "UK Plan",
                    PaymentProviderAlias = "stripe",
                    ProviderSubscriptionId = "sub_b19_uk_1",
                    Status = SubscriptionStatus.Active,
                    BillingInterval = BillingInterval.Monthly,
                    BillingIntervalCount = 1,
                    Quantity = 1,
                    Amount = 100m,
                    AmountInStoreCurrency = 100m,
                    CurrencyCode = "GBP"
                });

                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        var fxCacheMock = new Mock<IExchangeRateCache>();
        fxCacheMock
            .Setup(x => x.GetRateAsync("GBP", "USD", It.IsAny<CancellationToken>()))
            .ReturnsAsync(1.25m);

        var reportingService = new ReportingService(
            scopeProvider,
            _fixture.GetService<IPaymentService>(),
            _fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
            storeSettingsService: null,
            storeContext: storeContext,
            exchangeRateCache: fxCacheMock.Object);

        var statementService = new StatementService(
            scopeProvider,
            _fixture.GetService<IPaymentService>(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<IPdfService>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
            storeSettingsService: null,
            storeContext: storeContext,
            exchangeRateCache: fxCacheMock.Object);

        var subscriptionService = new SubscriptionService(
            scopeProvider,
            _fixture.GetService<Merchello.Core.Subscriptions.Factories.SubscriptionFactory>(),
            _fixture.GetService<InvoiceFactory>(),
            _fixture.GetService<PaymentFactory>(),
            _fixture.GetService<Merchello.Core.Payments.Providers.Interfaces.IPaymentProviderManager>(),
            _fixture.GetService<ICurrencyService>(),
            fxCacheMock.Object,
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            NullLogger<SubscriptionService>.Instance,
            storeSettingsService: null,
            storeContext: storeContext);

        // 1. All Stores scope: totals convert GBP -> USD (100 + 125 = 225, never 200)
        using (storeContext.BeginAllStoresScope())
        {
            var dashboard = await reportingService.GetDashboardStatsAsync();
            dashboard.RevenueThisMonth.ShouldBe(225m);
            dashboard.ProductCount.ShouldBe(3);

            var breakdown = await reportingService.GetSalesBreakdownAsync(now.AddDays(-1), now.AddDays(1));
            breakdown.TotalSales.ShouldBe(225m);

            var timeSeries = await reportingService.GetSalesTimeSeriesWithTotalsAsync(now.AddDays(-1), now.AddDays(1));
            timeSeries.PeriodTotal.ShouldBe(225m);

            var summary = await reportingService.GetAnalyticsSummaryAsync(now.AddDays(-1), now.AddDays(1));
            summary.GrossSales.ShouldBe(225m);

            var orderStats = await reportingService.GetOrderStatsAsync();
            orderStats.TotalOutstandingValue.ShouldBe(225m);

            var balances = await statementService.GetOutstandingBalancesAsync([customer.Id]);
            balances[customer.Id].TotalOutstanding.ShouldBe(225m);

            var statement = await statementService.GetStatementDataAsync(new GenerateStatementParameters
            {
                CustomerId = customer.Id
            });
            statement.CurrencyCode.ShouldBe("USD");
            statement.ClosingBalance.ShouldBe(225m);
            statement.Aging.Total.ShouldBe(225m);

            var subMetrics = await subscriptionService.GetMetricsAsync();
            subMetrics.MonthlyRecurringRevenueInStoreCurrency.ShouldBe(225m);
        }

        // 2. Store B restricted catalog scope: ProductCount counts ONLY Store B's 1 assigned product
        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, false))
        {
            var storeBDashboard = await reportingService.GetDashboardStatsAsync();
            storeBDashboard.ProductCount.ShouldBe(1);
        }
    }

    [Fact]
    public async Task S07_20_InvoiceReminderService_PreFiltersPaidAndRefundedInSqlAndIncludesAuthorizedUnpaid()
    {
        var builder = _fixture.CreateDataBuilder();
        var now = DateTime.UtcNow;

        // 1. Historical fully paid invoice with past DueDate (MUST be excluded in SQL before hydration)
        var paidInv = builder.CreateInvoice(customerEmail: "paid@test.com", total: 100m);
        paidInv.InvoiceNumber = "INV-REM-PAID";
        paidInv.DueDate = now.AddDays(-30);
        var paidPayment = builder.CreatePayment(paidInv, amount: 100m, currencyCode: "USD");
        paidPayment.PaymentType = PaymentType.Payment;
        paidPayment.CaptureStatus = PaymentCaptureStatus.Captured;
        paidPayment.PaymentSuccess = true;

        // 2. Fully refunded invoice with past DueDate (MUST be excluded in SQL before hydration)
        var refundedInv = builder.CreateInvoice(customerEmail: "ref@test.com", total: 100m);
        refundedInv.InvoiceNumber = "INV-REM-REFUNDED";
        refundedInv.DueDate = now.AddDays(-20);
        var pRefPaid = builder.CreatePayment(refundedInv, amount: 100m, currencyCode: "USD");
        pRefPaid.PaymentType = PaymentType.Payment;
        pRefPaid.CaptureStatus = PaymentCaptureStatus.Captured;
        pRefPaid.PaymentSuccess = true;
        var pRef = builder.CreatePayment(refundedInv, amount: -100m, currencyCode: "USD");
        pRef.PaymentType = PaymentType.Refund;
        pRef.PaymentSuccess = true;

        // 3. Unpaid due-soon invoice
        var dueSoonInv = builder.CreateInvoice(customerEmail: "soon@test.com", total: 50m);
        dueSoonInv.InvoiceNumber = "INV-REM-SOON";
        dueSoonInv.DueDate = now.AddDays(2);

        // 4. Overdue invoice with ONLY an uncaptured Authorized payment (MUST still receive overdue reminder!)
        var authOverdueInv = builder.CreateInvoice(customerEmail: "auth@test.com", total: 75m);
        authOverdueInv.InvoiceNumber = "INV-REM-AUTH-OVERDUE";
        authOverdueInv.DueDate = now.AddDays(-3);
        var pAuth = builder.CreatePayment(authOverdueInv, amount: 75m, currencyCode: "USD");
        pAuth.PaymentType = PaymentType.Payment;
        pAuth.CaptureStatus = PaymentCaptureStatus.Authorized;
        pAuth.PaymentSuccess = true;

        await builder.SaveChangesAsync();

        var realPaymentService = _fixture.GetService<IPaymentService>();
        var evaluatedTotals = new List<decimal>();
        var spyPaymentService = new Mock<IPaymentService>();
        spyPaymentService
            .Setup(p => p.CalculatePaymentStatus(It.IsAny<CalculatePaymentStatusParameters>()))
            .Returns((CalculatePaymentStatusParameters p) =>
            {
                evaluatedTotals.Add(p.InvoiceTotal);
                return realPaymentService.CalculatePaymentStatus(p);
            });

        var sentDueSoon = new List<string>();
        var sentOverdue = new List<string>();
        var notifierMock = new Mock<IMerchelloNotificationPublisher>();
        notifierMock
            .Setup(n => n.PublishAsync(It.IsAny<InvoiceReminderNotification>(), It.IsAny<CancellationToken>()))
            .Callback<InvoiceReminderNotification, CancellationToken>((n, _) => sentDueSoon.Add(n.Invoice.InvoiceNumber))
            .Returns(Task.CompletedTask);
        notifierMock
            .Setup(n => n.PublishAsync(It.IsAny<InvoiceOverdueNotification>(), It.IsAny<CancellationToken>()))
            .Callback<InvoiceOverdueNotification, CancellationToken>((n, _) => sentOverdue.Add(n.Invoice.InvoiceNumber))
            .Returns(Task.CompletedTask);

        var reminderService = new InvoiceReminderService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            spyPaymentService.Object,
            notifierMock.Object,
            NullLogger<InvoiceReminderService>.Instance);

        var result = await reminderService.ProcessRemindersAsync(new InvoiceReminderSettings
        {
            ReminderDaysBeforeDue = 7,
            OverdueReminderIntervalDays = 7,
            MaxOverdueReminders = 3
        });

        result.DueSoonRemindersSent.ShouldBe(1);
        result.OverdueRemindersSent.ShouldBe(1);
        sentDueSoon.ShouldBe(["INV-REM-SOON"]);
        sentOverdue.ShouldBe(["INV-REM-AUTH-OVERDUE"]);

        // Paid (100m) and Refunded (100m) historical invoices were filtered in SQL and NEVER hydrated/evaluated
        evaluatedTotals.Count.ShouldBe(2);
        evaluatedTotals.ShouldBe([75m, 50m]);
    }

    [Fact]
    public async Task S07_21_CustomOrderStatusUpdate_ScopesDuplicateAliasCheckToOwningStoreInAllStoresMode()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var customStatusService = _fixture.GetService<ICustomOrderStatusService>();

        var storeBResult = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store B Statuses",
            StoreKey = "store-b-statuses"
        });
        storeBResult.Success.ShouldBeTrue();
        var storeB = storeBResult.ResultObject!;
        var storeA = (await multiStoreService.GetDefaultStoreAsync())!;

        CustomOrderStatus statusA1;
        CustomOrderStatus statusA2;
        using (storeContext.BeginScope(storeA.Id, storeA.StoreKey, true))
        {
            statusA1 = (await customStatusService.CreateAsync(new CreateCustomOrderStatusParameters
            {
                Alias = "packing",
                Name = "Packing",
                ColorHex = "#112233",
                MappedOrderStatus = OrderStatus.Processing
            })).ResultObject!;

            statusA2 = (await customStatusService.CreateAsync(new CreateCustomOrderStatusParameters
            {
                Alias = "qa-check",
                Name = "QA Check",
                ColorHex = "#445566",
                MappedOrderStatus = OrderStatus.Processing
            })).ResultObject!;
        }

        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, false))
        {
            var statusB = await customStatusService.CreateAsync(new CreateCustomOrderStatusParameters
            {
                Alias = "awaiting-pickup",
                Name = "Awaiting Pickup",
                ColorHex = "#778899",
                MappedOrderStatus = OrderStatus.Processing
            });
            statusB.Success.ShouldBeTrue();
        }

        // In All Stores mode: updating Store A's statusA1 to Store B's alias ("awaiting-pickup") MUST succeed
        // because alias uniqueness is per-store, while colliding with Store A's "qa-check" MUST fail.
        using (storeContext.BeginAllStoresScope())
        {
            var crossStoreRename = await customStatusService.UpdateAsync(new UpdateCustomOrderStatusParameters
            {
                Id = statusA1.Id,
                Alias = "awaiting-pickup",
                Name = "Awaiting Pickup A",
                ColorHex = "#112233",
                MappedOrderStatus = OrderStatus.Processing
            });
            crossStoreRename.Success.ShouldBeTrue();

            var sameStoreCollision = await customStatusService.UpdateAsync(new UpdateCustomOrderStatusParameters
            {
                Id = statusA1.Id,
                Alias = statusA2.Alias,
                Name = "Duplicate In Store A",
                ColorHex = "#112233",
                MappedOrderStatus = OrderStatus.Processing
            });
            sameStoreCollision.Success.ShouldBeFalse();
        }
    }
}
