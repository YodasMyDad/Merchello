using System.Net;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Providers.Stripe;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Extensions;
using Merchello.Core.Subscriptions.Factories;
using Merchello.Core.Subscriptions.Handlers;
using Merchello.Core.Subscriptions.Helpers;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Providers.Interfaces;
using Merchello.Core.Subscriptions.Providers.Models;
using Merchello.Core.Subscriptions.Services;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Parameters;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Subscriptions;

[Collection("Integration Tests")]
public class SellingPlansAndSelfServiceTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public SellingPlansAndSelfServiceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public void SellingPlanPricingHelper_ComputesDiscountsAndZeroUpfrontTrialCorrectly()
    {
        // Percentage off (15% of $40 = $34)
        var pct = SellingPlanPricingHelper.ComputePrices(40m, SellingPlanDiscountType.Percentage, 15m, trialDays: 0, isZeroUpfrontTrial: false, currencyCode: "USD");
        pct.RecurringUnitPrice.ShouldBe(34m);
        pct.UpfrontUnitPrice.ShouldBe(34m);
        pct.SavingsPercentage.ShouldBe(15m);

        // Fixed amount off ($5 off $40 = $35)
        var fixedAmt = SellingPlanPricingHelper.ComputePrices(40m, SellingPlanDiscountType.FixedAmount, 5m, trialDays: 0, isZeroUpfrontTrial: false, currencyCode: "USD");
        fixedAmt.RecurringUnitPrice.ShouldBe(35m);
        fixedAmt.UpfrontUnitPrice.ShouldBe(35m);

        // Fixed price ($19.99)
        var fixedPrice = SellingPlanPricingHelper.ComputePrices(40m, SellingPlanDiscountType.FixedPrice, 19.99m, trialDays: 0, isZeroUpfrontTrial: false, currencyCode: "USD");
        fixedPrice.RecurringUnitPrice.ShouldBe(19.99m);
        fixedPrice.UpfrontUnitPrice.ShouldBe(19.99m);

        // $0 upfront free trial: upfront = $0, recurring = discounted price ($34)
        var trial = SellingPlanPricingHelper.ComputePrices(40m, SellingPlanDiscountType.Percentage, 15m, trialDays: 14, isZeroUpfrontTrial: true, currencyCode: "USD");
        trial.UpfrontUnitPrice.ShouldBe(0m);
        trial.RecurringUnitPrice.ShouldBe(34m);

        // Zero upfront flag without trial days > 0 does NOT waive upfront charge
        var noDaysTrial = SellingPlanPricingHelper.ComputePrices(40m, SellingPlanDiscountType.Percentage, 15m, trialDays: 0, isZeroUpfrontTrial: true, currencyCode: "USD");
        noDaysTrial.UpfrontUnitPrice.ShouldBe(34m);
        noDaysTrial.RecurringUnitPrice.ShouldBe(34m);
    }

    [Fact]
    public async Task SellingPlanGroup_CrudMultiStoreScopingProductAssignmentAndClone_WorksEndToEnd()
    {
        var sellingPlanService = _fixture.GetService<ISellingPlanService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var productOps = _fixture.GetService<IProductCatalogOpsService>();

        var storeAId = Guid.NewGuid();
        var storeBId = Guid.NewGuid();
        var data = _fixture.CreateDataBuilder();
        var root1 = data.CreateProductRoot("Artisan Coffee");
        data.CreateProduct("250g Whole Bean", root1, price: 24m);
        var root2 = data.CreateProductRoot("Unassigned Tea");
        data.CreateProduct("Green Tea", root2, price: 18m);
        await data.SaveChangesAsync();

        // Create group in Store A
        SellingPlanGroupDto groupA;
        using (storeContext.BeginScope(storeAId))
        {
            var createRes = await sellingPlanService.CreateGroupAsync(new CreateSellingPlanGroupDto
            {
                Name = "Subscribe & Save",
                MerchantCode = "coffee-sns",
                AllowOneTimePurchase = true,
                IsActive = true,
                SellingPlans =
                [
                    new CreateSellingPlanDto
                    {
                        Name = "Deliver every month (Save 15%)",
                        BillingInterval = BillingInterval.Monthly,
                        BillingIntervalCount = 1,
                        PricingAdjustmentType = SellingPlanDiscountType.Percentage,
                        PricingAdjustmentValue = 15m,
                        TrialDays = 0,
                        IsZeroUpfrontTrial = false,
                        SortOrder = 0
                    },
                    new CreateSellingPlanDto
                    {
                        Name = "14-day free trial, then monthly",
                        BillingInterval = BillingInterval.Monthly,
                        BillingIntervalCount = 1,
                        PricingAdjustmentType = SellingPlanDiscountType.Percentage,
                        PricingAdjustmentValue = 10m,
                        TrialDays = 14,
                        IsZeroUpfrontTrial = true,
                        SortOrder = 1
                    }
                ]
            });

            createRes.Success.ShouldBeTrue(string.Join("; ", createRes.Messages.Select(m => m.Message)));
            groupA = createRes.ResultObject!;
            groupA.SellingPlans.Count.ShouldBe(2);

            // Duplicate MerchantCode in same store MUST fail
            var dupRes = await sellingPlanService.CreateGroupAsync(new CreateSellingPlanGroupDto
            {
                Name = "Duplicate Code",
                MerchantCode = "coffee-sns",
                SellingPlans = [new CreateSellingPlanDto { Name = "Monthly", BillingInterval = BillingInterval.Monthly, BillingIntervalCount = 1 }]
            });
            dupRes.Success.ShouldBeFalse();
        }

        // Same MerchantCode in Store B MUST succeed (paired filtered unique index scoped by StoreId)
        using (storeContext.BeginScope(storeBId))
        {
            var storeBRes = await sellingPlanService.CreateGroupAsync(new CreateSellingPlanGroupDto
            {
                Name = "Store B Subscribe & Save",
                MerchantCode = "coffee-sns",
                SellingPlans = [new CreateSellingPlanDto { Name = "Monthly", BillingInterval = BillingInterval.Monthly, BillingIntervalCount = 1 }]
            });
            storeBRes.Success.ShouldBeTrue(string.Join("; ", storeBRes.Messages.Select(m => m.Message)));
        }

        // Assign groupA to root1
        using (storeContext.BeginScope(storeAId))
        {
            var assignRes = await sellingPlanService.SetProductSellingPlanGroupsAsync(root1.Id, [groupA.Id]);
            assignRes.Success.ShouldBeTrue();
            assignRes.ResultObject!.AssignedGroups.Count.ShouldBe(1);
            assignRes.ResultObject.AllowOneTimePurchase.ShouldBeTrue();

            var monthlyPlanId = groupA.SellingPlans[0].Id;

            // Resolving for root1 succeeds
            var resolved = await sellingPlanService.ResolveSellingPlanForProductAsync(root1.Id, monthlyPlanId);
            resolved.IsValid.ShouldBeTrue();
            resolved.SellingPlanId.ShouldBe(monthlyPlanId);
            resolved.PricingAdjustmentValue.ShouldBe(15m);

            // Cross-product IDOR guard: resolving root1's plan against root2 MUST fail validation
            var crossProduct = await sellingPlanService.ResolveSellingPlanForProductAsync(root2.Id, monthlyPlanId);
            crossProduct.IsValid.ShouldBeFalse();

            // Update groupA: add a 3rd plan and rename
            var updateRes = await sellingPlanService.UpdateGroupAsync(groupA.Id, new UpdateSellingPlanGroupDto
            {
                Name = "Subscribe & Save Updated",
                MerchantCode = "coffee-sns",
                AllowOneTimePurchase = true,
                IsActive = true,
                SellingPlans =
                [
                    new UpdateSellingPlanDto
                    {
                        Id = groupA.SellingPlans[0].Id,
                        Name = "Every month (15% off)",
                        BillingInterval = BillingInterval.Monthly,
                        BillingIntervalCount = 1,
                        PricingAdjustmentType = SellingPlanDiscountType.Percentage,
                        PricingAdjustmentValue = 15m,
                        SortOrder = 0
                    },
                    new UpdateSellingPlanDto
                    {
                        Id = groupA.SellingPlans[1].Id,
                        Name = "14-day free trial",
                        BillingInterval = BillingInterval.Monthly,
                        BillingIntervalCount = 1,
                        PricingAdjustmentType = SellingPlanDiscountType.Percentage,
                        PricingAdjustmentValue = 10m,
                        TrialDays = 14,
                        IsZeroUpfrontTrial = true,
                        SortOrder = 1
                    },
                    new UpdateSellingPlanDto
                    {
                        Name = "Every 3 months (20% off)",
                        BillingInterval = BillingInterval.Monthly,
                        BillingIntervalCount = 3,
                        PricingAdjustmentType = SellingPlanDiscountType.Percentage,
                        PricingAdjustmentValue = 20m,
                        SortOrder = 2
                    }
                ]
            });
            updateRes.Success.ShouldBeTrue();
            updateRes.ResultObject!.SellingPlans.Count.ShouldBe(3);

            // Clone product preserves ProductRootSellingPlanGroups links
            var cloneRes = await productOps.CloneProductAsync(new CloneProductParameters
            {
                SourceProductRootId = root1.Id
            });
            cloneRes.Success.ShouldBeTrue(string.Join("; ", cloneRes.Messages.Select(m => m.Message)));
            var clonedPlans = await sellingPlanService.GetForProductRootAsync(cloneRes.ResultObject!.Id);
            clonedPlans.AssignedGroups.Count.ShouldBe(1);
            clonedPlans.AssignedGroups[0].Id.ShouldBe(groupA.Id);
        }
    }

    [Fact]
    public async Task BasketAddAndMerge_SeparatesOneTimeAndDifferentSellingPlans_EnforcesSubscriptionOnlyAndLegacyFallback()
    {
        var sellingPlanService = _fixture.GetService<ISellingPlanService>();
        var checkoutService = _fixture.GetService<ICheckoutService>();
        var catalogService = _fixture.GetService<IStorefrontCatalogService>();

        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main", "US");
        data.AddServiceRegion(warehouse, "US");

        var root = data.CreateProductRoot("Espresso Blend");
        root.RootUrl = "espresso-blend";
        data.AddWarehouseToProductRoot(root, warehouse);
        var product = data.CreateProduct("1lb Bag", root, price: 20m);
        data.CreateProductWarehouse(product, warehouse, stock: 50);

        var subOnlyRoot = data.CreateProductRoot("Members Only Box");
        data.AddWarehouseToProductRoot(subOnlyRoot, warehouse);
        var subOnlyProduct = data.CreateProduct("Monthly Box", subOnlyRoot, price: 30m);
        data.CreateProductWarehouse(subOnlyProduct, warehouse, stock: 50);

        var legacyRoot = data.CreateProductRoot("Legacy Magazine");
        legacyRoot.IsSubscriptionProduct = true;
        legacyRoot.SubscriptionBillingInterval = BillingInterval.Monthly;
        legacyRoot.SubscriptionBillingIntervalCount = 1;
        legacyRoot.SubscriptionTrialDays = 7;
        data.AddWarehouseToProductRoot(legacyRoot, warehouse);
        var legacyProduct = data.CreateProduct("Print + Digital", legacyRoot, price: 15m);
        data.CreateProductWarehouse(legacyProduct, warehouse, stock: 50);
        await data.SaveChangesAsync();

        // Create Subscribe & Save group (AllowOneTimePurchase = true)
        var snsGroup = (await sellingPlanService.CreateGroupAsync(new CreateSellingPlanGroupDto
        {
            Name = "Subscribe & Save",
            AllowOneTimePurchase = true,
            SellingPlans =
            [
                new CreateSellingPlanDto
                {
                    Name = "Monthly (10% off)",
                    BillingInterval = BillingInterval.Monthly,
                    BillingIntervalCount = 1,
                    PricingAdjustmentType = SellingPlanDiscountType.Percentage,
                    PricingAdjustmentValue = 10m,
                    StripePriceId = "price_secret_123"
                },
                new CreateSellingPlanDto
                {
                    Name = "Quarterly (20% off)",
                    BillingInterval = BillingInterval.Monthly,
                    BillingIntervalCount = 3,
                    PricingAdjustmentType = SellingPlanDiscountType.Percentage,
                    PricingAdjustmentValue = 20m
                }
            ]
        })).ResultObject!;
        await sellingPlanService.SetProductSellingPlanGroupsAsync(root.Id, [snsGroup.Id]);

        // Create Subscription-Only group (AllowOneTimePurchase = false)
        var subOnlyGroup = (await sellingPlanService.CreateGroupAsync(new CreateSellingPlanGroupDto
        {
            Name = "Subscription Only",
            AllowOneTimePurchase = false,
            SellingPlans =
            [
                new CreateSellingPlanDto
                {
                    Name = "Monthly Box",
                    BillingInterval = BillingInterval.Monthly,
                    BillingIntervalCount = 1
                }
            ]
        })).ResultObject!;
        await sellingPlanService.SetProductSellingPlanGroupsAsync(subOnlyRoot.Id, [subOnlyGroup.Id]);

        // 1. Storefront Catalog exposes selling plans & per-variant prices without leaking gateway IDs
        var catalogProduct = await catalogService.GetProductAsync("espresso-blend", currencyCode: "USD", countryCode: "US");
        catalogProduct.ShouldNotBeNull();
        catalogProduct.AllowOneTimePurchase.ShouldBeTrue();
        catalogProduct.SellingPlanGroups.Count.ShouldBe(1);
        catalogProduct.SellingPlanGroups[0].SellingPlans.Count.ShouldBe(2);
        var variantPrices = catalogProduct.Variants.Single().SellingPlanPrices;
        variantPrices.Count.ShouldBe(2);
        variantPrices.Single(p => p.SellingPlanId == snsGroup.SellingPlans[0].Id).RecurringUnitPrice.ShouldBe(18m);
        variantPrices.Single(p => p.SellingPlanId == snsGroup.SellingPlans[1].Id).RecurringUnitPrice.ShouldBe(16m);

        // 2. Add same SKU as One-Time, Plan 1 (10% off = $18), and Plan 2 (20% off = $16) -> 3 distinct lines!
        var shopperId = Guid.NewGuid();
        var addOneTime = await checkoutService.AddProductWithAddonsAsync(new AddProductWithAddonsParameters
        {
            CustomerId = shopperId,
            ProductId = product.Id,
            Quantity = 1
        });
        addOneTime.Success.ShouldBeTrue(addOneTime.ErrorMessage);

        var addMonthly = await checkoutService.AddProductWithAddonsAsync(new AddProductWithAddonsParameters
        {
            CustomerId = shopperId,
            ProductId = product.Id,
            Quantity = 1,
            SellingPlanId = snsGroup.SellingPlans[0].Id
        });
        addMonthly.Success.ShouldBeTrue(addMonthly.ErrorMessage);

        var addQuarterly = await checkoutService.AddProductWithAddonsAsync(new AddProductWithAddonsParameters
        {
            CustomerId = shopperId,
            ProductId = product.Id,
            Quantity = 1,
            SellingPlanId = snsGroup.SellingPlans[1].Id
        });
        addQuarterly.Success.ShouldBeTrue(addQuarterly.ErrorMessage);

        var basket = await checkoutService.GetBasket(new GetBasketParameters { CustomerId = shopperId });
        basket.ShouldNotBeNull();
        basket.LineItems.Count.ShouldBe(3);

        // Adding Plan 1 again merges quantity to 2 cleanly
        var addMonthlyAgain = await checkoutService.AddProductWithAddonsAsync(new AddProductWithAddonsParameters
        {
            CustomerId = shopperId,
            ProductId = product.Id,
            Quantity = 1,
            SellingPlanId = snsGroup.SellingPlans[0].Id
        });
        addMonthlyAgain.Success.ShouldBeTrue();
        basket = await checkoutService.GetBasket(new GetBasketParameters { CustomerId = shopperId });
        basket!.LineItems.Count.ShouldBe(3);

        var oneTimeLine = basket.LineItems.Single(li => !li.IsSubscriptionLine());
        oneTimeLine.Amount.ShouldBe(20m);
        oneTimeLine.Quantity.ShouldBe(1);

        var monthlyLine = basket.LineItems.Single(li => li.GetSellingPlanId() == snsGroup.SellingPlans[0].Id);
        monthlyLine.Amount.ShouldBe(18m);
        monthlyLine.Quantity.ShouldBe(2);

        var quarterlyLine = basket.LineItems.Single(li => li.GetSellingPlanId() == snsGroup.SellingPlans[1].Id);
        quarterlyLine.Amount.ShouldBe(16m);
        quarterlyLine.Quantity.ShouldBe(1);

        // 3. Subscription-only product rejects One-Time add-to-basket
        var rejectOneTime = await checkoutService.AddProductWithAddonsAsync(new AddProductWithAddonsParameters
        {
            CustomerId = shopperId,
            ProductId = subOnlyProduct.Id,
            Quantity = 1,
            SellingPlanId = null
        });
        rejectOneTime.Success.ShouldBeFalse();

        // 4. Legacy ProductRoot.IsSubscriptionProduct still adds seamlessly with SellingPlanId = null
        var legacyCustomerId = Guid.NewGuid();
        var addLegacy = await checkoutService.AddProductWithAddonsAsync(new AddProductWithAddonsParameters
        {
            CustomerId = legacyCustomerId,
            ProductId = legacyProduct.Id,
            Quantity = 1
        });
        addLegacy.Success.ShouldBeTrue();
        var legacyBasket = await checkoutService.GetBasket(new GetBasketParameters { CustomerId = legacyCustomerId });
        var legacyLine = legacyBasket!.LineItems.Single();
        legacyLine.IsSubscriptionLine().ShouldBeTrue();
        legacyLine.GetSellingPlanId().ShouldBeNull();
        legacyLine.Amount.ShouldBe(15m);
    }

    [Fact]
    public async Task ZeroUpfrontTrial_GuardSecurityStripeFailClosedAndHandlerProvisioning_WorkCorrectly()
    {
        ICheckoutPaymentGuardService guard = new CheckoutPaymentGuardService(
            Mock.Of<IPaymentService>(),
            Mock.Of<ICheckoutService>(),
            Mock.Of<ICheckoutSessionService>(),
            Mock.Of<ICustomerService>(),
            Mock.Of<IPostPurchaseUpsellService>(),
            Mock.Of<IMediaService>(),
            new MediaUrlGeneratorCollection(() => []),
            Mock.Of<IMemberManager>(),
            new HttpContextAccessor(),
            NullLogger<CheckoutPaymentGuardService>.Instance);

        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main", "US");
        var shippingOption = data.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var customer = data.CreateCustomer($"trial-{Guid.NewGuid():N}@example.com", "Ada", "Lovelace");
        var root = data.CreateProductRoot("Pro SaaS");
        var product = data.CreateProduct("Pro Monthly", root, price: 30m);
        var invoice = data.CreateInvoice(customer.Email, 0m, customer);
        invoice.CurrencyCode = "USD";
        invoice.Total = 0m;
        invoice.ShippingAddress = new Address
        {
            Name = "Ada Lovelace",
            AddressOne = "100 Main St",
            TownCity = "Austin",
            CountyState = new CountyState { Name = "Texas", RegionCode = "TX" },
            PostalCode = "78701",
            Country = "United States",
            CountryCode = "US"
        };
        var order = data.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Pending);
        var trialLine = data.CreateLineItem(order, product, quantity: 1, amount: 0m, isTaxable: false, taxRate: 0m);
        trialLine.IsTaxable = false;
        trialLine.TaxRate = 0m;
        trialLine.ExtendedData[Constants.ExtendedDataKeys.IsSubscription] = true;
        trialLine.ExtendedData[Constants.ExtendedDataKeys.SubscriptionBillingInterval] = BillingInterval.Monthly.ToString();
        trialLine.ExtendedData[Constants.ExtendedDataKeys.SubscriptionBillingIntervalCount] = 1;
        trialLine.ExtendedData[Constants.ExtendedDataKeys.SubscriptionTrialDays] = 14;
        trialLine.ExtendedData[Constants.ExtendedDataKeys.SubscriptionIsZeroUpfrontTrial] = true;
        trialLine.ExtendedData[Constants.ExtendedDataKeys.SubscriptionRecurringUnitAmount] = 25.50m;
        trialLine.ExtendedData[Constants.ExtendedDataKeys.SubscriptionRecurringPresentmentUnitAmount] = 25.50m;
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var loadedInvoice = await _fixture.DbContext.Invoices
            .Include(i => i.Orders!)
            .ThenInclude(o => o.LineItems)
            .FirstAsync(i => i.Id == invoice.Id);

        // Guard checks:
        // - MUST reject without vaulted payment method
        guard.IsEligibleForZeroTotalTrialCheckout(null, loadedInvoice, hasVaultedPaymentMethod: false).ShouldBeFalse();
        // - MUST allow when total == 0, line is $0 trial, AND vaulted payment method is captured
        guard.IsEligibleForZeroTotalTrialCheckout(null, loadedInvoice, hasVaultedPaymentMethod: true).ShouldBeTrue();
        // - MUST reject if invoice total > 0
        loadedInvoice.Total = 10m;
        guard.IsEligibleForZeroTotalTrialCheckout(null, loadedInvoice, hasVaultedPaymentMethod: true).ShouldBeFalse();
        loadedInvoice.Total = 0m;

        // - MUST reject a non-trial $0 subscription (e.g. 100% coupon/gift card without zero-upfront trial flag)
        loadedInvoice.Orders!.First().LineItems!.First().ExtendedData[Constants.ExtendedDataKeys.SubscriptionIsZeroUpfrontTrial] = false;
        guard.IsEligibleForZeroTotalTrialCheckout(null, loadedInvoice, hasVaultedPaymentMethod: true).ShouldBeFalse();

        // Fail-closed Stripe SetupIntent guard: seti_* token MUST be rejected if request.Amount > 0
        var stripe = new StripePaymentProvider(
            _fixture.GetService<ICurrencyService>(),
            NullLogger<StripePaymentProvider>.Instance);
        await stripe.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["secretKey"] = "sk_test_dummy",
            ["publishableKey"] = "pk_test_dummy"
        }));
        var nonZeroSetupResult = await stripe.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            ProviderAlias = "stripe",
            InvoiceId = invoice.Id,
            Amount = 25.50m,
            CurrencyCode = "USD",
            PaymentMethodToken = "seti_test_12345"
        });
        nonZeroSetupResult.Success.ShouldBeFalse();
        nonZeroSetupResult.ErrorCode.ShouldBe("amount_mismatch");

        // Handler provisioning: $0 upfront trial line MUST provision recurring Amount = 25.50 (NOT $0!) and FirstBillingDateUtc == null
        CreateSubscriptionParameters? capturedParams = null;
        var subServiceMock = new Mock<ISubscriptionService>();
        subServiceMock
            .Setup(s => s.CreateSubscriptionAsync(It.IsAny<CreateSubscriptionParameters>(), It.IsAny<CancellationToken>()))
            .Callback<CreateSubscriptionParameters, CancellationToken>((p, _) => capturedParams = p)
            .ReturnsAsync(new CrudResult<Subscription> { ResultObject = new Subscription { Id = Guid.NewGuid() } });

        var handler = new SubscriptionCheckoutHandler(
            _fixture.GetService<IInvoiceService>(),
            subServiceMock.Object,
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            NullLogger<SubscriptionCheckoutHandler>.Instance,
            currencyService: _fixture.GetService<ICurrencyService>());

        var zeroPayment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Amount = 0m,
            PaymentSuccess = true,
            PaymentProviderAlias = "stripe",
            CaptureStatus = PaymentCaptureStatus.Captured
        };
        await handler.HandleAsync(new PaymentCreatedNotification(zeroPayment), CancellationToken.None);

        capturedParams.ShouldNotBeNull();
        capturedParams.UnitAmount.ShouldBe(25.50m);
        capturedParams.TrialDays.ShouldBe(14);
        capturedParams.FirstBillingDateUtc.ShouldBeNull();
        capturedParams.ShippingAddress.ShouldNotBeNull();
        capturedParams.ShippingAddress!.TownCity.ShouldBe("Austin");
    }

    [Fact]
    public async Task ShopperSelfService_AddressSkipPaymentMethodRenewalAndIdor_WorkEndToEnd()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("US Warehouse", "US");
        data.AddServiceRegion(warehouse, "US");
        data.AddServiceRegion(warehouse, "GB");

        var usShipping = data.CreateShippingOption("US Ground", warehouse, fixedCost: 7.50m);
        usShipping.SetShippingCosts(
        [
            new ShippingCost
            {
                Id = Guid.NewGuid(),
                ShippingOptionId = usShipping.Id,
                CountryCode = "US",
                Cost = 7.50m
            }
        ]);
        var ukShipping = data.CreateShippingOption("UK Express", warehouse, fixedCost: 15.00m);
        ukShipping.SetShippingCosts(
        [
            new ShippingCost
            {
                Id = Guid.NewGuid(),
                ShippingOptionId = ukShipping.Id,
                CountryCode = "GB",
                Cost = 15.00m
            }
        ]);

        var aliceMemberKey = Guid.NewGuid();
        var bobMemberKey = Guid.NewGuid();
        var alice = data.CreateCustomer($"alice-{Guid.NewGuid():N}@example.com", "Alice", "Smith");
        alice.MemberKey = aliceMemberKey;
        var bob = data.CreateCustomer($"bob-{Guid.NewGuid():N}@example.com", "Bob", "Jones");
        bob.MemberKey = bobMemberKey;

        var root = data.CreateProductRoot("Monthly Tea Box");
        data.AddWarehouseToProductRoot(root, warehouse);
        var product = data.CreateProduct("Monthly Tea Box", root, price: 25m);
        data.CreateProductWarehouse(product, warehouse, stock: 100);

        var stripeCard1 = new SavedPaymentMethod
        {
            Id = Guid.NewGuid(),
            CustomerId = alice.Id,
            ProviderAlias = "stripe",
            ProviderCustomerId = "cus_alice",
            ProviderMethodId = "pm_alice_1",
            MethodType = SavedPaymentMethodType.Card,
            CardBrand = "visa",
            Last4 = "4242",
            ExpiryMonth = 12,
            ExpiryYear = DateTime.UtcNow.Year + 3,
            DisplayLabel = "Visa •••• 4242"
        };
        var stripeCard2 = new SavedPaymentMethod
        {
            Id = Guid.NewGuid(),
            CustomerId = alice.Id,
            ProviderAlias = "stripe",
            ProviderCustomerId = "cus_alice",
            ProviderMethodId = "pm_alice_2",
            MethodType = SavedPaymentMethodType.Card,
            CardBrand = "mastercard",
            Last4 = "5555",
            ExpiryMonth = 11,
            ExpiryYear = DateTime.UtcNow.Year + 2,
            DisplayLabel = "Mastercard •••• 5555"
        };
        var expiredCard = new SavedPaymentMethod
        {
            Id = Guid.NewGuid(),
            CustomerId = alice.Id,
            ProviderAlias = "stripe",
            ProviderCustomerId = "cus_alice",
            ProviderMethodId = "pm_alice_expired",
            MethodType = SavedPaymentMethodType.Card,
            CardBrand = "visa",
            Last4 = "1111",
            ExpiryMonth = 1,
            ExpiryYear = 2020,
            DisplayLabel = "Expired Visa"
        };
        var braintreeCard = new SavedPaymentMethod
        {
            Id = Guid.NewGuid(),
            CustomerId = alice.Id,
            ProviderAlias = "braintree",
            ProviderCustomerId = "bt_alice",
            ProviderMethodId = "bt_pm_1",
            MethodType = SavedPaymentMethodType.Card,
            DisplayLabel = "Braintree Card"
        };
        var bobCard = new SavedPaymentMethod
        {
            Id = Guid.NewGuid(),
            CustomerId = bob.Id,
            ProviderAlias = "stripe",
            ProviderCustomerId = "cus_bob",
            ProviderMethodId = "pm_bob_1",
            MethodType = SavedPaymentMethodType.Card,
            DisplayLabel = "Bob's Card"
        };

        _fixture.DbContext.SavedPaymentMethods.AddRange(stripeCard1, stripeCard2, expiredCard, braintreeCard, bobCard);
        await data.SaveChangesAsync();

        // Build SubscriptionService with a fake Stripe ISubscriptionPaymentProvider supporting Skip + PaymentMethodChange
        var providerMock = new Mock<IPaymentProvider>();
        var subProviderMock = providerMock.As<ISubscriptionPaymentProvider>();
        subProviderMock.SetupGet(p => p.SubscriptionCapabilities).Returns(new SubscriptionProviderCapabilities
        {
            SupportsPause = true,
            SupportsQuantityChange = true,
            SupportsCustomerPortal = true,
            SupportsTrialPeriods = true,
            SupportsCancelAtPeriodEnd = true,
            SupportsSkipNextBilling = true,
            SupportsPaymentMethodChange = true
        });
        subProviderMock
            .Setup(p => p.CreateSubscriptionAsync(It.IsAny<CreateProviderSubscriptionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((CreateProviderSubscriptionRequest _, CancellationToken _) => new ProviderSubscriptionResult
            {
                Success = true,
                ProviderSubscriptionId = $"sub_fake_{Guid.NewGuid():N}",
                Status = SubscriptionStatus.Active,
                CurrentPeriodStartUtc = DateTime.UtcNow,
                CurrentPeriodEndUtc = DateTime.UtcNow.AddMonths(1),
                NextBillingDateUtc = DateTime.UtcNow.AddMonths(1)
            });
        subProviderMock
            .Setup(p => p.SkipNextBillingAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, DateTime target, CancellationToken _) => new ProviderSubscriptionResult
            {
                Success = true,
                ProviderSubscriptionId = id,
                Status = SubscriptionStatus.Active,
                CurrentPeriodEndUtc = target,
                NextBillingDateUtc = target
            });
        subProviderMock
            .Setup(p => p.UpdateSubscriptionPaymentMethodAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, string _, CancellationToken _) => new ProviderSubscriptionResult
            {
                Success = true,
                ProviderSubscriptionId = id,
                Status = SubscriptionStatus.Active
            });

        var registeredProvider = new RegisteredPaymentProvider(
            providerMock.Object,
            new PaymentProviderSetting { ProviderAlias = "stripe", DisplayName = "Stripe", IsEnabled = true });
        var providerMgrMock = new Mock<IPaymentProviderManager>();
        providerMgrMock
            .Setup(m => m.GetProviderAsync("stripe", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(registeredProvider);

        var subService = new SubscriptionService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<SubscriptionFactory>(),
            _fixture.GetService<InvoiceFactory>(),
            _fixture.GetService<PaymentFactory>(),
            providerMgrMock.Object,
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<IExchangeRateCache>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            NullLogger<SubscriptionService>.Instance,
            storeContext: _fixture.GetService<IStoreContext>(),
            orderFactory: _fixture.GetService<OrderFactory>(),
            taxService: _fixture.GetService<ITaxService>(),
            invoiceNumberGenerator: _fixture.GetService<IInvoiceNumberGenerator>(),
            inventoryService: _fixture.GetService<IInventoryService>(),
            shippingCostResolver: _fixture.GetService<IShippingCostResolver>(),
            taxProviderManager: _fixture.GetService<ITaxProviderManager>(),
            taxCalculationService: _fixture.GetService<ITaxCalculationService>());

        var created = (await subService.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = alice.Id,
            ProductId = product.Id,
            PaymentProviderAlias = "stripe",
            SavedPaymentMethodId = stripeCard1.Id,
            PlanName = "Monthly Tea Box",
            UnitAmount = 25m,
            CurrencyCode = "USD",
            BillingInterval = BillingInterval.Monthly,
            BillingIntervalCount = 1,
            Quantity = 1,
            ShippingAddress = new Address
            {
                Name = "Alice Smith",
                AddressOne = "1 Old Rd",
                TownCity = "Austin",
                PostalCode = "78701",
                CountryCode = "US"
            }
        })).ResultObject!;

        // 1. Update renewal shipping address to GB -> updates ShippingAddress & recalculates shipping to UK Express ($15)
        var addrUpdate = await subService.UpdateShippingAddressAsync(created.Id, new Address
        {
            Name = "Alice Smith",
            AddressOne = "10 Downing St",
            TownCity = "London",
            PostalCode = "SW1A 2AA",
            CountryCode = "GB"
        });
        addrUpdate.Success.ShouldBeTrue(string.Join("; ", addrUpdate.Messages.Select(m => m.Message)));
        addrUpdate.ResultObject!.ShippingAddress.ShouldNotBeNull();
        addrUpdate.ResultObject.ShippingAddress!.CountryCode.ShouldBe("GB");
        addrUpdate.ResultObject.ShippingAddress.TownCity.ShouldBe("London");

        // Unshippable country (AQ) MUST be rejected
        var badCountry = await subService.UpdateShippingAddressAsync(created.Id, new Address
        {
            Name = "Alice Smith",
            AddressOne = "Ice Station 1",
            TownCity = "South Pole",
            PostalCode = "00001",
            CountryCode = "AQ"
        });
        badCountry.Success.ShouldBeFalse();

        // 2. Skip next delivery -> increments SkippedBillingCyclesCount & sets NextDeliverySkippedUntilUtc
        var origNextBilling = created.NextBillingDate!.Value;
        var skipRes = await subService.SkipNextDeliveryAsync(created.Id);
        skipRes.Success.ShouldBeTrue(string.Join("; ", skipRes.Messages.Select(m => m.Message)));
        skipRes.ResultObject!.SkippedBillingCyclesCount.ShouldBe(1);
        skipRes.ResultObject.NextDeliverySkippedUntilUtc.ShouldNotBeNull();
        skipRes.ResultObject.NextBillingDate!.Value.ShouldBeGreaterThan(origNextBilling);

        // 3. Switch saved payment method:
        // - Cross-customer IDOR rejected
        (await subService.UpdatePaymentMethodAsync(created.Id, bobCard.Id)).Success.ShouldBeFalse();
        // - Provider mismatch rejected
        (await subService.UpdatePaymentMethodAsync(created.Id, braintreeCard.Id)).Success.ShouldBeFalse();
        // - Expired card rejected
        (await subService.UpdatePaymentMethodAsync(created.Id, expiredCard.Id)).Success.ShouldBeFalse();
        // - Valid same-provider card succeeds
        var switchRes = await subService.UpdatePaymentMethodAsync(created.Id, stripeCard2.Id);
        switchRes.Success.ShouldBeTrue(string.Join("; ", switchRes.Messages.Select(m => m.Message)));
        switchRes.ResultObject!.SavedPaymentMethodId.ShouldBe(stripeCard2.Id);
        subProviderMock.Verify(p => p.UpdateSubscriptionPaymentMethodAsync(created.ProviderSubscriptionId, "pm_alice_2", It.IsAny<CancellationToken>()), Times.Once);

        // 4. Renewal webhook uses updated GB shipping address ($15 UK Express) and clears NextDeliverySkippedUntilUtc!
        var renewal = await subService.ProcessRenewalWebhookAsync(
            "stripe",
            new SubscriptionWebhookData
            {
                ProviderSubscriptionId = created.ProviderSubscriptionId,
                ProviderInvoiceId = "in_gb_renewal_001",
                Amount = 40m, // $25 item + $15 UK shipping
                CurrencyCode = "USD",
                CurrentPeriodStartUtc = DateTime.UtcNow,
                CurrentPeriodEndUtc = DateTime.UtcNow.AddMonths(1)
            },
            transactionId: "ch_gb_001");
        renewal.Success.ShouldBeTrue(string.Join("; ", renewal.Messages.Select(m => m.Message)));
        renewal.ResultObject!.NextDeliverySkippedUntilUtc.ShouldBeNull();

        var renewalInvoice = await _fixture.DbContext.SubscriptionInvoices
            .AsNoTracking()
            .Where(si => si.SubscriptionId == created.Id)
            .Join(_fixture.DbContext.Invoices.Include(i => i.Orders), si => si.InvoiceId, i => i.Id, (_, i) => i)
            .FirstAsync();
        renewalInvoice.ShippingAddress.CountryCode.ShouldBe("GB");
        renewalInvoice.ShippingAddress.TownCity.ShouldBe("London");
        renewalInvoice.Orders!.Single().ShippingCost.ShouldBe(15m);

        // 5. CustomerAccountApiController IDOR test: Bob gets 404 on Alice's subscription endpoints
        var bobMember = new MemberIdentityUser { Key = bobMemberKey, Email = bob.Email, UserName = bob.Email };
        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock.Setup(m => m.GetCurrentMemberAsync()).ReturnsAsync(bobMember);

        using var limiter = new AtomicRateLimiter();
        var controller = new CustomerAccountApiController(
            memberManagerMock.Object,
            _fixture.GetService<ICustomerService>(),
            Mock.Of<ICustomerAccountService>(),
            Mock.Of<ICustomerAddressService>(),
            subscriptionService: subService,
            rateLimiter: limiter);
        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.42");
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("shop.example.com");
        httpContext.Request.Headers.Origin = "https://shop.example.com";
        httpContext.Request.Headers["X-Requested-With"] = "fetch";
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        (await controller.SkipNextDelivery(created.Id)).ShouldBeOfType<NotFoundResult>();
        (await controller.UpdateSubscriptionQuantity(created.Id, new UpdateSubscriptionQuantityDto { Quantity = 5 })).ShouldBeOfType<NotFoundResult>();
        (await controller.UpdateSubscriptionPaymentMethod(created.Id, new UpdateSubscriptionPaymentMethodDto { SavedPaymentMethodId = bobCard.Id })).ShouldBeOfType<NotFoundResult>();
        (await controller.UpdateSubscriptionShippingAddress(created.Id, new UpdateSubscriptionShippingAddressDto
        {
            ShippingAddress = new AddressDto { AddressOne = "1 Hack St", TownCity = "Nowhere", PostalCode = "00000", CountryCode = "US" }
        })).ShouldBeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task UpgradeCompatibility_LegacySubscriptionWithNullSellingPlanAndShippingAddress_WorksCleanly()
    {
        var data = _fixture.CreateDataBuilder();
        var customer = data.CreateCustomer($"legacy-{Guid.NewGuid():N}@example.com", "Grace", "Hopper");
        var root = data.CreateProductRoot("Legacy Plan");
        var product = data.CreateProduct("Legacy Monthly", root, price: 19m);
        await data.SaveChangesAsync();

        var subFactory = _fixture.GetService<SubscriptionFactory>();
        var legacySub = subFactory.Create(
            customerId: customer.Id,
            productId: product.Id,
            planName: "Legacy Monthly",
            paymentProviderAlias: "manual",
            providerSubscriptionId: $"manual_legacy_{Guid.NewGuid():N}",
            billingInterval: BillingInterval.Monthly,
            billingIntervalCount: 1,
            amount: 19m,
            currencyCode: "USD",
            quantity: 1);

        // Explicitly simulate pre-Phase-18 row (all new columns null / default 0)
        legacySub.SellingPlanId = null;
        legacySub.ShippingAddress = null;
        legacySub.SkippedBillingCyclesCount = 0;
        legacySub.NextDeliverySkippedUntilUtc = null;

        _fixture.DbContext.Subscriptions.Add(legacySub);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var subService = _fixture.GetService<ISubscriptionService>();

        var page = await subService.QueryAsync(new SubscriptionQueryParameters());
        page.Items.Any(s => s.Id == legacySub.Id).ShouldBeTrue();

        var detail = await subService.GetDetailByIdAsync(legacySub.Id);
        detail.ShouldNotBeNull();
        detail.SellingPlanId.ShouldBeNull();
        detail.SellingPlanName.ShouldBeNull();
        detail.ShippingAddress.ShouldBeNull();
        detail.SkippedBillingCyclesCount.ShouldBe(0);

        var customerSubs = await subService.GetByCustomerAsync(customer.Id);
        customerSubs.Count.ShouldBe(1);

        var metrics = await subService.GetMetricsAsync();
        metrics.ActiveCount.ShouldBe(1);

        (await subService.PauseAsync(legacySub.Id)).Success.ShouldBeTrue();
        (await subService.ResumeAsync(legacySub.Id)).Success.ShouldBeTrue();
        (await subService.UpdateQuantityAsync(legacySub.Id, 2)).Success.ShouldBeTrue();

        var renewRes = await subService.ProcessRenewalWebhookAsync(
            "manual",
            new SubscriptionWebhookData
            {
                ProviderSubscriptionId = legacySub.ProviderSubscriptionId,
                ProviderInvoiceId = "in_legacy_001",
                Amount = 38m,
                CurrencyCode = "USD",
                CurrentPeriodStartUtc = DateTime.UtcNow,
                CurrentPeriodEndUtc = DateTime.UtcNow.AddMonths(1)
            },
            transactionId: "ch_legacy_001");
        renewRes.Success.ShouldBeTrue(string.Join("; ", renewRes.Messages.Select(m => m.Message)));

        (await subService.CancelAsync(legacySub.Id, cancelAtPeriodEnd: false, reason: "Done")).Success.ShouldBeTrue();
    }
}
