using Merchello.Core;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Notifications.Subscription;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Subscriptions.Factories;
using Merchello.Core.Subscriptions.Handlers;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Providers.Interfaces;
using Merchello.Core.Subscriptions.Providers.Models;
using Merchello.Core.Subscriptions.Services;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Subscriptions;

[Collection("Integration Tests")]
public class SubscriptionTaxAndRenewalCollisionTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public SubscriptionTaxAndRenewalCollisionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    // =========================================================================
    // BUG-02: Net-priced subscription tax provisioning & renewal splitting
    // =========================================================================

    [Fact]
    public async Task CheckoutHandler_NetPricedStore_ProvisionsTaxInclusiveUnitAmountAndMarksExtendedData()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("UK Warehouse", "GB");
        var taxGroup = data.CreateTaxGroup("UK Standard VAT", 20m);
        var root = data.CreateProductRoot("Monthly Plan", taxGroup);
        root.IsSubscriptionProduct = true;
        root.SubscriptionBillingInterval = BillingInterval.Monthly;
        root.SubscriptionBillingIntervalCount = 1;
        var product = data.CreateProduct("Monthly Plan Standard", root, price: 10m);
        var customer = data.CreateCustomer($"net-sub-{Guid.NewGuid():N}@example.com", "Ada", "Lovelace");

        var invoice = data.CreateInvoice(customer.Email, total: 12m, customer: customer);
        invoice.CurrencyCode = "GBP";
        invoice.StoreCurrencyCode = "GBP";
        invoice.PricesIncludeTax = false;
        invoice.SubTotal = 10m;
        invoice.AdjustedSubTotal = 10m;
        invoice.Tax = 2m;
        invoice.Total = 12m;

        var order = data.CreateOrder(invoice, warehouse);
        var lineItem = data.CreateLineItem(order, product, name: "Monthly Plan Standard", quantity: 1, amount: 10m);
        lineItem.Amount = 10m;
        lineItem.IsTaxable = true;
        lineItem.TaxRate = 20m;
        lineItem.TaxGroupId = taxGroup.Id;
        lineItem.ExtendedData[Constants.ExtendedDataKeys.IsSubscription] = true;
        lineItem.ExtendedData[Constants.ExtendedDataKeys.SubscriptionBillingInterval] = BillingInterval.Monthly.ToString();
        lineItem.ExtendedData[Constants.ExtendedDataKeys.SubscriptionBillingIntervalCount] = 1;

        var payment = data.CreatePayment(invoice, amount: 12m, currencyCode: "GBP");
        payment.PaymentProviderAlias = "stripe";

        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        CreateProviderSubscriptionRequest? capturedProviderRequest = null;
        var providerManagerMock = CreateMockSubscriptionProviderManager(
            "stripe",
            req =>
            {
                capturedProviderRequest = req;
                return ProviderSubscriptionResult.Succeeded("sub_stripe_net_001", providerCustomerId: "cus_001");
            });

        var subService = CreateSubscriptionService(
            pricesIncludeTax: false,
            storeCurrencyCode: "GBP",
            defaultShippingCountry: "GB",
            paymentProviderManager: providerManagerMock.Object);

        var handler = new SubscriptionCheckoutHandler(
            _fixture.GetService<IInvoiceService>(),
            subService,
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            NullLogger<SubscriptionCheckoutHandler>.Instance,
            savedPaymentMethodService: null,
            currencyService: _fixture.GetService<ICurrencyService>());

        await handler.HandleAsync(new PaymentCreatedNotification(payment), CancellationToken.None);

        capturedProviderRequest.ShouldNotBeNull();
        capturedProviderRequest.UnitAmount.ShouldBe(12m);
        capturedProviderRequest.Quantity.ShouldBe(1);
        capturedProviderRequest.CurrencyCode.ShouldBe("GBP");

        using var verifyDb = _fixture.CreateDbContext();
        var persisted = await verifyDb.Subscriptions.AsNoTracking().SingleAsync();
        persisted.ProviderSubscriptionId.ShouldBe("sub_stripe_net_001");
        persisted.Amount.ShouldBe(12m);
        persisted.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.SubscriptionTaxIncludedInRenewal).ShouldBeTrue();
        persisted.ExtendedData[Constants.ExtendedDataKeys.SubscriptionTaxIncludedInRenewal].UnwrapJsonElement().ShouldBe(true);
    }

    [Fact]
    public async Task RenewalWebhook_NetPricedStore_WithTaxIncludedFlag_SplitsNetAndTaxAndMatchesRecalculation()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("UK Warehouse", "GB");
        var taxGroup = data.CreateTaxGroup("UK Standard VAT", 20m);
        var root = data.CreateProductRoot("Monthly Plan", taxGroup);
        root.IsSubscriptionProduct = true;
        var product = data.CreateProduct("Monthly Plan Standard", root, price: 10m);
        var customer = data.CreateCustomer($"net-renew-{Guid.NewGuid():N}@example.com", "Grace", "Hopper");

        var initialInvoice = data.CreateInvoice(customer.Email, total: 12m, customer: customer);
        initialInvoice.CurrencyCode = "GBP";
        initialInvoice.StoreCurrencyCode = "GBP";
        initialInvoice.PricesIncludeTax = false;
        initialInvoice.SubTotal = 10m;
        initialInvoice.AdjustedSubTotal = 10m;
        initialInvoice.Tax = 2m;
        initialInvoice.Total = 12m;

        var order = data.CreateOrder(initialInvoice, warehouse);
        var lineItem = data.CreateLineItem(order, product, name: "Monthly Plan Standard", quantity: 1, amount: 10m);
        lineItem.Amount = 10m;
        lineItem.IsTaxable = true;
        lineItem.TaxRate = 20m;
        lineItem.TaxGroupId = taxGroup.Id;
        lineItem.ExtendedData[Constants.ExtendedDataKeys.IsSubscription] = true;

        var payment = data.CreatePayment(initialInvoice, amount: 12m, currencyCode: "GBP");
        payment.PaymentProviderAlias = "stripe";

        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var providerManagerMock = CreateMockSubscriptionProviderManager(
            "stripe",
            _ => ProviderSubscriptionResult.Succeeded("sub_stripe_net_renew_1"));

        var subService = CreateSubscriptionService(
            pricesIncludeTax: false,
            storeCurrencyCode: "GBP",
            defaultShippingCountry: "GB",
            paymentProviderManager: providerManagerMock.Object);

        var handler = new SubscriptionCheckoutHandler(
            _fixture.GetService<IInvoiceService>(),
            subService,
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            NullLogger<SubscriptionCheckoutHandler>.Instance,
            savedPaymentMethodService: null,
            currencyService: _fixture.GetService<ICurrencyService>());

        await handler.HandleAsync(new PaymentCreatedNotification(payment), CancellationToken.None);

        var renewalResult = await subService.ProcessRenewalWebhookAsync(
            "stripe",
            new SubscriptionWebhookData
            {
                ProviderSubscriptionId = "sub_stripe_net_renew_1",
                ProviderInvoiceId = "in_net_001",
                Amount = 12m,
                CurrencyCode = "GBP",
                Quantity = 1,
                CurrentPeriodStartUtc = DateTime.UtcNow,
                CurrentPeriodEndUtc = DateTime.UtcNow.AddMonths(1)
            },
            transactionId: "ch_net_001");

        renewalResult.Success.ShouldBeTrue(string.Join("; ", renewalResult.Messages.Select(m => m.Message)));

        using var verifyDb = _fixture.CreateDbContext();
        var subInv = await verifyDb.SubscriptionInvoices
            .AsNoTracking()
            .SingleAsync(si => si.ProviderInvoiceId == "in_net_001");

        var renewalInvoice = await verifyDb.Invoices
            .AsNoTracking()
            .Include(i => i.Orders)!
                .ThenInclude(o => o.LineItems)
            .Include(i => i.Payments)
            .AsSplitQuery()
            .SingleAsync(i => i.Id == subInv.InvoiceId);

        renewalInvoice.PricesIncludeTax.ShouldBeFalse();
        renewalInvoice.SubTotal.ShouldBe(10m);
        renewalInvoice.AdjustedSubTotal.ShouldBe(10m);
        renewalInvoice.Tax.ShouldBe(2m);
        renewalInvoice.Total.ShouldBe(12m);
        renewalInvoice.SubTotalInStoreCurrency.ShouldBe(10m);
        renewalInvoice.TaxInStoreCurrency.ShouldBe(2m);
        renewalInvoice.TotalInStoreCurrency.ShouldBe(12m);

        var renewalLine = renewalInvoice.Orders!.Single().LineItems!.Single();
        renewalLine.Amount.ShouldBe(10m);
        renewalLine.AmountInStoreCurrency.ShouldBe(10m);
        renewalLine.IsTaxable.ShouldBeTrue();
        renewalLine.TaxRate.ShouldBe(20m);
        renewalLine.TaxGroupId.ShouldBe(taxGroup.Id);

        renewalInvoice.Payments!.Single().Amount.ShouldBe(12m);

        // Verify recalculation produces the exact same SubTotal, Tax, and Total (self-consistent invoice)
        var lineItemService = _fixture.GetService<ILineItemService>();
        var recalc = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = [renewalLine],
            ShippingAmount = 0m,
            CurrencyCode = "GBP",
            IsShippingTaxable = false,
            PricesIncludeTax = false
        });
        recalc.SubTotal.ShouldBe(10m);
        recalc.Tax.ShouldBe(2m);
        recalc.Total.ShouldBe(12m);
    }

    [Fact]
    public async Task RenewalWebhook_NetPricedStore_LegacySubscriptionWithoutFlag_DoesNotRetroactivelyStripTax()
    {
        var data = _fixture.CreateDataBuilder();
        data.CreateWarehouse("UK Warehouse", "GB");
        var taxGroup = data.CreateTaxGroup("UK Standard VAT", 20m);
        var root = data.CreateProductRoot("Legacy Plan", taxGroup);
        var product = data.CreateProduct("Legacy Monthly", root, price: 10m);
        var customer = data.CreateCustomer($"legacy-net-{Guid.NewGuid():N}@example.com", "Alan", "Turing");
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var subService = CreateSubscriptionService(
            pricesIncludeTax: false,
            storeCurrencyCode: "GBP",
            defaultShippingCountry: "GB");

        // Directly created net subscription with no TaxIncludedInRenewalAmount simulates a live pre-fix net subscription
        var created = (await subService.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customer.Id,
            ProductId = product.Id,
            PaymentProviderAlias = "manual",
            PlanName = "Legacy Monthly",
            UnitAmount = 10m,
            CurrencyCode = "GBP",
            Quantity = 1
        })).ResultObject!;

        created.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.SubscriptionTaxIncludedInRenewal).ShouldBeFalse();

        var renewalResult = await subService.ProcessRenewalWebhookAsync(
            "manual",
            new SubscriptionWebhookData
            {
                ProviderSubscriptionId = created.ProviderSubscriptionId,
                ProviderInvoiceId = "in_legacy_001",
                Amount = 10m,
                CurrencyCode = "GBP",
                Quantity = 1
            },
            transactionId: "ch_legacy_001");

        renewalResult.Success.ShouldBeTrue(string.Join("; ", renewalResult.Messages.Select(m => m.Message)));

        using var verifyDb = _fixture.CreateDbContext();
        var subInv = await verifyDb.SubscriptionInvoices
            .AsNoTracking()
            .SingleAsync(si => si.ProviderInvoiceId == "in_legacy_001");

        var renewalInvoice = await verifyDb.Invoices
            .AsNoTracking()
            .Include(i => i.Orders)!
                .ThenInclude(o => o.LineItems)
            .AsSplitQuery()
            .SingleAsync(i => i.Id == subInv.InvoiceId);

        renewalInvoice.PricesIncludeTax.ShouldBeFalse();
        renewalInvoice.SubTotal.ShouldBe(10m);
        renewalInvoice.Tax.ShouldBe(0m);
        renewalInvoice.Total.ShouldBe(10m);
        renewalInvoice.TaxInStoreCurrency.ShouldBe(0m);

        // Renewal line must NOT be flagged taxable when tax was not collected, preventing phantom unpaid tax on edit/recalc
        var renewalLine = renewalInvoice.Orders!.Single().LineItems!.Single();
        renewalLine.Amount.ShouldBe(10m);
        renewalLine.IsTaxable.ShouldBeFalse();
        renewalLine.TaxRate.ShouldBe(0m);

        var lineItemService = _fixture.GetService<ILineItemService>();
        var recalc = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = [renewalLine],
            ShippingAmount = 0m,
            CurrencyCode = "GBP",
            IsShippingTaxable = false,
            PricesIncludeTax = false
        });
        recalc.Tax.ShouldBe(0m);
        recalc.Total.ShouldBe(10m);
    }

    [Fact]
    public async Task CheckoutAndRenewal_GrossPricedStore_PreservesGrossAmountAndEmbeddedVat()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("UK Warehouse", "GB");
        var taxGroup = data.CreateTaxGroup("UK Standard VAT", 20m);
        var root = data.CreateProductRoot("Gross Plan", taxGroup);
        root.IsSubscriptionProduct = true;
        var product = data.CreateProduct("Gross Monthly", root, price: 12m);
        var customer = data.CreateCustomer($"gross-sub-{Guid.NewGuid():N}@example.com", "Katherine", "Johnson");

        var initialInvoice = data.CreateInvoice(customer.Email, total: 12m, customer: customer);
        initialInvoice.CurrencyCode = "GBP";
        initialInvoice.StoreCurrencyCode = "GBP";
        initialInvoice.PricesIncludeTax = true;
        initialInvoice.SubTotal = 12m;
        initialInvoice.AdjustedSubTotal = 12m;
        initialInvoice.Tax = 2m;
        initialInvoice.Total = 12m;

        var order = data.CreateOrder(initialInvoice, warehouse);
        var lineItem = data.CreateLineItem(order, product, name: "Gross Monthly", quantity: 1, amount: 12m);
        lineItem.Amount = 12m;
        lineItem.IsTaxable = true;
        lineItem.TaxRate = 20m;
        lineItem.TaxGroupId = taxGroup.Id;
        lineItem.ExtendedData[Constants.ExtendedDataKeys.IsSubscription] = true;

        var payment = data.CreatePayment(initialInvoice, amount: 12m, currencyCode: "GBP");
        payment.PaymentProviderAlias = "stripe";

        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        CreateProviderSubscriptionRequest? capturedRequest = null;
        var providerManagerMock = CreateMockSubscriptionProviderManager(
            "stripe",
            req =>
            {
                capturedRequest = req;
                return ProviderSubscriptionResult.Succeeded("sub_stripe_gross_001");
            });

        var subService = CreateSubscriptionService(
            pricesIncludeTax: true,
            storeCurrencyCode: "GBP",
            defaultShippingCountry: "GB",
            paymentProviderManager: providerManagerMock.Object);

        var handler = new SubscriptionCheckoutHandler(
            _fixture.GetService<IInvoiceService>(),
            subService,
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            NullLogger<SubscriptionCheckoutHandler>.Instance,
            savedPaymentMethodService: null,
            currencyService: _fixture.GetService<ICurrencyService>());

        await handler.HandleAsync(new PaymentCreatedNotification(payment), CancellationToken.None);

        // Gross price must NOT be double-taxed
        capturedRequest.ShouldNotBeNull();
        capturedRequest.UnitAmount.ShouldBe(12m);

        var renewalResult = await subService.ProcessRenewalWebhookAsync(
            "stripe",
            new SubscriptionWebhookData
            {
                ProviderSubscriptionId = "sub_stripe_gross_001",
                ProviderInvoiceId = "in_gross_001",
                Amount = 12m,
                CurrencyCode = "GBP",
                Quantity = 1
            },
            transactionId: "ch_gross_001");

        renewalResult.Success.ShouldBeTrue(string.Join("; ", renewalResult.Messages.Select(m => m.Message)));

        using var verifyDb = _fixture.CreateDbContext();
        var subInv = await verifyDb.SubscriptionInvoices
            .AsNoTracking()
            .SingleAsync(si => si.ProviderInvoiceId == "in_gross_001");

        var renewalInvoice = await verifyDb.Invoices
            .AsNoTracking()
            .Include(i => i.Orders)!
                .ThenInclude(o => o.LineItems)
            .AsSplitQuery()
            .SingleAsync(i => i.Id == subInv.InvoiceId);

        renewalInvoice.PricesIncludeTax.ShouldBeTrue();
        renewalInvoice.SubTotal.ShouldBe(12m);
        renewalInvoice.Tax.ShouldBe(2m);
        renewalInvoice.Total.ShouldBe(12m);

        var renewalLine = renewalInvoice.Orders!.Single().LineItems!.Single();
        renewalLine.Amount.ShouldBe(12m);
        renewalLine.IsTaxable.ShouldBeTrue();
        renewalLine.TaxRate.ShouldBe(20m);

        var lineItemService = _fixture.GetService<ILineItemService>();
        var recalc = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = [renewalLine],
            ShippingAmount = 0m,
            CurrencyCode = "GBP",
            IsShippingTaxable = false,
            PricesIncludeTax = true
        });
        recalc.SubTotal.ShouldBe(12m);
        recalc.Tax.ShouldBe(2m);
        recalc.Total.ShouldBe(12m);
    }

    [Theory]
    [InlineData(false, 10)]
    [InlineData(true, 12)]
    public async Task CheckoutAndRenewal_TaxExemptCustomer_ProvisionsNetAndRecordsZeroTax(
        bool pricesIncludeTax,
        decimal initialLineAmount)
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("UK Warehouse", "GB");
        var taxGroup = data.CreateTaxGroup("UK Standard VAT", 20m);
        var root = data.CreateProductRoot("B2B Plan", taxGroup);
        root.IsSubscriptionProduct = true;
        var product = data.CreateProduct("B2B Monthly", root, price: initialLineAmount);
        var customer = data.CreateCustomer($"exempt-{Guid.NewGuid():N}@example.com", "B2B", "Buyer");
        customer.TaxExempt = true;

        var initialInvoice = data.CreateInvoice(customer.Email, total: 10m, customer: customer);
        initialInvoice.CurrencyCode = "GBP";
        initialInvoice.StoreCurrencyCode = "GBP";
        initialInvoice.PricesIncludeTax = pricesIncludeTax;
        initialInvoice.SubTotal = initialLineAmount;
        initialInvoice.AdjustedSubTotal = 10m;
        initialInvoice.Tax = 0m;
        initialInvoice.Total = 10m;
        initialInvoice.ExtendedData[Constants.ExtendedDataKeys.IsTaxExempt] = true;

        var order = data.CreateOrder(initialInvoice, warehouse);
        var lineItem = data.CreateLineItem(order, product, name: "B2B Monthly", quantity: 1, amount: initialLineAmount);
        lineItem.Amount = initialLineAmount;
        lineItem.IsTaxable = true;
        lineItem.TaxRate = 20m;
        lineItem.TaxGroupId = taxGroup.Id;
        lineItem.ExtendedData[Constants.ExtendedDataKeys.IsSubscription] = true;

        var payment = data.CreatePayment(initialInvoice, amount: 10m, currencyCode: "GBP");
        payment.PaymentProviderAlias = "stripe";

        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var subId = $"sub_exempt_{(pricesIncludeTax ? "gross" : "net")}";
        CreateProviderSubscriptionRequest? capturedRequest = null;
        var providerManagerMock = CreateMockSubscriptionProviderManager(
            "stripe",
            req =>
            {
                capturedRequest = req;
                return ProviderSubscriptionResult.Succeeded(subId);
            });

        var subService = CreateSubscriptionService(
            pricesIncludeTax: pricesIncludeTax,
            storeCurrencyCode: "GBP",
            defaultShippingCountry: "GB",
            paymentProviderManager: providerManagerMock.Object);

        var handler = new SubscriptionCheckoutHandler(
            _fixture.GetService<IInvoiceService>(),
            subService,
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            NullLogger<SubscriptionCheckoutHandler>.Instance,
            savedPaymentMethodService: null,
            currencyService: _fixture.GetService<ICurrencyService>());

        await handler.HandleAsync(new PaymentCreatedNotification(payment), CancellationToken.None);

        capturedRequest.ShouldNotBeNull();
        capturedRequest.UnitAmount.ShouldBe(10m);

        var renewalResult = await subService.ProcessRenewalWebhookAsync(
            "stripe",
            new SubscriptionWebhookData
            {
                ProviderSubscriptionId = subId,
                ProviderInvoiceId = $"in_{subId}",
                Amount = 10m,
                CurrencyCode = "GBP",
                Quantity = 1
            },
            transactionId: $"ch_{subId}");

        renewalResult.Success.ShouldBeTrue(string.Join("; ", renewalResult.Messages.Select(m => m.Message)));

        using var verifyDb = _fixture.CreateDbContext();
        var subInv = await verifyDb.SubscriptionInvoices
            .AsNoTracking()
            .SingleAsync(si => si.ProviderInvoiceId == $"in_{subId}");

        var renewalInvoice = await verifyDb.Invoices
            .AsNoTracking()
            .Include(i => i.Orders)!
                .ThenInclude(o => o.LineItems)
            .AsSplitQuery()
            .SingleAsync(i => i.Id == subInv.InvoiceId);

        renewalInvoice.SubTotal.ShouldBe(10m);
        renewalInvoice.Tax.ShouldBe(0m);
        renewalInvoice.Total.ShouldBe(10m);
        renewalInvoice.ExtendedData[Constants.ExtendedDataKeys.IsTaxExempt].UnwrapJsonElement().ShouldBe(true);

        var renewalLine = renewalInvoice.Orders!.Single().LineItems!.Single();
        renewalLine.Amount.ShouldBe(10m);
        renewalLine.IsTaxable.ShouldBeFalse();
        renewalLine.TaxRate.ShouldBe(0m);
    }

    [Fact]
    public async Task RenewalWebhook_NetPricedStore_MultiCurrency_PopulatesConsistentStoreCurrencyFields()
    {
        var data = _fixture.CreateDataBuilder();
        data.CreateWarehouse("UK Warehouse", "GB");
        var taxGroup = data.CreateTaxGroup("UK Standard VAT", 20m);
        var root = data.CreateProductRoot("Multi-Currency Plan", taxGroup);
        var product = data.CreateProduct("Multi-Currency Monthly", root, price: 10m);
        var customer = data.CreateCustomer($"fx-net-{Guid.NewGuid():N}@example.com", "FX", "Subscriber");
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var exchangeRateCacheMock = new Mock<IExchangeRateCache>();
        exchangeRateCacheMock
            .Setup(x => x.GetRateAsync("GBP", "USD", It.IsAny<CancellationToken>()))
            .ReturnsAsync(1.25m);
        exchangeRateCacheMock
            .Setup(x => x.GetRateQuoteAsync("GBP", "USD", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExchangeRateQuote(1.25m, DateTime.UtcNow, "test-fx"));

        var subService = CreateSubscriptionService(
            pricesIncludeTax: false,
            storeCurrencyCode: "USD",
            defaultShippingCountry: "GB",
            exchangeRateCache: exchangeRateCacheMock.Object);

        var created = (await subService.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customer.Id,
            ProductId = product.Id,
            PaymentProviderAlias = "manual",
            PlanName = "Multi-Currency Monthly",
            UnitAmount = 12m,
            CurrencyCode = "GBP",
            Quantity = 1,
            TaxIncludedInRenewalAmount = true
        })).ResultObject!;

        var renewalResult = await subService.ProcessRenewalWebhookAsync(
            "manual",
            new SubscriptionWebhookData
            {
                ProviderSubscriptionId = created.ProviderSubscriptionId,
                ProviderInvoiceId = "in_fx_001",
                Amount = 12m,
                CurrencyCode = "GBP",
                Quantity = 1
            },
            transactionId: "ch_fx_001");

        renewalResult.Success.ShouldBeTrue(string.Join("; ", renewalResult.Messages.Select(m => m.Message)));

        using var verifyDb = _fixture.CreateDbContext();
        var subInv = await verifyDb.SubscriptionInvoices
            .AsNoTracking()
            .SingleAsync(si => si.ProviderInvoiceId == "in_fx_001");

        var renewalInvoice = await verifyDb.Invoices
            .AsNoTracking()
            .Include(i => i.Orders)!
                .ThenInclude(o => o.LineItems)
            .AsSplitQuery()
            .SingleAsync(i => i.Id == subInv.InvoiceId);

        renewalInvoice.CurrencyCode.ShouldBe("GBP");
        renewalInvoice.StoreCurrencyCode.ShouldBe("USD");
        renewalInvoice.PricingExchangeRate.ShouldBe(1.25m);
        renewalInvoice.SubTotal.ShouldBe(10m);
        renewalInvoice.Tax.ShouldBe(2m);
        renewalInvoice.Total.ShouldBe(12m);
        renewalInvoice.SubTotalInStoreCurrency.ShouldBe(12.50m);
        renewalInvoice.TaxInStoreCurrency.ShouldBe(2.50m);
        renewalInvoice.TotalInStoreCurrency.ShouldBe(15.00m);

        var renewalLine = renewalInvoice.Orders!.Single().LineItems!.Single();
        renewalLine.Amount.ShouldBe(10m);
        renewalLine.AmountInStoreCurrency.ShouldBe(12.50m);
        renewalLine.IsTaxable.ShouldBeTrue();
        renewalLine.TaxRate.ShouldBe(20m);
    }

    // =========================================================================
    // ASYNC-01: InvoiceNumber collision retry vs true duplicate verification
    // =========================================================================

    [Fact]
    public async Task RenewalWebhook_InvoiceNumberCollisionOnFirstAttempt_RetriesCreatesRenewalAndAdvancesPeriod()
    {
        var data = _fixture.CreateDataBuilder();
        data.CreateWarehouse("US Warehouse", "US");
        var root = data.CreateProductRoot("Retry Plan");
        var product = data.CreateProduct("Retry Monthly", root, price: 25m);
        var customer = data.CreateCustomer($"collide-{Guid.NewGuid():N}@example.com", "Retry", "Buyer");

        // Pre-seed an existing invoice occupying "INV-COLLIDE-0001"
        var existingInvoice = data.CreateInvoice(customer.Email, total: 50m, customer: customer);
        existingInvoice.InvoiceNumber = "INV-COLLIDE-0001";
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var generatorCalls = 0;
        var generatorMock = new Mock<IInvoiceNumberGenerator>();
        generatorMock
            .Setup(g => g.GenerateNextAsync(
                It.IsAny<MerchelloDbContext>(),
                It.IsAny<InvoiceNumberGenerationContext>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                generatorCalls++;
                return generatorCalls == 1 ? "INV-COLLIDE-0001" : "INV-FRESH-0002";
            });

        var notificationPublisherMock = new Mock<IMerchelloNotificationPublisher>();
        var subService = CreateSubscriptionService(
            pricesIncludeTax: false,
            storeCurrencyCode: "USD",
            defaultShippingCountry: "US",
            invoiceNumberGenerator: generatorMock.Object,
            notificationPublisher: notificationPublisherMock.Object);

        var created = (await subService.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customer.Id,
            ProductId = product.Id,
            PaymentProviderAlias = "stripe",
            PlanName = "Retry Monthly",
            UnitAmount = 25m,
            CurrencyCode = "USD",
            Quantity = 1
        })).ResultObject!;

        var newPeriodStart = DateTime.UtcNow.AddDays(1);
        var newPeriodEnd = newPeriodStart.AddMonths(1);

        var renewalResult = await subService.ProcessRenewalWebhookAsync(
            "stripe",
            new SubscriptionWebhookData
            {
                ProviderSubscriptionId = created.ProviderSubscriptionId,
                ProviderInvoiceId = "in_collide_001",
                Amount = 25m,
                CurrencyCode = "USD",
                CurrentPeriodStartUtc = newPeriodStart,
                CurrentPeriodEndUtc = newPeriodEnd
            },
            transactionId: "ch_collide_001");

        renewalResult.Success.ShouldBeTrue(string.Join("; ", renewalResult.Messages.Select(m => m.Message)));
        generatorCalls.ShouldBe(2);

        using var verifyDb = _fixture.CreateDbContext();
        var subInv = await verifyDb.SubscriptionInvoices
            .AsNoTracking()
            .SingleAsync(si => si.SubscriptionId == created.Id && si.ProviderInvoiceId == "in_collide_001");

        var renewalInvoice = await verifyDb.Invoices
            .AsNoTracking()
            .Include(i => i.Payments)
            .SingleAsync(i => i.Id == subInv.InvoiceId);
        renewalInvoice.InvoiceNumber.ShouldBe("INV-FRESH-0002");
        renewalInvoice.Payments!.ShouldHaveSingleItem().TransactionId.ShouldBe("ch_collide_001");

        var updatedSub = await verifyDb.Subscriptions.AsNoTracking().SingleAsync(s => s.Id == created.Id);
        updatedSub.CurrentPeriodEnd.ShouldNotBeNull();
        updatedSub.CurrentPeriodEnd!.Value.ShouldBe(newPeriodEnd, TimeSpan.FromSeconds(1));

        notificationPublisherMock.Verify(
            p => p.PublishAsync(It.IsAny<SubscriptionRenewedNotification>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task RenewalWebhook_InvoiceNumberCollisionExhaustsRetries_ThrowsInsteadOfTreatingAsDuplicate()
    {
        var data = _fixture.CreateDataBuilder();
        data.CreateWarehouse("US Warehouse", "US");
        var root = data.CreateProductRoot("Exhaust Plan");
        var product = data.CreateProduct("Exhaust Monthly", root, price: 25m);
        var customer = data.CreateCustomer($"exhaust-{Guid.NewGuid():N}@example.com", "Exhaust", "Buyer");

        var existingInvoice = data.CreateInvoice(customer.Email, total: 50m, customer: customer);
        existingInvoice.InvoiceNumber = "INV-ALWAYS-TAKEN";
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var generatorCalls = 0;
        var generatorMock = new Mock<IInvoiceNumberGenerator>();
        generatorMock
            .Setup(g => g.GenerateNextAsync(
                It.IsAny<MerchelloDbContext>(),
                It.IsAny<InvoiceNumberGenerationContext>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                generatorCalls++;
                return "INV-ALWAYS-TAKEN";
            });

        var notificationPublisherMock = new Mock<IMerchelloNotificationPublisher>();
        var subService = CreateSubscriptionService(
            pricesIncludeTax: false,
            storeCurrencyCode: "USD",
            defaultShippingCountry: "US",
            invoiceNumberGenerator: generatorMock.Object,
            notificationPublisher: notificationPublisherMock.Object);

        var created = (await subService.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customer.Id,
            ProductId = product.Id,
            PaymentProviderAlias = "stripe",
            PlanName = "Exhaust Monthly",
            UnitAmount = 25m,
            CurrencyCode = "USD",
            Quantity = 1
        })).ResultObject!;

        await Should.ThrowAsync<DbUpdateException>(() =>
            subService.ProcessRenewalWebhookAsync(
                "stripe",
                new SubscriptionWebhookData
                {
                    ProviderSubscriptionId = created.ProviderSubscriptionId,
                    ProviderInvoiceId = "in_exhaust_001",
                    Amount = 25m,
                    CurrencyCode = "USD"
                },
                transactionId: "ch_exhaust_001"));

        generatorCalls.ShouldBe(5);

        using var verifyDb = _fixture.CreateDbContext();
        var linkedCount = await verifyDb.SubscriptionInvoices
            .AsNoTracking()
            .CountAsync(si => si.SubscriptionId == created.Id);
        linkedCount.ShouldBe(0);

        notificationPublisherMock.Verify(
            p => p.PublishAsync(It.IsAny<SubscriptionRenewedNotification>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task RenewalWebhook_RealDuplicateProviderInvoiceId_HandledIdempotentlyWithoutSecondNotification()
    {
        var data = _fixture.CreateDataBuilder();
        data.CreateWarehouse("US Warehouse", "US");
        var root = data.CreateProductRoot("Idempotent Plan");
        var product = data.CreateProduct("Idempotent Monthly", root, price: 30m);
        var customer = data.CreateCustomer($"dup-{Guid.NewGuid():N}@example.com", "Dup", "Buyer");
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var notificationPublisherMock = new Mock<IMerchelloNotificationPublisher>();
        var subService = CreateSubscriptionService(
            pricesIncludeTax: false,
            storeCurrencyCode: "USD",
            defaultShippingCountry: "US",
            notificationPublisher: notificationPublisherMock.Object);

        var created = (await subService.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customer.Id,
            ProductId = product.Id,
            PaymentProviderAlias = "stripe",
            PlanName = "Idempotent Monthly",
            UnitAmount = 30m,
            CurrencyCode = "USD",
            Quantity = 1
        })).ResultObject!;

        var webhook = new SubscriptionWebhookData
        {
            ProviderSubscriptionId = created.ProviderSubscriptionId,
            ProviderInvoiceId = "in_dup_001",
            Amount = 30m,
            CurrencyCode = "USD"
        };

        var first = await subService.ProcessRenewalWebhookAsync("stripe", webhook, transactionId: "ch_dup_001");
        first.Success.ShouldBeTrue();

        var second = await subService.ProcessRenewalWebhookAsync("stripe", webhook, transactionId: "ch_dup_001");
        second.Success.ShouldBeTrue();

        using var verifyDb = _fixture.CreateDbContext();
        var linkedCount = await verifyDb.SubscriptionInvoices
            .AsNoTracking()
            .CountAsync(si => si.SubscriptionId == created.Id && si.ProviderInvoiceId == "in_dup_001");
        linkedCount.ShouldBe(1);

        notificationPublisherMock.Verify(
            p => p.PublishAsync(It.IsAny<SubscriptionRenewedNotification>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task RenewalWebhook_UniqueViolationWithoutRecordedRenewal_RethrowsInsteadOfSwallowing()
    {
        var data = _fixture.CreateDataBuilder();
        data.CreateWarehouse("US Warehouse", "US");
        var root = data.CreateProductRoot("Non-Duplicate Collision Plan");
        var product = data.CreateProduct("Non-Duplicate Monthly", root, price: 30m);
        var customer = data.CreateCustomer($"nondup-{Guid.NewGuid():N}@example.com", "Real", "Error");

        // Seed an unrelated invoice & payment holding TransactionId "ch_other_order_tx"
        var unrelatedInvoice = data.CreateInvoice(customer.Email, total: 99m, customer: customer);
        var unrelatedPayment = data.CreatePayment(unrelatedInvoice, amount: 99m, currencyCode: "USD");
        unrelatedPayment.TransactionId = "ch_other_order_tx";
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var notificationPublisherMock = new Mock<IMerchelloNotificationPublisher>();
        var subService = CreateSubscriptionService(
            pricesIncludeTax: false,
            storeCurrencyCode: "USD",
            defaultShippingCountry: "US",
            notificationPublisher: notificationPublisherMock.Object);

        var created = (await subService.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customer.Id,
            ProductId = product.Id,
            PaymentProviderAlias = "stripe",
            PlanName = "Non-Duplicate Monthly",
            UnitAmount = 30m,
            CurrencyCode = "USD",
            Quantity = 1
        })).ResultObject!;

        // New ProviderInvoiceId not present in SubscriptionInvoices collides on Payments.TransactionId:
        // must rethrow so webhook returns 5xx instead of falsely returning duplicate success!
        await Should.ThrowAsync<DbUpdateException>(() =>
            subService.ProcessRenewalWebhookAsync(
                "stripe",
                new SubscriptionWebhookData
                {
                    ProviderSubscriptionId = created.ProviderSubscriptionId,
                    ProviderInvoiceId = "in_brand_new_renewal",
                    Amount = 30m,
                    CurrencyCode = "USD"
                },
                transactionId: "ch_other_order_tx"));

        notificationPublisherMock.Verify(
            p => p.PublishAsync(It.IsAny<SubscriptionRenewedNotification>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task RenewalWebhook_DuplicateRaceVerifiedByTransactionId_HandledIdempotently()
    {
        var data = _fixture.CreateDataBuilder();
        data.CreateWarehouse("US Warehouse", "US");
        var root = data.CreateProductRoot("Race Plan");
        var product = data.CreateProduct("Race Monthly", root, price: 20m);
        var customer = data.CreateCustomer($"race-{Guid.NewGuid():N}@example.com", "Race", "Buyer");
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var notificationPublisherMock = new Mock<IMerchelloNotificationPublisher>();
        var subService = CreateSubscriptionService(
            pricesIncludeTax: false,
            storeCurrencyCode: "USD",
            defaultShippingCountry: "US",
            notificationPublisher: notificationPublisherMock.Object);

        var created = (await subService.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customer.Id,
            ProductId = product.Id,
            PaymentProviderAlias = "braintree",
            PlanName = "Race Monthly",
            UnitAmount = 20m,
            CurrencyCode = "USD",
            Quantity = 1
        })).ResultObject!;

        // Without ProviderInvoiceId, a repeated webhook hits the Payment TransactionId unique index at SaveChangesAsync,
        // exercising the catch + fresh-scope DB verification branch on real SQLite.
        var webhook = new SubscriptionWebhookData
        {
            ProviderSubscriptionId = created.ProviderSubscriptionId,
            ProviderInvoiceId = null,
            Amount = 20m,
            CurrencyCode = "USD"
        };

        var first = await subService.ProcessRenewalWebhookAsync("braintree", webhook, transactionId: "bt_tx_001");
        first.Success.ShouldBeTrue();

        var second = await subService.ProcessRenewalWebhookAsync("braintree", webhook, transactionId: "bt_tx_001");
        second.Success.ShouldBeTrue();

        using var verifyDb = _fixture.CreateDbContext();
        var linkedCount = await verifyDb.SubscriptionInvoices
            .AsNoTracking()
            .CountAsync(si => si.SubscriptionId == created.Id);
        linkedCount.ShouldBe(1);

        notificationPublisherMock.Verify(
            p => p.PublishAsync(It.IsAny<SubscriptionRenewedNotification>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private SubscriptionService CreateSubscriptionService(
        bool pricesIncludeTax,
        string storeCurrencyCode,
        string defaultShippingCountry,
        IPaymentProviderManager? paymentProviderManager = null,
        IExchangeRateCache? exchangeRateCache = null,
        IInvoiceNumberGenerator? invoiceNumberGenerator = null,
        IMerchelloNotificationPublisher? notificationPublisher = null)
    {
        var runtimeSettings = new MerchelloStoreRuntimeSettings
        {
            Merchello = new MerchelloSettings
            {
                StoreCurrencyCode = storeCurrencyCode,
                PricesIncludeTax = pricesIncludeTax,
                DefaultShippingCountry = defaultShippingCountry,
                InvoiceNumberPrefix = "INV-"
            }
        };

        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock
            .Setup(s => s.GetRuntimeSettings())
            .Returns(runtimeSettings);
        storeSettingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(runtimeSettings);

        var effectiveProviderManager = paymentProviderManager ?? CreateNoOpPaymentProviderManager();

        return new SubscriptionService(
            efCoreScopeProvider: _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            subscriptionFactory: _fixture.GetService<SubscriptionFactory>(),
            invoiceFactory: _fixture.GetService<InvoiceFactory>(),
            paymentFactory: _fixture.GetService<PaymentFactory>(),
            paymentProviderManager: effectiveProviderManager,
            currencyService: _fixture.GetService<ICurrencyService>(),
            exchangeRateCache: exchangeRateCache ?? _fixture.GetService<IExchangeRateCache>(),
            notificationPublisher: notificationPublisher ?? _fixture.GetService<IMerchelloNotificationPublisher>(),
            logger: NullLogger<SubscriptionService>.Instance,
            storeSettingsService: storeSettingsMock.Object,
            storeContext: null,
            orderFactory: _fixture.GetService<OrderFactory>(),
            taxService: _fixture.GetService<ITaxService>(),
            invoiceNumberGenerator: invoiceNumberGenerator ?? _fixture.GetService<IInvoiceNumberGenerator>());
    }

    private static IPaymentProviderManager CreateNoOpPaymentProviderManager()
    {
        var mock = new Mock<IPaymentProviderManager>();
        mock.Setup(m => m.GetProviderAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RegisteredPaymentProvider?)null);
        return mock.Object;
    }

    private static Mock<IPaymentProviderManager> CreateMockSubscriptionProviderManager(
        string alias,
        Func<CreateProviderSubscriptionRequest, ProviderSubscriptionResult> onCreate)
    {
        var providerMock = new Mock<IPaymentProvider>();
        var subProviderMock = providerMock.As<ISubscriptionPaymentProvider>();
        subProviderMock
            .Setup(p => p.CreateSubscriptionAsync(It.IsAny<CreateProviderSubscriptionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((CreateProviderSubscriptionRequest req, CancellationToken _) => onCreate(req));

        var registered = new RegisteredPaymentProvider(providerMock.Object, setting: null);
        var managerMock = new Mock<IPaymentProviderManager>();
        managerMock
            .Setup(m => m.GetProviderAsync(
                It.Is<string>(a => string.Equals(a, alias, StringComparison.OrdinalIgnoreCase)),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(registered);

        return managerMock;
    }
}
