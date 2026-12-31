using System.Reflection;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Authorization.Services.Parameters;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.ConfigSync.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Email;
using Merchello.Core.Email.Handlers;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Notifications.GiftCard;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Return;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Returns.Factories;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services;
using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Core.Returns.Services.Parameters;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Models.Membership.Permissions;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Returns;

[Collection("Integration Tests")]
public class ReturnAdversarialAuditIntegrationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IReturnService _returnService;
    private readonly IGiftCardService _giftCardService;
    private readonly IMerchelloStoreSettingsService _storeSettingsService;
    private readonly ICustomOrderStatusService _customOrderStatusService;
    private readonly ICustomerPrivacyService _privacyService;
    private readonly IReportingService _reportingService;
    private readonly IStoreConfigSyncService _configSyncService;

    public ReturnAdversarialAuditIntegrationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _returnService = fixture.GetService<IReturnService>();
        _giftCardService = fixture.GetService<IGiftCardService>();
        _storeSettingsService = fixture.GetService<IMerchelloStoreSettingsService>();
        _customOrderStatusService = fixture.GetService<ICustomOrderStatusService>();
        _privacyService = fixture.GetService<ICustomerPrivacyService>();
        _reportingService = fixture.GetService<IReportingService>();
        _configSyncService = new StoreConfigSyncService(
            fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            fixture.GetService<IStoreContext>(),
            fixture.GetService<ICacheService>(),
            returnFactory: fixture.GetService<ReturnFactory>());
    }

    private async Task<ReturnReason> CreateReasonAsync(string name, int sortOrder = 0, bool requiresComment = false)
    {
        var result = await _returnService.CreateReturnReasonAsync(new CreateReturnReasonParameters
        {
            Name = name,
            RequiresCustomerComment = requiresComment,
            IsActive = true,
            SortOrder = sortOrder
        });
        result.Success.ShouldBeTrue();
        return result.ResultObject!;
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

    private RefundAuthorizationService CreateRefundAuthService()
    {
        var authOptions = new MerchelloAuthorizationOptions
        {
            EnforcementMode = MerchelloAuthorizationEnforcementMode.Enforce
        };
        var monitor = new Mock<IOptionsMonitor<MerchelloAuthorizationOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(authOptions);
        var evaluator = new MerchelloPermissionEvaluator(monitor.Object);

        return new RefundAuthorizationService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            evaluator,
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<IExchangeRateCache>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            monitor.Object,
            _fixture.GetService<ILogger<RefundAuthorizationService>>());
    }

    [Fact]
    public async Task UnpaidInvoice_IsIneligibleAndBlocksReturnCreation()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse();
        var customer = builder.CreateCustomer("unpaid@example.com");
        var invoice = builder.CreateInvoice(customer.Email, total: 90m, customer: customer);
        invoice.SubTotal = 90m;
        invoice.Total = 90m;
        var shippingOption = builder.CreateShippingOption(warehouse: warehouse);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Completed);
        var lineItem = builder.CreateLineItem(order, name: "Unpaid Sneakers", quantity: 1, amount: 90m, isTaxable: false, taxRate: 0m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var reason = await CreateReasonAsync("Wrong size");

        var eligibility = await _returnService.GetReturnEligibilityAsync(invoice.Id);
        eligibility.IsEligible.ShouldBeFalse();
        eligibility.IneligibleReason.ShouldNotBeNullOrWhiteSpace();

        var createRes = await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
        {
            InvoiceId = invoice.Id,
            ReturnType = ReturnType.StoreCredit,
            LineItems =
            [
                new CreateReturnLineItemParameters
                {
                    OriginalLineItemId = lineItem.Id,
                    QuantityRequested = 1,
                    ReturnReasonId = reason.Id
                }
            ]
        });
        createRes.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task SelfServicePolicies_WindowDays_ShippedRequirement_DisabledToggle_AndAllowedTypes_Enforced()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse();
        var product = builder.CreateProduct("Backorder Coat", price: 100m);
        builder.CreateProductWarehouse(product, warehouse, stock: 5, trackStock: true);
        var customer = builder.CreateCustomer("policy@example.com");

        // Unshipped paid order
        var unshippedInvoice = builder.CreateInvoice(customer.Email, total: 100m, customer: customer);
        unshippedInvoice.SubTotal = 100m;
        unshippedInvoice.Total = 100m;
        var shippingOption = builder.CreateShippingOption(warehouse: warehouse);
        var unshippedOrder = builder.CreateOrder(unshippedInvoice, warehouse, shippingOption, OrderStatus.Pending);
        var unshippedLine = builder.CreateLineItem(unshippedOrder, product: product, name: "Backorder Coat", quantity: 1, amount: 100m, isTaxable: false, taxRate: 0m);
        builder.CreatePayment(unshippedInvoice, amount: 100m, currencyCode: "GBP");

        // Expired window shipped order (60 days old)
        var oldInvoice = builder.CreateInvoice(customer.Email, total: 100m, customer: customer);
        oldInvoice.DateCreated = DateTime.UtcNow.AddDays(-60);
        oldInvoice.SubTotal = 100m;
        oldInvoice.Total = 100m;
        var oldOrder = builder.CreateOrder(oldInvoice, warehouse, shippingOption, OrderStatus.Completed);
        oldOrder.ShippedDate = DateTime.UtcNow.AddDays(-58);
        oldOrder.CompletedDate = DateTime.UtcNow.AddDays(-55);
        var oldLine = builder.CreateLineItem(oldOrder, product: product, name: "Old Coat", quantity: 1, amount: 100m, isTaxable: false, taxRate: 0m);
        builder.CreatePayment(oldInvoice, amount: 100m, currencyCode: "GBP");

        // Fresh shipped order
        var freshInvoice = builder.CreateInvoice(customer.Email, total: 100m, customer: customer);
        freshInvoice.SubTotal = 100m;
        freshInvoice.Total = 100m;
        var freshOrder = builder.CreateOrder(freshInvoice, warehouse, shippingOption, OrderStatus.Completed);
        freshOrder.ShippedDate = DateTime.UtcNow.AddDays(-2);
        var freshLine = builder.CreateLineItem(freshOrder, product: product, name: "Fresh Coat", quantity: 1, amount: 100m, isTaxable: false, taxRate: 0m);
        builder.CreatePayment(freshInvoice, amount: 100m, currencyCode: "GBP");

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var reason = await CreateReasonAsync("Changed mind");

        // Configure store returns policy on fixture runtime settings and restore in finally
        var runtimeReturns = (await _storeSettingsService.GetRuntimeSettingsAsync()).Returns;
        var origEnabled = runtimeReturns.EnableCustomerSelfServiceReturns;
        var origWindow = runtimeReturns.ReturnWindowDays;
        var origRequireShipped = runtimeReturns.RequireShippedForSelfService;
        var origRefund = runtimeReturns.AllowRefundResolution;
        var origStoreCredit = runtimeReturns.AllowStoreCreditResolution;
        var origExchange = runtimeReturns.AllowExchangeResolution;

        try
        {
            runtimeReturns.EnableCustomerSelfServiceReturns = true;
            runtimeReturns.ReturnWindowDays = 30;
            runtimeReturns.RequireShippedForSelfService = true;
            runtimeReturns.AllowRefundResolution = true;
            runtimeReturns.AllowStoreCreditResolution = true;
            runtimeReturns.AllowExchangeResolution = false;

            // 1. Self-service blocked on unshipped order
            var unshippedSelfElig = await _returnService.GetReturnEligibilityAsync(new GetReturnEligibilityParameters
            {
                InvoiceId = unshippedInvoice.Id,
                IsCustomerSelfService = true
            });
            unshippedSelfElig.IsEligible.ShouldBeFalse();

            // 2. Staff CAN create return on paid unshipped order, but restocking MUST remain blocked
            var staffUnshippedCreate = await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
            {
                InvoiceId = unshippedInvoice.Id,
                ReturnType = ReturnType.Refund,
                AutoApprove = true,
                AllowUnshippedOverride = true,
                LineItems =
                [
                    new CreateReturnLineItemParameters
                    {
                        OriginalLineItemId = unshippedLine.Id,
                        QuantityRequested = 1,
                        ReturnReasonId = reason.Id
                    }
                ]
            });
            staffUnshippedCreate.Success.ShouldBeTrue();
            var staffRet = staffUnshippedCreate.ResultObject!;
            var unshippedReceive = await _returnService.ReceiveReturnAsync(new ReceiveReturnParameters
            {
                ReturnId = staffRet.Id,
                AutoRestock = true,
                LineItems =
                [
                    new ReceiveReturnLineItemParameters
                    {
                        ReturnLineItemId = staffRet.LineItems!.First().Id,
                        QuantityReceived = 1,
                        Condition = ReturnLineItemCondition.New,
                        ShouldRestock = true
                    }
                ]
            });
            unshippedReceive.Success.ShouldBeTrue();
            unshippedReceive.ResultObject!.LineItems!.First().QuantityRestocked.ShouldBe(0);
            unshippedReceive.ResultObject.LineItems!.First().ShouldRestock.ShouldBeFalse();

            // 3. Expired return window blocks self-service
            var oldSelfElig = await _returnService.GetReturnEligibilityAsync(new GetReturnEligibilityParameters
            {
                InvoiceId = oldInvoice.Id,
                IsCustomerSelfService = true
            });
            oldSelfElig.IsEligible.ShouldBeFalse();

            // 4. Disallowed self-service resolution type (Exchange) rejected
            var disallowedTypeRes = await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
            {
                InvoiceId = freshInvoice.Id,
                ReturnType = ReturnType.Exchange,
                IsCustomerSelfService = true,
                LineItems =
                [
                    new CreateReturnLineItemParameters
                    {
                        OriginalLineItemId = freshLine.Id,
                        QuantityRequested = 1,
                        ReturnReasonId = reason.Id
                    }
                ]
            });
            disallowedTypeRes.Success.ShouldBeFalse();

            // 5. Disable self-service entirely -> eligibility returns false
            runtimeReturns.EnableCustomerSelfServiceReturns = false;

            var disabledElig = await _returnService.GetReturnEligibilityAsync(new GetReturnEligibilityParameters
            {
                InvoiceId = freshInvoice.Id,
                IsCustomerSelfService = true
            });
            disabledElig.IsEligible.ShouldBeFalse();
        }
        finally
        {
            runtimeReturns.EnableCustomerSelfServiceReturns = origEnabled;
            runtimeReturns.ReturnWindowDays = origWindow;
            runtimeReturns.RequireShippedForSelfService = origRequireShipped;
            runtimeReturns.AllowRefundResolution = origRefund;
            runtimeReturns.AllowStoreCreditResolution = origStoreCredit;
            runtimeReturns.AllowExchangeResolution = origExchange;
        }
    }

    [Fact]
    public async Task RefundMath_TaxExemptB2B_NonTaxReducingDiscount_AndThreeUnitRemainder_ZeroPennyDrift()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse();

        // (a) B2B Tax-Exempt customer on net-priced order: line marked taxable 20%, invoice.Tax == 0
        var b2bCustomer = builder.CreateCustomer("b2b@example.com");
        b2bCustomer.TaxExempt = true;
        var b2bInvoice = builder.CreateInvoice(b2bCustomer.Email, total: 100m, customer: b2bCustomer);
        b2bInvoice.PricesIncludeTax = false;
        b2bInvoice.SubTotal = 100m;
        b2bInvoice.Tax = 0m;
        b2bInvoice.Total = 100m;
        var shippingOption = builder.CreateShippingOption(warehouse: warehouse);
        var b2bOrder = builder.CreateOrder(b2bInvoice, warehouse, shippingOption, OrderStatus.Completed);
        var b2bLine = builder.CreateLineItem(b2bOrder, name: "Bulk Hardware", quantity: 1, amount: 100m, isTaxable: true, taxRate: 20m);
        builder.CreatePayment(b2bInvoice, amount: 100m, currencyCode: "GBP");

        // (b) 3-unit order with $20.00 net total ($10 x 3 = $30 - $10 order discount = $20.00) -> 6.67 + 6.67 + 6.66 = 20.00
        var splitCustomer = builder.CreateCustomer("split@example.com");
        var splitInvoice = builder.CreateInvoice(splitCustomer.Email, total: 20m, customer: splitCustomer);
        splitInvoice.PricesIncludeTax = false;
        splitInvoice.SubTotal = 30m;
        splitInvoice.Discount = 10m;
        splitInvoice.Tax = 0m;
        splitInvoice.Total = 20m;
        var splitOrder = builder.CreateOrder(splitInvoice, warehouse, shippingOption, OrderStatus.Completed);
        var splitLine = builder.CreateLineItem(splitOrder, name: "Pack Tee", quantity: 3, amount: 10m, isTaxable: false, taxRate: 0m);
        builder.CreateOrderLevelDiscount(splitOrder, discountAmount: 10m, name: "TENOFF");
        builder.CreatePayment(splitInvoice, amount: 20m, currencyCode: "GBP");

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var reason = await CreateReasonAsync("Changed mind");

        // Verify B2B exempt refunds exact net 100.00 (NOT 120.00!)
        var b2bElig = await _returnService.GetReturnEligibilityAsync(b2bInvoice.Id);
        b2bElig.IsEligible.ShouldBeTrue();
        b2bElig.LineItems.Single().EffectiveRefundableUnitAmount.ShouldBe(100m);

        // Verify 3 sequential returns of qty 1 sum to exact 20.00 (6.67 + 6.67 + 6.66)
        var amounts = new List<decimal>();
        for (var i = 0; i < 3; i++)
        {
            var r = await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
            {
                InvoiceId = splitInvoice.Id,
                ReturnType = ReturnType.Refund,
                LineItems =
                [
                    new CreateReturnLineItemParameters
                    {
                        OriginalLineItemId = splitLine.Id,
                        QuantityRequested = 1,
                        ReturnReasonId = reason.Id
                    }
                ]
            });
            r.Success.ShouldBeTrue();
            amounts.Add(r.ResultObject!.RefundAmount);
        }

        amounts.ShouldBe([6.67m, 6.67m, 6.66m]);
        amounts.Sum().ShouldBe(20.00m);
    }

    [Fact]
    public async Task SettlementGuardrails_CombinedCeiling_RefundCap_AndGiftCardOwnershipValidation()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse();
        var customer = builder.CreateCustomer("alice@example.com", "Alice", "Cap");
        var otherCustomer = builder.CreateCustomer("bob@example.com", "Bob", "Other");

        var invoice = builder.CreateInvoice(customer.Email, total: 100m, customer: customer);
        invoice.SubTotal = 100m;
        invoice.Tax = 0m;
        invoice.Total = 100m;
        invoice.StoreCurrencyCode = "GBP";
        invoice.CurrencyCode = "GBP";
        var shippingOption = builder.CreateShippingOption(warehouse: warehouse);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Completed);
        var lineItem = builder.CreateLineItem(order, name: "Leather Bag", quantity: 2, amount: 50m, isTaxable: false, taxRate: 0m);
        var payment = builder.CreatePayment(invoice, amount: 100m, currencyCode: "GBP");
        payment.AmountInStoreCurrency = 100m;
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var reason = await CreateReasonAsync("Wrong colour");

        // Create gift card owned by OTHER customer + a cancelled card owned by customer
        var otherCardRes = await _giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 10m,
            CurrencyCode = "GBP",
            CardType = GiftCardType.StoreCredit,
            IsReloadable = true,
            IssuedToCustomerId = otherCustomer.Id,
            ActivateImmediately = true
        });
        otherCardRes.Success.ShouldBeTrue();
        var otherCard = otherCardRes.ResultObject!;

        var cancelledCardRes = await _giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 10m,
            CurrencyCode = "GBP",
            CardType = GiftCardType.StoreCredit,
            IsReloadable = true,
            IssuedToCustomerId = customer.Id,
            ActivateImmediately = true
        });
        cancelledCardRes.Success.ShouldBeTrue();
        var cancelledCard = cancelledCardRes.ResultObject!;
        (await _giftCardService.CancelGiftCardAsync(cancelledCard.Id, "Test cancel")).Success.ShouldBeTrue();

        // Create & receive Return 1 for qty 1 ($50)
        var r1Res = await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
        {
            InvoiceId = invoice.Id,
            ReturnType = ReturnType.StoreCredit,
            AutoApprove = true,
            LineItems =
            [
                new CreateReturnLineItemParameters
                {
                    OriginalLineItemId = lineItem.Id,
                    QuantityRequested = 1,
                    ReturnReasonId = reason.Id
                }
            ]
        });
        r1Res.Success.ShouldBeTrue();
        var r1 = r1Res.ResultObject!;
        (await _returnService.ReceiveReturnAsync(new ReceiveReturnParameters
        {
            ReturnId = r1.Id,
            LineItems =
            [
                new ReceiveReturnLineItemParameters
                {
                    ReturnLineItemId = r1.LineItems!.First().Id,
                    QuantityReceived = 1,
                    Condition = ReturnLineItemCondition.New,
                    ShouldRestock = false
                }
            ]
        })).Success.ShouldBeTrue();

        // Attempt Store Credit to another customer's gift card -> REJECTED
        var crossCustomerSettle = await _returnService.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = r1.Id,
            ReturnTypeOverride = ReturnType.StoreCredit,
            GiftCardId = otherCard.Id
        });
        crossCustomerSettle.Success.ShouldBeFalse();

        // Attempt Store Credit to customer's CANCELLED gift card -> REJECTED
        var cancelledCardSettle = await _returnService.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = r1.Id,
            ReturnTypeOverride = ReturnType.StoreCredit,
            GiftCardId = cancelledCard.Id
        });
        cancelledCardSettle.Success.ShouldBeFalse();

        // RefundAuthorizationService enforces cumulative per-invoice cap = 60 across Store Credit settlements
        var authService = CreateRefundAuthService();
        var cappedUser = CreateCappedUser("cap:60|invoice");
        var decisionFirst50 = await authService.AuthorizeInvoiceSettlementAsync(new AuthorizeInvoiceSettlementParameters
        {
            User = cappedUser,
            InvoiceId = invoice.Id,
            RequestedAmount = 50m,
            CurrencyCode = "GBP"
        });
        decisionFirst50.IsAllowed.ShouldBeTrue();

        // Settle Return 1 as Store Credit ($50)
        var r1Settle = await _returnService.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = r1.Id,
            ReturnTypeOverride = ReturnType.StoreCredit
        });
        r1Settle.Success.ShouldBeTrue();

        // Now cumulative invoice settlement for a second $20 exceeds the $60 cap (50 + 20 = 70 > 60)
        var decisionSecond20 = await authService.AuthorizeInvoiceSettlementAsync(new AuthorizeInvoiceSettlementParameters
        {
            User = cappedUser,
            InvoiceId = invoice.Id,
            RequestedAmount = 20m,
            CurrencyCode = "GBP"
        });
        decisionSecond20.IsAllowed.ShouldBeFalse();

        // Return 2 for remaining qty 1 ($50): attempting to override refund to $60 exceeds RemainingUnsettledInvoiceAmount ($50)
        var r2Res = await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
        {
            InvoiceId = invoice.Id,
            ReturnType = ReturnType.Refund,
            AutoApprove = true,
            LineItems =
            [
                new CreateReturnLineItemParameters
                {
                    OriginalLineItemId = lineItem.Id,
                    QuantityRequested = 1,
                    ReturnReasonId = reason.Id
                }
            ]
        });
        r2Res.Success.ShouldBeTrue();
        var r2 = r2Res.ResultObject!;
        (await _returnService.ReceiveReturnAsync(new ReceiveReturnParameters
        {
            ReturnId = r2.Id,
            LineItems =
            [
                new ReceiveReturnLineItemParameters
                {
                    ReturnLineItemId = r2.LineItems!.First().Id,
                    QuantityReceived = 1,
                    Condition = ReturnLineItemCondition.New,
                    ShouldRestock = false
                }
            ]
        })).Success.ShouldBeTrue();

        var overCeiling = await _returnService.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = r2.Id,
            PaymentId = payment.Id,
            OverrideRefundAmount = 60m,
            IsManualRefund = true
        });
        overCeiling.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task ReceiveRestockAndCancelGuardrails_DuplicateLines_OmittedLines_PartialRestock_AndCancelBlocked()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouseA = builder.CreateWarehouse("Warehouse A");
        var warehouseB = builder.CreateWarehouse("Warehouse B");
        var product1 = builder.CreateProduct("Item 1", price: 25m);
        var product2 = builder.CreateProduct("Item 2", price: 25m);
        builder.CreateProductWarehouse(product1, warehouseA, stock: 10, trackStock: true);
        builder.CreateProductWarehouse(product1, warehouseB, stock: 2, trackStock: true);
        builder.CreateProductWarehouse(product2, warehouseA, stock: 10, trackStock: true);
        var customer = builder.CreateCustomer("restock@example.com");
        var invoice = builder.CreateInvoice(customer.Email, total: 100m, customer: customer);
        invoice.SubTotal = 100m;
        invoice.Total = 100m;
        var shippingOption = builder.CreateShippingOption(warehouse: warehouseA);
        var order = builder.CreateOrder(invoice, warehouseA, shippingOption, OrderStatus.Completed);
        var li1 = builder.CreateLineItem(order, product: product1, name: "Item 1", quantity: 3, amount: 25m, isTaxable: false, taxRate: 0m);
        var li2 = builder.CreateLineItem(order, product: product2, name: "Item 2", quantity: 1, amount: 25m, isTaxable: false, taxRate: 0m);
        builder.CreatePayment(invoice, amount: 100m, currencyCode: "GBP");
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var reason = await CreateReasonAsync("Too large");

        var createRes = await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
        {
            InvoiceId = invoice.Id,
            ReturnType = ReturnType.Refund,
            AutoApprove = true,
            LineItems =
            [
                new CreateReturnLineItemParameters { OriginalLineItemId = li1.Id, QuantityRequested = 3, ReturnReasonId = reason.Id },
                new CreateReturnLineItemParameters { OriginalLineItemId = li2.Id, QuantityRequested = 1, ReturnReasonId = reason.Id }
            ]
        });
        createRes.Success.ShouldBeTrue();
        var ret = createRes.ResultObject!;
        var rli1 = ret.LineItems!.First(x => x.OriginalLineItemId == li1.Id);
        var rli2 = ret.LineItems!.First(x => x.OriginalLineItemId == li2.Id);

        // Omitting rli2 MUST fail
        var omittedReceive = await _returnService.ReceiveReturnAsync(new ReceiveReturnParameters
        {
            ReturnId = ret.Id,
            LineItems =
            [
                new ReceiveReturnLineItemParameters { ReturnLineItemId = rli1.Id, QuantityReceived = 2, Condition = ReturnLineItemCondition.New, ShouldRestock = true }
            ]
        });
        omittedReceive.Success.ShouldBeFalse();

        // Duplicate ReturnLineItemId MUST fail
        var dupReceive = await _returnService.ReceiveReturnAsync(new ReceiveReturnParameters
        {
            ReturnId = ret.Id,
            LineItems =
            [
                new ReceiveReturnLineItemParameters { ReturnLineItemId = rli1.Id, QuantityReceived = 1, Condition = ReturnLineItemCondition.New, ShouldRestock = true },
                new ReceiveReturnLineItemParameters { ReturnLineItemId = rli1.Id, QuantityReceived = 1, Condition = ReturnLineItemCondition.New, ShouldRestock = true },
                new ReceiveReturnLineItemParameters { ReturnLineItemId = rli2.Id, QuantityReceived = 1, Condition = ReturnLineItemCondition.New, ShouldRestock = true }
            ]
        });
        dupReceive.Success.ShouldBeFalse();

        // Valid receive without auto-restock
        var okReceive = await _returnService.ReceiveReturnAsync(new ReceiveReturnParameters
        {
            ReturnId = ret.Id,
            AutoRestock = false,
            LineItems =
            [
                new ReceiveReturnLineItemParameters { ReturnLineItemId = rli1.Id, QuantityReceived = 2, Condition = ReturnLineItemCondition.New, ShouldRestock = true },
                new ReceiveReturnLineItemParameters { ReturnLineItemId = rli2.Id, QuantityReceived = 1, Condition = ReturnLineItemCondition.New, ShouldRestock = true }
            ]
        });
        okReceive.Success.ShouldBeTrue();

        // Duplicate line in RestockItemsAsync MUST fail
        var dupRestock = await _returnService.RestockItemsAsync(new RestockReturnItemsParameters
        {
            ReturnId = ret.Id,
            LineItems =
            [
                new RestockReturnLineItemParameters { ReturnLineItemId = rli1.Id, QuantityToRestock = 1, WarehouseId = warehouseB.Id },
                new RestockReturnLineItemParameters { ReturnLineItemId = rli1.Id, QuantityToRestock = 1, WarehouseId = warehouseB.Id }
            ]
        });
        dupRestock.Success.ShouldBeFalse();

        // Partial restock of 1 unit of rli1 into Warehouse B succeeds
        var partialRestock = await _returnService.RestockItemsAsync(new RestockReturnItemsParameters
        {
            ReturnId = ret.Id,
            LineItems =
            [
                new RestockReturnLineItemParameters { ReturnLineItemId = rli1.Id, QuantityToRestock = 1, WarehouseId = warehouseB.Id }
            ]
        });
        partialRestock.Success.ShouldBeTrue();
        partialRestock.ResultObject!.LineItems!.First(x => x.Id == rli1.Id).QuantityRestocked.ShouldBe(1);

        _fixture.DbContext.ChangeTracker.Clear();
        var stockB = await _fixture.DbContext.ProductWarehouses.FirstAsync(pw => pw.ProductId == product1.Id && pw.WarehouseId == warehouseB.Id);
        stockB.Stock.ShouldBe(3);

        // Cancelling a return after restocking MUST fail
        var cancelAfterRestock = await _returnService.CancelReturnAsync(new CancelReturnParameters
        {
            ReturnId = ret.Id,
            Reason = "Attempt cancel after restock"
        });
        cancelAfterRestock.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task DragReorder_Stats_StaffNotes_DateInTransit_Reporting_Dsar_AndConfigSync_WorkEndToEnd()
    {
        // 1. Reorder ReturnReasons & CustomOrderStatuses
        var rA = await CreateReasonAsync("Alpha", sortOrder: 0);
        var rB = await CreateReasonAsync("Beta", sortOrder: 1);
        var rC = await CreateReasonAsync("Gamma", sortOrder: 2);

        (await _returnService.ReorderReturnReasonsAsync([rC.Id, rA.Id, rB.Id])).Success.ShouldBeTrue();
        var orderedReasons = await _returnService.GetReturnReasonsAsync(activeOnly: false);
        orderedReasons.Select(r => r.Id).ShouldBe([rC.Id, rA.Id, rB.Id]);

        var s1 = (await _customOrderStatusService.CreateAsync(new CreateCustomOrderStatusParameters
        {
            Name = "Stage One",
            Alias = "stage-one",
            MappedOrderStatus = OrderStatus.Processing,
            SortOrder = 0
        })).ResultObject!;
        var s2 = (await _customOrderStatusService.CreateAsync(new CreateCustomOrderStatusParameters
        {
            Name = "Stage Two",
            Alias = "stage-two",
            MappedOrderStatus = OrderStatus.Processing,
            SortOrder = 1
        })).ResultObject!;

        (await _customOrderStatusService.ReorderAsync([s2.Id, s1.Id])).Success.ShouldBeTrue();
        var orderedStatuses = await _customOrderStatusService.GetAllAsync();
        orderedStatuses.Select(s => s.Id).ShouldBe([s2.Id, s1.Id]);

        // 2. Full RMA flow with DateInTransit, StaffNotes, StoreCredit + RestockingFee for Reporting & DSAR
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse();
        var customer = builder.CreateCustomer("reports@example.com", "Dana", "Audit");
        var invoice = builder.CreateInvoice(customer.Email, total: 100m, customer: customer);
        invoice.SubTotal = 100m;
        invoice.Tax = 0m;
        invoice.Total = 100m;
        invoice.TotalInStoreCurrency = 100m;
        var shippingOption = builder.CreateShippingOption(warehouse: warehouse);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Completed);
        var li = builder.CreateLineItem(order, name: "Audit Jacket", quantity: 1, amount: 100m, isTaxable: false, taxRate: 0m);
        li.AmountInStoreCurrency = 100m;
        var payment = builder.CreatePayment(invoice, amount: 100m, currencyCode: "GBP");
        payment.AmountInStoreCurrency = 100m;
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var ret = (await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
        {
            InvoiceId = invoice.Id,
            ReturnType = ReturnType.StoreCredit,
            AutoApprove = true,
            LineItems =
            [
                new CreateReturnLineItemParameters { OriginalLineItemId = li.Id, QuantityRequested = 1, ReturnReasonId = rC.Id }
            ]
        })).ResultObject!;

        var transit = await _returnService.MarkReturnInTransitAsync(new MarkReturnInTransitParameters
        {
            ReturnId = ret.Id,
            Carrier = "DHL",
            TrackingNumber = "DHL-999"
        });
        transit.Success.ShouldBeTrue();
        transit.ResultObject!.DateInTransit.ShouldNotBeNull();

        var notesRes = await _returnService.UpdateReturnNotesAsync(new UpdateReturnNotesParameters
        {
            ReturnId = ret.Id,
            StaffNotes = "VIP inspection priority"
        });
        notesRes.Success.ShouldBeTrue();
        notesRes.ResultObject!.StaffNotes.ShouldBe("VIP inspection priority");

        (await _returnService.ReceiveReturnAsync(new ReceiveReturnParameters
        {
            ReturnId = ret.Id,
            LineItems =
            [
                new ReceiveReturnLineItemParameters
                {
                    ReturnLineItemId = ret.LineItems!.First().Id,
                    QuantityReceived = 1,
                    Condition = ReturnLineItemCondition.New,
                    ShouldRestock = false
                }
            ]
        })).Success.ShouldBeTrue();

        // Settle as Store Credit with £10 restocking fee => net £90 credit issued, £10 restocking fee retained
        var settled = await _returnService.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = ret.Id,
            ReturnTypeOverride = ReturnType.StoreCredit,
            RestockingFee = 10m
        });
        settled.Success.ShouldBeTrue();

        // 3. Stats aggregation
        var stats = await _returnService.GetReturnStatsAsync();
        stats.TotalCount.ShouldBe(1);
        stats.CompletedCount.ShouldBe(1);
        stats.TotalRefundedInStoreCurrency.ShouldBe(90m);
        stats.TotalRestockingFeesInStoreCurrency.ShouldBe(10m);

        // 4. Financial Reporting reconciles StoreCredit return + RestockingFee
        var breakdown = await _reportingService.GetSalesBreakdownAsync(
            DateTime.UtcNow.Date.AddDays(-1),
            DateTime.UtcNow.Date.AddDays(1));
        breakdown.GrossSales.ShouldBe(100m);
        breakdown.Returns.ShouldBe(100m); // 90 credit + 10 restocking fee = 100 gross merchandise returned
        breakdown.ReturnFees.ShouldBe(10m);
        breakdown.NetSales.ShouldBe(0m);
        breakdown.TotalSales.ShouldBe(10m); // Exact cash retained by merchant

        // 5. DSAR export includes Return.LineItems & DateInTransitUtc
        var dsar = await _privacyService.ExportCustomerDataAsync(new ExportCustomerDataParameters
        {
            CustomerId = customer.Id,
            ActorUserName = "privacy@example.com"
        });
        dsar.Success.ShouldBeTrue();
        var exportedReturn = dsar.ResultObject!.Returns.Single();
        exportedReturn.DateInTransitUtc.ShouldNotBeNull();
        exportedReturn.LineItems.Count.ShouldBe(1);
        exportedReturn.LineItems[0].Name.ShouldBe("Audit Jacket");
        exportedReturn.LineItems[0].ReturnReasonName.ShouldBe("Gamma");

        // 6. Config Sync exports & imports Returns policy + ReturnReasons
        var defaultStore = await _fixture.DbContext.MerchelloStores.FirstOrDefaultAsync(s => s.IsDefault);
        if (defaultStore == null)
        {
            defaultStore = new MerchelloStoreFactory().CreateStore("default", "Default Store", "GBP", "GB", isDefault: true);
            _fixture.DbContext.MerchelloStores.Add(defaultStore);
        }

        defaultStore.Returns.ReturnWindowDays = 45;
        defaultStore.Returns.DefaultRestockingFeePercentage = 12.5m;
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        using (_fixture.GetService<IStoreContext>().BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true))
        {
            var snapshot = await _configSyncService.ExportAsync();
            snapshot.StoreSettings!.Returns.ShouldNotBeNull();
            snapshot.StoreSettings.Returns!.ReturnWindowDays.ShouldBe(45);
            snapshot.StoreSettings.Returns.DefaultRestockingFeePercentage.ShouldBe(12.5m);
            snapshot.ReturnReasons.Select(r => r.Name).ShouldBe(["Gamma", "Alpha", "Beta"]);

            // Modify snapshot and import back
            snapshot.StoreSettings.Returns.ReturnWindowDays = 21;
            snapshot.ReturnReasons.Add(new ConfigSyncReturnReasonDto
            {
                Name = "Synced Reason",
                Description = "Imported via Config Sync",
                RequiresCustomerComment = true,
                IsActive = true,
                SortOrder = 3
            });

            var importRes = await _configSyncService.ImportAsync(new ConfigSyncImportRequestDto
            {
                Snapshot = snapshot,
                DryRun = false,
                IncludeStoreSettings = true,
                IncludeReturnReasons = true
            });
            importRes.Success.ShouldBeTrue();

            _fixture.DbContext.ChangeTracker.Clear();
            var storeAfter = await _fixture.DbContext.MerchelloStores.AsNoTracking().FirstAsync(s => s.IsDefault);
            storeAfter.Returns.ReturnWindowDays.ShouldBe(21);
            var reasonsAfter = await _returnService.GetReturnReasonsAsync(activeOnly: false);
            reasonsAfter.ShouldContain(r => r.Name == "Synced Reason" && r.RequiresCustomerComment);
        }
    }

    [Fact]
    public async Task P0_01_StoreCreditRma_BlocksSubsequentAndConcurrentPaymentServiceRefunds()
    {
        var paymentService = _fixture.GetService<IPaymentService>();
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse();
        var shippingOption = builder.CreateShippingOption(warehouse: warehouse);
        var customer = builder.CreateCustomer("p001@example.com", "Alex", "Lock");

        // (a) Sequential double-dip: £100 Store Credit RMA leaves £0 refundable in PaymentService
        var seqInvoice = builder.CreateInvoice(customer.Email, total: 100m, customer: customer);
        seqInvoice.SubTotal = 100m;
        seqInvoice.Tax = 0m;
        seqInvoice.Total = 100m;
        var seqOrder = builder.CreateOrder(seqInvoice, warehouse, shippingOption, OrderStatus.Completed);
        var seqLine = builder.CreateLineItem(seqOrder, name: "Wool Coat", quantity: 1, amount: 100m, isTaxable: false, taxRate: 0m);
        var seqPayment = builder.CreatePayment(seqInvoice, amount: 100m, currencyCode: "GBP");

        // (b) Concurrent race: £60 Store Credit RMA vs £60 direct PaymentService.RecordManualRefundAsync on a £100 invoice
        var raceInvoice = builder.CreateInvoice(customer.Email, total: 100m, customer: customer);
        raceInvoice.SubTotal = 100m;
        raceInvoice.Tax = 0m;
        raceInvoice.Total = 100m;
        var raceOrder = builder.CreateOrder(raceInvoice, warehouse, shippingOption, OrderStatus.Completed);
        var raceLine = builder.CreateLineItem(raceOrder, name: "Leather Boots", quantity: 1, amount: 60m, isTaxable: false, taxRate: 0m);
        builder.CreateLineItem(raceOrder, name: "Scarf", quantity: 1, amount: 40m, isTaxable: false, taxRate: 0m);
        var racePayment = builder.CreatePayment(raceInvoice, amount: 100m, currencyCode: "GBP");

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var reason = await CreateReasonAsync("Changed mind");

        // Settle sequential £100 as Store Credit
        var seqRet = (await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
        {
            InvoiceId = seqInvoice.Id,
            ReturnType = ReturnType.StoreCredit,
            AutoApprove = true,
            LineItems = [new CreateReturnLineItemParameters { OriginalLineItemId = seqLine.Id, QuantityRequested = 1, ReturnReasonId = reason.Id }]
        })).ResultObject!;

        (await _returnService.ReceiveReturnAsync(new ReceiveReturnParameters
        {
            ReturnId = seqRet.Id,
            LineItems = [new ReceiveReturnLineItemParameters { ReturnLineItemId = seqRet.LineItems!.Single().Id, QuantityReceived = 1, Condition = ReturnLineItemCondition.New, ShouldRestock = false }]
        })).Success.ShouldBeTrue();

        (await _returnService.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = seqRet.Id,
            ReturnTypeOverride = ReturnType.StoreCredit
        })).Success.ShouldBeTrue();

        var preview = await paymentService.PreviewRefundAsync(new PreviewRefundParameters { PaymentId = seqPayment.Id });
        preview.Success.ShouldBeTrue();
        preview.ResultObject!.RefundableAmount.ShouldBe(0m);

        var manualDoubleDip = await paymentService.RecordManualRefundAsync(new RecordManualRefundParameters
        {
            PaymentId = seqPayment.Id,
            Amount = 10m,
            Reason = "Double-dip after store credit"
        });
        manualDoubleDip.Success.ShouldBeFalse();

        // Prepare received £60 RMA for concurrent race
        var raceRet = (await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
        {
            InvoiceId = raceInvoice.Id,
            ReturnType = ReturnType.StoreCredit,
            AutoApprove = true,
            LineItems = [new CreateReturnLineItemParameters { OriginalLineItemId = raceLine.Id, QuantityRequested = 1, ReturnReasonId = reason.Id }]
        })).ResultObject!;

        (await _returnService.ReceiveReturnAsync(new ReceiveReturnParameters
        {
            ReturnId = raceRet.Id,
            LineItems = [new ReceiveReturnLineItemParameters { ReturnLineItemId = raceRet.LineItems!.Single().Id, QuantityReceived = 1, Condition = ReturnLineItemCondition.New, ShouldRestock = false }]
        })).Success.ShouldBeTrue();

        // Race Store Credit RMA (£60) and direct Manual Refund (£60) on £100 invoice under unified InvoicePaymentLocks
        var rmaTask = Task.Run(() => _returnService.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = raceRet.Id,
            ReturnTypeOverride = ReturnType.StoreCredit
        }));
        var manualTask = Task.Run(() => paymentService.RecordManualRefundAsync(new RecordManualRefundParameters
        {
            PaymentId = racePayment.Id,
            Amount = 60m,
            Reason = "Concurrent manual refund"
        }));

        await Task.WhenAll(rmaTask, manualTask);
        var rmaResult = await rmaTask;
        var manualResult = await manualTask;

        // Exactly ONE £60 settlement may succeed; never both (£120 > £100)!
        ((rmaResult.Success ? 1 : 0) + (manualResult.Success ? 1 : 0)).ShouldBe(1);
    }

    [Fact]
    public async Task P0_02_GrossPricing_TaxExemptB2B_AndCrossBorderDynamicVat_NeverOverRefunds()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse();
        var shippingOption = builder.CreateShippingOption(warehouse: warehouse);
        var b2bCustomer = builder.CreateCustomer("b2b-gross@example.com");
        b2bCustomer.TaxExempt = true;

        // (a) PricesIncludeTax = true, B2B Tax-Exempt with 20% home VAT retained on line (2 x £120 gross -> £200 net paid)
        var exemptWithRateInv = builder.CreateInvoice(b2bCustomer.Email, total: 200m, customer: b2bCustomer);
        exemptWithRateInv.PricesIncludeTax = true;
        exemptWithRateInv.SubTotal = 240m;
        exemptWithRateInv.AdjustedSubTotal = 200m;
        exemptWithRateInv.Tax = 0m;
        exemptWithRateInv.Total = 200m;
        exemptWithRateInv.ExtendedData[Constants.ExtendedDataKeys.IsTaxExempt] = true;
        var exemptOrderA = builder.CreateOrder(exemptWithRateInv, warehouse, shippingOption, OrderStatus.Completed);
        var exemptLineA = builder.CreateLineItem(exemptOrderA, name: "B2B Gross Unit", quantity: 2, amount: 120m, isTaxable: true, taxRate: 20m);
        builder.CreatePayment(exemptWithRateInv, amount: 200m, currencyCode: "GBP");

        // (b) PricesIncludeTax = true, B2B Tax-Exempt where line TaxRate was zeroed out but AdjustedSubTotal = 200
        var exemptZeroRateInv = builder.CreateInvoice(b2bCustomer.Email, total: 200m, customer: b2bCustomer);
        exemptZeroRateInv.PricesIncludeTax = true;
        exemptZeroRateInv.SubTotal = 240m;
        exemptZeroRateInv.AdjustedSubTotal = 200m;
        exemptZeroRateInv.Tax = 0m;
        exemptZeroRateInv.Total = 200m;
        exemptZeroRateInv.ExtendedData[Constants.ExtendedDataKeys.IsTaxExempt] = true;
        var exemptOrderB = builder.CreateOrder(exemptZeroRateInv, warehouse, shippingOption, OrderStatus.Completed);
        var exemptLineB = builder.CreateLineItem(exemptOrderB, name: "B2B Zero-Rate Gross Unit", quantity: 2, amount: 120m, isTaxable: true, taxRate: 0m);
        builder.CreatePayment(exemptZeroRateInv, amount: 200m, currencyCode: "GBP");

        // (c) Cross-border dynamic VAT re-basing: UK £120 inc 20% VAT re-based to DE 19% VAT = £119/unit (£238) + £50 non-taxable line = £288
        var deCustomer = builder.CreateCustomer("de-buyer@example.com");
        var deInv = builder.CreateInvoice(deCustomer.Email, total: 288m, customer: deCustomer);
        deInv.PricesIncludeTax = true;
        deInv.SubTotal = 290m;
        deInv.AdjustedSubTotal = 288m;
        deInv.Tax = 38m;
        deInv.Total = 288m;
        var deOrder = builder.CreateOrder(deInv, warehouse, shippingOption, OrderStatus.Completed);
        var deTaxableLine = builder.CreateLineItem(deOrder, name: "DE Taxable Shirt", quantity: 2, amount: 120m, isTaxable: true, taxRate: 19m);
        var deNonTaxLine = builder.CreateLineItem(deOrder, name: "Zero-Rated Book", quantity: 1, amount: 50m, isTaxable: false, taxRate: 0m);
        builder.CreatePayment(deInv, amount: 288m, currencyCode: "GBP");

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var reason = await CreateReasonAsync("Not needed");

        // (a) Partial 1 unit = £100, full 2 units = £200
        var eligA = await _returnService.GetReturnEligibilityAsync(exemptWithRateInv.Id);
        eligA.LineItems.Single().EffectiveRefundableUnitAmount.ShouldBe(100m);

        var partialRetA = await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
        {
            InvoiceId = exemptWithRateInv.Id,
            ReturnType = ReturnType.StoreCredit,
            AutoApprove = true,
            LineItems = [new CreateReturnLineItemParameters { OriginalLineItemId = exemptLineA.Id, QuantityRequested = 1, ReturnReasonId = reason.Id }]
        });
        partialRetA.Success.ShouldBeTrue();
        partialRetA.ResultObject!.RefundAmount.ShouldBe(100m);

        // (b) Zeroed-rate B2B tax-exempt still strips home VAT via AdjustedSubTotal reconciliation
        var eligB = await _returnService.GetReturnEligibilityAsync(exemptZeroRateInv.Id);
        eligB.LineItems.Single().EffectiveRefundableUnitAmount.ShouldBe(100m);

        var fullRetB = await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
        {
            InvoiceId = exemptZeroRateInv.Id,
            ReturnType = ReturnType.StoreCredit,
            AutoApprove = true,
            LineItems = [new CreateReturnLineItemParameters { OriginalLineItemId = exemptLineB.Id, QuantityRequested = 2, ReturnReasonId = reason.Id }]
        });
        fullRetB.Success.ShouldBeTrue();
        fullRetB.ResultObject!.RefundAmount.ShouldBe(200m);

        // (c) Cross-border DE re-based taxable (£119 x 2 = £238) + non-taxable (£50) = exact £288
        var eligC = await _returnService.GetReturnEligibilityAsync(deInv.Id);
        eligC.LineItems.Single(x => x.LineItemId == deTaxableLine.Id).EffectiveRefundableUnitAmount.ShouldBe(119m);
        eligC.LineItems.Single(x => x.LineItemId == deNonTaxLine.Id).EffectiveRefundableUnitAmount.ShouldBe(50m);

        var fullRetC = await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
        {
            InvoiceId = deInv.Id,
            ReturnType = ReturnType.StoreCredit,
            AutoApprove = true,
            LineItems =
            [
                new CreateReturnLineItemParameters { OriginalLineItemId = deTaxableLine.Id, QuantityRequested = 2, ReturnReasonId = reason.Id },
                new CreateReturnLineItemParameters { OriginalLineItemId = deNonTaxLine.Id, QuantityRequested = 1, ReturnReasonId = reason.Id }
            ]
        });
        fullRetC.Success.ShouldBeTrue();
        fullRetC.ResultObject!.RefundAmount.ShouldBe(288m);
    }

    [Fact]
    public async Task P1_06_MultiLineUnlinkedOrderDiscount_ReconcilesPennyRemainder_NoOverRefund()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse();
        var shippingOption = builder.CreateShippingOption(warehouse: warehouse);
        var customer = builder.CreateCustomer("p106@example.com");

        var invoice = builder.CreateInvoice(customer.Email, total: 20m, customer: customer);
        invoice.PricesIncludeTax = false;
        invoice.SubTotal = 30m;
        invoice.Discount = 10m;
        invoice.AdjustedSubTotal = 20m;
        invoice.Tax = 0m;
        invoice.Total = 20m;

        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Completed);
        var li1 = builder.CreateLineItem(order, name: "SKU A", quantity: 1, amount: 10m, isTaxable: false, taxRate: 0m);
        var li2 = builder.CreateLineItem(order, name: "SKU B", quantity: 1, amount: 10m, isTaxable: false, taxRate: 0m);
        var li3 = builder.CreateLineItem(order, name: "SKU C", quantity: 1, amount: 10m, isTaxable: false, taxRate: 0m);
        builder.CreateOrderLevelDiscount(order, discountAmount: 10m, name: "TENOFF");
        builder.CreatePayment(invoice, amount: 20m, currencyCode: "GBP");

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var reason = await CreateReasonAsync("Changed mind");

        var createRes = await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
        {
            InvoiceId = invoice.Id,
            ReturnType = ReturnType.StoreCredit,
            AutoApprove = true,
            LineItems =
            [
                new CreateReturnLineItemParameters { OriginalLineItemId = li1.Id, QuantityRequested = 1, ReturnReasonId = reason.Id },
                new CreateReturnLineItemParameters { OriginalLineItemId = li2.Id, QuantityRequested = 1, ReturnReasonId = reason.Id },
                new CreateReturnLineItemParameters { OriginalLineItemId = li3.Id, QuantityRequested = 1, ReturnReasonId = reason.Id }
            ]
        });
        createRes.Success.ShouldBeTrue();
        var ret = createRes.ResultObject!;
        ret.RefundAmount.ShouldBe(20.00m);

        (await _returnService.ReceiveReturnAsync(new ReceiveReturnParameters
        {
            ReturnId = ret.Id,
            LineItems = ret.LineItems!.Select(rli => new ReceiveReturnLineItemParameters
            {
                ReturnLineItemId = rli.Id,
                QuantityReceived = 1,
                Condition = ReturnLineItemCondition.New,
                ShouldRestock = false
            }).ToList()
        })).Success.ShouldBeTrue();

        var settle = await _returnService.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = ret.Id,
            ReturnTypeOverride = ReturnType.StoreCredit
        });
        settle.Success.ShouldBeTrue(settle.Messages.FirstOrDefault()?.Message);
        settle.ResultObject!.Status.ShouldBe(ReturnStatus.Completed);
    }

    [Fact]
    public async Task P1_03_CrashRecovery_PreCommittedRefundPaymentOrStoreCredit_ReconcilesWithoutDuplicate()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse();
        var shippingOption = builder.CreateShippingOption(warehouse: warehouse);
        var customer = builder.CreateCustomer("p103@example.com");

        // (a) Monetary refund crash-recovery
        var invA = builder.CreateInvoice(customer.Email, total: 50m, customer: customer);
        invA.SubTotal = 50m;
        invA.Tax = 0m;
        invA.Total = 50m;
        var orderA = builder.CreateOrder(invA, warehouse, shippingOption, OrderStatus.Completed);
        var liA = builder.CreateLineItem(orderA, name: "Crash Shirt", quantity: 1, amount: 50m, isTaxable: false, taxRate: 0m);
        var payA = builder.CreatePayment(invA, amount: 50m, currencyCode: "GBP");

        // (b) Store credit crash-recovery
        var invB = builder.CreateInvoice(customer.Email, total: 40m, customer: customer);
        invB.SubTotal = 40m;
        invB.Tax = 0m;
        invB.Total = 40m;
        var orderB = builder.CreateOrder(invB, warehouse, shippingOption, OrderStatus.Completed);
        var liB = builder.CreateLineItem(orderB, name: "Crash Hat", quantity: 1, amount: 40m, isTaxable: false, taxRate: 0m);
        builder.CreatePayment(invB, amount: 40m, currencyCode: "GBP");

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var reason = await CreateReasonAsync("Damaged");

        // Create & receive Return A
        var retA = (await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
        {
            InvoiceId = invA.Id,
            ReturnType = ReturnType.Refund,
            AutoApprove = true,
            LineItems = [new CreateReturnLineItemParameters { OriginalLineItemId = liA.Id, QuantityRequested = 1, ReturnReasonId = reason.Id }]
        })).ResultObject!;
        (await _returnService.ReceiveReturnAsync(new ReceiveReturnParameters
        {
            ReturnId = retA.Id,
            LineItems = [new ReceiveReturnLineItemParameters { ReturnLineItemId = retA.LineItems!.Single().Id, QuantityReceived = 1, Condition = ReturnLineItemCondition.Damaged, ShouldRestock = false }]
        })).Success.ShouldBeTrue();

        // Simulate crash AFTER PaymentService committed the refund payment, BEFORE Return transitioned to Completed
        var committedRefund = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invA.Id,
            ParentPaymentId = payA.Id,
            Amount = -50m,
            CurrencyCode = "GBP",
            AmountInStoreCurrency = -50m,
            PaymentType = PaymentType.Refund,
            PaymentSuccess = true,
            PaymentProviderAlias = "manual",
            IdempotencyKey = $"return-refund-{retA.Id:N}",
            DateCreated = DateTime.UtcNow
        };
        _fixture.DbContext.Payments.Add(committedRefund);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var retryA = await _returnService.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = retA.Id,
            PaymentId = payA.Id,
            IsManualRefund = true
        });
        retryA.Success.ShouldBeTrue(retryA.Messages.FirstOrDefault()?.Message);
        retryA.ResultObject!.Status.ShouldBe(ReturnStatus.Completed);
        retryA.ResultObject.RefundPaymentId.ShouldBe(committedRefund.Id);
        (await _fixture.DbContext.Payments.CountAsync(p => p.InvoiceId == invA.Id && p.PaymentType == PaymentType.Refund)).ShouldBe(1);

        // Create & receive Return B
        var retB = (await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
        {
            InvoiceId = invB.Id,
            ReturnType = ReturnType.StoreCredit,
            AutoApprove = true,
            LineItems = [new CreateReturnLineItemParameters { OriginalLineItemId = liB.Id, QuantityRequested = 1, ReturnReasonId = reason.Id }]
        })).ResultObject!;
        (await _returnService.ReceiveReturnAsync(new ReceiveReturnParameters
        {
            ReturnId = retB.Id,
            LineItems = [new ReceiveReturnLineItemParameters { ReturnLineItemId = retB.LineItems!.Single().Id, QuantityReceived = 1, Condition = ReturnLineItemCondition.Damaged, ShouldRestock = false }]
        })).Success.ShouldBeTrue();

        // Simulate crash AFTER GiftCardService committed the store credit card & transaction, BEFORE Return transitioned to Completed
        var preCard = (await _giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 40m,
            CurrencyCode = "GBP",
            CardType = GiftCardType.StoreCredit,
            IsReloadable = true,
            IssuedToCustomerId = customer.Id,
            ReturnId = retB.Id,
            ActivateImmediately = true
        })).ResultObject!;

        var cardsBefore = await _fixture.DbContext.GiftCards.CountAsync();
        var retryB = await _returnService.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = retB.Id,
            ReturnTypeOverride = ReturnType.StoreCredit
        });
        retryB.Success.ShouldBeTrue(retryB.Messages.FirstOrDefault()?.Message);
        retryB.ResultObject!.Status.ShouldBe(ReturnStatus.Completed);
        retryB.ResultObject.GiftCardId.ShouldBe(preCard.Id);
        (await _fixture.DbContext.GiftCards.CountAsync()).ShouldBe(cardsBefore);
    }

    [Fact]
    public async Task P1_04_PostCreationChargeback_BlocksMonetaryAndStoreCreditSettlement_AndReducesEligibility()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse();
        var shippingOption = builder.CreateShippingOption(warehouse: warehouse);
        var customer = builder.CreateCustomer("p104@example.com");

        var invoice = builder.CreateInvoice(customer.Email, total: 100m, customer: customer);
        invoice.SubTotal = 100m;
        invoice.Tax = 0m;
        invoice.Total = 100m;
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Completed);
        var li = builder.CreateLineItem(order, name: "Disputed Watch", quantity: 1, amount: 100m, isTaxable: false, taxRate: 0m);
        var pay = builder.CreatePayment(invoice, amount: 100m, currencyCode: "GBP");
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var reason = await CreateReasonAsync("Changed mind");

        var ret = (await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
        {
            InvoiceId = invoice.Id,
            ReturnType = ReturnType.Refund,
            AutoApprove = true,
            LineItems = [new CreateReturnLineItemParameters { OriginalLineItemId = li.Id, QuantityRequested = 1, ReturnReasonId = reason.Id }]
        })).ResultObject!;
        (await _returnService.ReceiveReturnAsync(new ReceiveReturnParameters
        {
            ReturnId = ret.Id,
            LineItems = [new ReceiveReturnLineItemParameters { ReturnLineItemId = ret.LineItems!.Single().Id, QuantityReceived = 1, Condition = ReturnLineItemCondition.New, ShouldRestock = false }]
        })).Success.ShouldBeTrue();

        // Chargeback arrives after RMA creation
        _fixture.DbContext.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            ParentPaymentId = pay.Id,
            Amount = -100m,
            CurrencyCode = "GBP",
            AmountInStoreCurrency = -100m,
            PaymentType = PaymentType.Chargeback,
            PaymentSuccess = true,
            PaymentProviderAlias = "stripe",
            DateCreated = DateTime.UtcNow
        });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var refundAttempt = await _returnService.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = ret.Id,
            PaymentId = pay.Id,
            IsManualRefund = true
        });
        refundAttempt.Success.ShouldBeFalse();

        var creditAttempt = await _returnService.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = ret.Id,
            ReturnTypeOverride = ReturnType.StoreCredit
        });
        creditAttempt.Success.ShouldBeFalse();

        var elig = await _returnService.GetReturnEligibilityAsync(invoice.Id);
        elig.IsEligible.ShouldBeFalse();
        elig.RemainingUnsettledInvoiceAmount.ShouldBe(0m);

        var reloaded = await _returnService.GetReturnAsync(ret.Id);
        reloaded.ShouldNotBeNull();
        var detail = await _returnService.BuildReturnDetailDtoAsync(reloaded!);
        detail.CanRefund.ShouldBeFalse();
    }

    [Fact]
    public async Task P1_07_AutoReuseStoreCredit_NeverCreditsDifferentCustomerSharingBillingEmail()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse();
        var shippingOption = builder.CreateShippingOption(warehouse: warehouse);

        // Two distinct customers sharing a corporate AP billing/recipient email
        var sharedEmail = "ap@shared-corp.example.com";
        var customerA = builder.CreateCustomer("alice-a@shared-corp.example.com", "Alice", "DeptA");
        var customerB = builder.CreateCustomer("bob-b@shared-corp.example.com", "Bob", "DeptB");

        var invA = builder.CreateInvoice(sharedEmail, total: 40m, customer: customerA);
        invA.BillingAddress.Email = sharedEmail;
        invA.SubTotal = 40m;
        invA.Tax = 0m;
        invA.Total = 40m;
        var orderA = builder.CreateOrder(invA, warehouse, shippingOption, OrderStatus.Completed);
        var liA = builder.CreateLineItem(orderA, name: "Office Chair", quantity: 1, amount: 40m, isTaxable: false, taxRate: 0m);
        builder.CreatePayment(invA, amount: 40m, currencyCode: "GBP");

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var reason = await CreateReasonAsync("Damaged");

        // Customer B owns an active reloadable Store Credit card with the same email
        var cardB = (await _giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 10m,
            CurrencyCode = "GBP",
            CardType = GiftCardType.StoreCredit,
            IsReloadable = true,
            IssuedToCustomerId = customerB.Id,
            RecipientEmail = sharedEmail,
            ActivateImmediately = true
        })).ResultObject!;

        var retA = (await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
        {
            InvoiceId = invA.Id,
            ReturnType = ReturnType.StoreCredit,
            AutoApprove = true,
            LineItems = [new CreateReturnLineItemParameters { OriginalLineItemId = liA.Id, QuantityRequested = 1, ReturnReasonId = reason.Id }]
        })).ResultObject!;
        (await _returnService.ReceiveReturnAsync(new ReceiveReturnParameters
        {
            ReturnId = retA.Id,
            LineItems = [new ReceiveReturnLineItemParameters { ReturnLineItemId = retA.LineItems!.Single().Id, QuantityReceived = 1, Condition = ReturnLineItemCondition.Damaged, ShouldRestock = false }]
        })).Success.ShouldBeTrue();

        // Detail view for Customer A must NOT suggest Customer B's card
        var reloadedRetA = await _returnService.GetReturnAsync(retA.Id);
        reloadedRetA.ShouldNotBeNull();
        var detailBefore = await _returnService.BuildReturnDetailDtoAsync(reloadedRetA!);
        detailBefore.CustomerStoreCreditCards.ShouldNotContain(c => c.Id == cardB.Id);

        // Settling without explicit GiftCardId must issue a NEW card for Customer A, NOT reload Customer B's card
        var settle = await _returnService.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = retA.Id,
            ReturnTypeOverride = ReturnType.StoreCredit
        });
        settle.Success.ShouldBeTrue(settle.Messages.FirstOrDefault()?.Message);
        settle.ResultObject!.GiftCardId.ShouldNotBeNull();
        settle.ResultObject.GiftCardId.ShouldNotBe(cardB.Id);

        _fixture.DbContext.ChangeTracker.Clear();
        var cardBAfter = await _fixture.DbContext.GiftCards.AsNoTracking().SingleAsync(c => c.Id == cardB.Id);
        cardBAfter.CurrentBalance.ShouldBe(10m);

        var cardAAfter = await _fixture.DbContext.GiftCards.AsNoTracking().SingleAsync(c => c.Id == settle.ResultObject.GiftCardId!.Value);
        cardAAfter.IssuedToCustomerId.ShouldBe(customerA.Id);
        cardAAfter.CurrentBalance.ShouldBe(40m);
    }

    [Fact]
    public async Task P1_08_MultiStore_CreateNonClonedStore_ImmediatelySeedsSevenDefaultReturnReasons()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();

        var createStoreRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "EU Store",
            StoreKey = "eu-store",
            StoreCurrencyCode = "EUR",
            DefaultShippingCountry = "DE",
            CloneFromStoreId = null
        });
        createStoreRes.Success.ShouldBeTrue(createStoreRes.Messages.FirstOrDefault()?.Message);
        var euStore = createStoreRes.ResultObject!;

        using (storeContext.BeginScope(euStore.Id, euStore.StoreKey, isDefaultStore: false))
        {
            var reasons = await _returnService.GetReturnReasonsAsync(activeOnly: true);
            reasons.Count.ShouldBe(7);
            reasons.ShouldAllBe(r => r.StoreId == euStore.Id && r.IsActive);
        }
    }

    [Fact]
    public async Task P1_09_And_P2_01_QueryReturns_CaseInsensitiveSearchOnSqlite_AndMultiStatusGroupFilter()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse();
        var shippingOption = builder.CreateShippingOption(warehouse: warehouse);

        var alice = builder.CreateCustomer("alice@example.com", "Alice", "Wonderland");
        var bob = builder.CreateCustomer("bob@example.com", "Bob", "Builder");
        var charlie = builder.CreateCustomer("charlie@example.com", "Charlie", "Day");

        LineItem SeedPaidOrder(Core.Customers.Models.Customer c, string itemName)
        {
            var inv = builder.CreateInvoice(c.Email, total: 50m, customer: c);
            inv.SubTotal = 50m;
            inv.Tax = 0m;
            inv.Total = 50m;
            var ord = builder.CreateOrder(inv, warehouse, shippingOption, OrderStatus.Completed);
            var li = builder.CreateLineItem(ord, name: itemName, quantity: 1, amount: 50m, isTaxable: false, taxRate: 0m);
            builder.CreatePayment(inv, amount: 50m, currencyCode: "GBP");
            return li;
        }

        var liAlice = SeedPaidOrder(alice, "Alice Hat");
        var liBob = SeedPaidOrder(bob, "Bob Hammer");
        var liCharlie = SeedPaidOrder(charlie, "Charlie Boots");
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var reason = await CreateReasonAsync("Wrong size");

        var rAlice = (await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
        {
            InvoiceId = liAlice.Order!.InvoiceId,
            ReturnType = ReturnType.Refund,
            LineItems = [new CreateReturnLineItemParameters { OriginalLineItemId = liAlice.Id, QuantityRequested = 1, ReturnReasonId = reason.Id }]
        })).ResultObject!;

        var rBob = (await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
        {
            InvoiceId = liBob.Order!.InvoiceId,
            ReturnType = ReturnType.Refund,
            LineItems = [new CreateReturnLineItemParameters { OriginalLineItemId = liBob.Id, QuantityRequested = 1, ReturnReasonId = reason.Id }]
        })).ResultObject!;
        // Force Bob's return to ReturnStatus.Pending (legacy/alternate pending state)
        await _fixture.DbContext.Returns.Where(r => r.Id == rBob.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, ReturnStatus.Pending));

        var rCharlie = (await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
        {
            InvoiceId = liCharlie.Order!.InvoiceId,
            ReturnType = ReturnType.Refund,
            AutoApprove = true,
            LineItems = [new CreateReturnLineItemParameters { OriginalLineItemId = liCharlie.Id, QuantityRequested = 1, ReturnReasonId = reason.Id }]
        })).ResultObject!;
        (await _returnService.ReceiveReturnAsync(new ReceiveReturnParameters
        {
            ReturnId = rCharlie.Id,
            LineItems = [new ReceiveReturnLineItemParameters { ReturnLineItemId = rCharlie.LineItems!.Single().Id, QuantityReceived = 1, Condition = ReturnLineItemCondition.New, ShouldRestock = false }]
        })).Success.ShouldBeTrue();

        // Case-insensitive search on SQLite: lowercase "rma-" matches uppercase "RMA-..."
        var rmaSearch = await _returnService.QueryReturnsAsync(new ReturnQueryParameters { Search = "rma-" });
        rmaSearch.TotalItems.ShouldBe(3);

        var aliceSearch = await _returnService.QueryReturnsAsync(new ReturnQueryParameters { Search = "alice" });
        aliceSearch.TotalItems.ShouldBe(1);
        aliceSearch.Items.Single().Id.ShouldBe(rAlice.Id);

        // Multi-status filter matches stats.RequestedCount (Requested + Pending)
        var stats = await _returnService.GetReturnStatsAsync();
        stats.RequestedCount.ShouldBe(2);

        var pendingGroup = await _returnService.QueryReturnsAsync(new ReturnQueryParameters
        {
            Statuses = [ReturnStatus.Requested, ReturnStatus.Pending]
        });
        pendingGroup.TotalItems.ShouldBe(2);
        pendingGroup.Items.Select(x => x.Id).ShouldContain(rAlice.Id);
        pendingGroup.Items.Select(x => x.Id).ShouldContain(rBob.Id);
    }

    [Fact]
    public async Task P2_04_AllStoresStats_ConvertsHeterogeneousStoreCurrenciesViaExchangeRateCache()
    {
        var storeFactory = new MerchelloStoreFactory();
        var storeContext = _fixture.GetService<IStoreContext>();

        var ukStore = await _fixture.DbContext.MerchelloStores.FirstOrDefaultAsync(s => s.IsDefault);
        if (ukStore == null)
        {
            ukStore = storeFactory.CreateStore("uk", "UK Store", "GBP", "GB", isDefault: true);
            _fixture.DbContext.MerchelloStores.Add(ukStore);
        }
        else
        {
            ukStore.StoreCurrencyCode = "GBP";
        }

        var usStore = storeFactory.CreateStore("us", "US Store", "USD", "US", isDefault: false);
        _fixture.DbContext.MerchelloStores.Add(usStore);
        await _fixture.DbContext.SaveChangesAsync();

        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("fx@example.com");
        var ukInv = builder.CreateInvoice(customer.Email, total: 100m, customer: customer);
        ukInv.StoreId = ukStore.Id;
        ukInv.CurrencyCode = "GBP";
        ukInv.StoreCurrencyCode = "GBP";
        var usInv = builder.CreateInvoice(customer.Email, total: 100m, customer: customer);
        usInv.StoreId = usStore.Id;
        usInv.CurrencyCode = "USD";
        usInv.StoreCurrencyCode = "USD";
        await builder.SaveChangesAsync();

        _fixture.DbContext.Returns.AddRange(
            new Return
            {
                Id = Guid.NewGuid(),
                InvoiceId = ukInv.Id,
                CustomerId = customer.Id,
                StoreId = ukStore.Id,
                RmaNumber = "RMA-UK-001",
                Status = ReturnStatus.Completed,
                ReturnType = ReturnType.Refund,
                CurrencyCode = "GBP",
                RefundAmount = 100m,
                RefundAmountInStoreCurrency = 100m,
                RestockingFee = 10m,
                DateCreated = DateTime.UtcNow,
                DateUpdated = DateTime.UtcNow
            },
            new Return
            {
                Id = Guid.NewGuid(),
                InvoiceId = usInv.Id,
                CustomerId = customer.Id,
                StoreId = usStore.Id,
                RmaNumber = "RMA-US-001",
                Status = ReturnStatus.Completed,
                ReturnType = ReturnType.Refund,
                CurrencyCode = "USD",
                RefundAmount = 100m,
                RefundAmountInStoreCurrency = 100m,
                RestockingFee = 20m,
                DateCreated = DateTime.UtcNow,
                DateUpdated = DateTime.UtcNow
            });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var fxCache = new Mock<IExchangeRateCache>();
        fxCache.Setup(c => c.GetRateAsync("GBP", "USD", It.IsAny<CancellationToken>())).ReturnsAsync(1.25m);
        fxCache.Setup(c => c.GetRateAsync("USD", "USD", It.IsAny<CancellationToken>())).ReturnsAsync(1m);
        fxCache.Setup(c => c.GetRateAsync("USD", "GBP", It.IsAny<CancellationToken>())).ReturnsAsync(0.80m);
        fxCache.Setup(c => c.GetRateAsync("GBP", "GBP", It.IsAny<CancellationToken>())).ReturnsAsync(1m);

        var returnServiceWithFx = new ReturnService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<ReturnFactory>(),
            _fixture.GetService<PaymentFactory>(),
            _fixture.GetService<IPaymentService>(),
            _fixture.GetService<IGiftCardService>(),
            _fixture.GetService<IInventoryService>(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            _fixture.GetService<ILogger<ReturnService>>(),
            storeContext: storeContext,
            multiStoreService: _fixture.GetService<IMerchelloMultiStoreService>(),
            refundAuthorizationService: _fixture.GetService<IRefundAuthorizationService>(),
            storeSettingsService: _fixture.GetService<IMerchelloStoreSettingsService>(),
            paymentProviderManager: _fixture.GetService<IPaymentProviderManager>(),
            exchangeRateCache: fxCache.Object);

        using (storeContext.BeginAllStoresScope())
        {
            var stats = await returnServiceWithFx.GetReturnStatsAsync();
            stats.CompletedCount.ShouldBe(2);
            // Fixture reporting currency is USD: $100 + (£100 * 1.25) = $225.00 (NOT raw un-converted 200!)
            stats.StoreCurrencyCode.ShouldBe("USD");
            stats.TotalRefundedInStoreCurrency.ShouldBe(225.00m);
            // $20 + (£10 * 1.25) = $32.50
            stats.TotalRestockingFeesInStoreCurrency.ShouldBe(32.50m);
        }
    }

    [Fact]
    public async Task P0_03_P2_05_P2_06_P3_01_P3_03_SecurityEmailExchangeMaskAndConfigSyncGuardrails()
    {
        // P0-03: return.refunded is classified as a sensitive email topic (Store Credit code redaction)
        EmailService.IsSensitiveBodyTopic(Constants.EmailTopics.ReturnRefunded).ShouldBeTrue();

        // P2-05 (a): EmailService extracts Invoice.Culture from Return notifications
        var extractMethod = typeof(EmailService).GetMethod(
            "ExtractNotificationCulture",
            BindingFlags.Static | BindingFlags.NonPublic);
        extractMethod.ShouldNotBeNull();
        var frReturn = new Return
        {
            Id = Guid.NewGuid(),
            Invoice = new Invoice { Id = Guid.NewGuid(), Culture = "fr-FR" }
        };
        var extractedCulture = extractMethod!.Invoke(null, [new ReturnRefundedNotification(frReturn, 50m)]) as string;
        extractedCulture.ShouldBe("fr-FR");

        // P2-05 (b): GiftCardActivatedNotification suppresses duplicate gift_card.delivered for return-issued StoreCredit when return.refunded is enabled
        var mockConfigService = new Mock<IEmailConfigurationService>();
        mockConfigService
            .Setup(c => c.GetEnabledByTopicAsync(Constants.EmailTopics.ReturnRefunded, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new EmailConfiguration { Id = Guid.NewGuid(), Topic = Constants.EmailTopics.ReturnRefunded, Enabled = true }]);
        var mockEmailService = new Mock<IEmailService>();
        var handler = new EmailNotificationHandler(
            mockConfigService.Object,
            mockEmailService.Object,
            Options.Create(new EmailSettings()),
            _fixture.GetService<ILogger<EmailNotificationHandler>>());

        var returnCreditCard = new GiftCard
        {
            Id = Guid.NewGuid(),
            CardType = GiftCardType.StoreCredit,
            ExtendedData = new Dictionary<string, object> { ["_TransientReturnId"] = Guid.NewGuid().ToString() }
        };
        await handler.HandleAsync(new GiftCardActivatedNotification(returnCreditCard), CancellationToken.None);
        mockEmailService.Verify(
            e => e.QueueDeliveryAsync(
                It.IsAny<EmailConfiguration>(),
                It.IsAny<GiftCardActivatedNotification>(),
                It.IsAny<Guid?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);

        // P3-01: GiftCardService.MaskCode preserves SC- and GC- prefixes
        _giftCardService.MaskCode("SC-ABCD-EFGH-1234").ShouldBe("SC-****-1234");
        _giftCardService.MaskCode("GC-ABCD-EFGH-5678").ShouldBe("GC-****-5678");

        // P2-06: ExchangeInvoiceId rejects self-link AND cross-store invoice in All Stores mode
        var storeFactory = new MerchelloStoreFactory();
        var storeContext = _fixture.GetService<IStoreContext>();
        var storeA = await _fixture.DbContext.MerchelloStores.FirstOrDefaultAsync(s => s.IsDefault)
            ?? storeFactory.CreateStore("store-a", "Store A", "GBP", "GB", isDefault: true);
        if (_fixture.DbContext.Entry(storeA).State == EntityState.Detached)
        {
            _fixture.DbContext.MerchelloStores.Add(storeA);
        }
        var storeB = storeFactory.CreateStore("store-b", "Store B", "GBP", "GB", isDefault: false);
        _fixture.DbContext.MerchelloStores.Add(storeB);
        await _fixture.DbContext.SaveChangesAsync();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse();
        var shippingOption = builder.CreateShippingOption(warehouse: warehouse);
        var customer = builder.CreateCustomer("exch@example.com");

        var invA = builder.CreateInvoice(customer.Email, total: 50m, customer: customer);
        invA.StoreId = storeA.Id;
        invA.SubTotal = 50m;
        invA.Tax = 0m;
        invA.Total = 50m;
        var ordA = builder.CreateOrder(invA, warehouse, shippingOption, OrderStatus.Completed);
        var liA = builder.CreateLineItem(ordA, name: "Orig Item", quantity: 1, amount: 50m, isTaxable: false, taxRate: 0m);
        builder.CreatePayment(invA, amount: 50m, currencyCode: "GBP");

        var invB = builder.CreateInvoice(customer.Email, total: 50m, customer: customer);
        invB.StoreId = storeB.Id;
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var reason = await CreateReasonAsync("Wrong size");
        Return exchRet;
        using (storeContext.BeginScope(storeA.Id, storeA.StoreKey, isDefaultStore: true))
        {
            exchRet = (await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
            {
                InvoiceId = invA.Id,
                ReturnType = ReturnType.Exchange,
                AutoApprove = true,
                LineItems = [new CreateReturnLineItemParameters { OriginalLineItemId = liA.Id, QuantityRequested = 1, ReturnReasonId = reason.Id }]
            })).ResultObject!;
            (await _returnService.ReceiveReturnAsync(new ReceiveReturnParameters
            {
                ReturnId = exchRet.Id,
                LineItems = [new ReceiveReturnLineItemParameters { ReturnLineItemId = exchRet.LineItems!.Single().Id, QuantityReceived = 1, Condition = ReturnLineItemCondition.New, ShouldRestock = false }]
            })).Success.ShouldBeTrue();
        }

        using (storeContext.BeginAllStoresScope())
        {
            var selfLink = await _returnService.ProcessRefundAsync(new ProcessReturnRefundParameters
            {
                ReturnId = exchRet.Id,
                ReturnTypeOverride = ReturnType.Exchange,
                ExchangeInvoiceId = invA.Id
            });
            selfLink.Success.ShouldBeFalse();

            var crossStore = await _returnService.ProcessRefundAsync(new ProcessReturnRefundParameters
            {
                ReturnId = exchRet.Id,
                ReturnTypeOverride = ReturnType.Exchange,
                ExchangeInvoiceId = invB.Id
            });
            crossStore.Success.ShouldBeFalse();
        }

        // P3-03: Config Sync validates Returns policy identically to Store Settings
        using (storeContext.BeginScope(storeA.Id, storeA.StoreKey, isDefaultStore: true))
        {
            var snapshot = await _configSyncService.ExportAsync();
            snapshot.StoreSettings!.Returns!.EnableCustomerSelfServiceReturns = true;
            snapshot.StoreSettings.Returns.AllowRefundResolution = false;
            snapshot.StoreSettings.Returns.AllowStoreCreditResolution = false;
            snapshot.StoreSettings.Returns.AllowExchangeResolution = false;

            var invalidResolutions = await _configSyncService.ImportAsync(new ConfigSyncImportRequestDto
            {
                Snapshot = snapshot,
                DryRun = true,
                IncludeStoreSettings = true
            });
            invalidResolutions.Success.ShouldBeFalse();

            snapshot.StoreSettings.Returns.AllowRefundResolution = true;
            snapshot.StoreSettings.Returns.ReturnAddressOverride = new string('X', 2001);
            var invalidAddressLen = await _configSyncService.ImportAsync(new ConfigSyncImportRequestDto
            {
                Snapshot = snapshot,
                DryRun = true,
                IncludeStoreSettings = true
            });
            invalidAddressLen.Success.ShouldBeFalse();
        }
    }

    [Fact]
    public async Task P3_04_ReturnRestock_TriggersPhase8BackorderPromotion()
    {
        var checkoutService = _fixture.GetService<ICheckoutService>();
        var invoiceService = _fixture.GetService<IInvoiceService>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Primary Warehouse", "US");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        builder.AddServiceRegion(warehouse, "US");
        var taxGroup = builder.CreateTaxGroup("Zero", 0m);
        var productType = builder.CreateProductType("Apparel", "apparel");
        var root = builder.CreateProductRoot("Limited Edition Jacket", taxGroup, productType);
        builder.AddWarehouseToProductRoot(root, warehouse, 1);
        var variant = builder.CreateProduct("Limited Edition Jacket", root, price: 100m);
        variant.Sku = "LE-JKT-01";
        var pw = builder.CreateProductWarehouse(variant, warehouse, stock: 0, trackStock: true);
        pw.AllowBackorder = true;
        pw.BackorderLimit = 5;

        // Order 1 (previously fulfilled and shipped)
        var buyer1 = builder.CreateCustomer("buyer1@example.com");
        var inv1 = builder.CreateInvoice(buyer1.Email, total: 100m, customer: buyer1);
        inv1.SubTotal = 100m;
        inv1.Tax = 0m;
        inv1.Total = 100m;
        var ord1 = builder.CreateOrder(inv1, warehouse, shippingOption, OrderStatus.Completed);
        ord1.ShippedDate = DateTime.UtcNow.AddDays(-3);
        var li1 = builder.CreateLineItem(ord1, product: variant, name: "Limited Edition Jacket", quantity: 1, amount: 100m, isTaxable: false, taxRate: 0m);
        builder.CreatePayment(inv1, amount: 100m, currencyCode: "USD");

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Order 2 placed while stock = 0 -> enters Phase 8 AwaitingStock queue
        var basket = checkoutService.CreateBasket("USD", "$");
        var basketLine = checkoutService.CreateLineItem(variant, 1);
        await checkoutService.AddToBasketAsync(basket, basketLine, "US");
        await checkoutService.CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = "US" });
        var billingAddr = new Core.Locality.Models.Address
        {
            Name = "Backorder Buyer",
            AddressOne = "100 Main St",
            TownCity = "Austin",
            Country = "United States",
            CountryCode = "US",
            PostalCode = "78701",
            Email = "buyer2@example.com"
        };
        var shippingAddr = new Core.Locality.Models.Address
        {
            Name = "Backorder Buyer",
            AddressOne = "100 Main St",
            TownCity = "Austin",
            Country = "United States",
            CountryCode = "US",
            PostalCode = "78701",
            Email = "buyer2@example.com"
        };
        basket.BillingAddress = billingAddr;
        basket.ShippingAddress = shippingAddr;
        var session = new CheckoutSession { BasketId = basket.Id, BillingAddress = billingAddr, ShippingAddress = shippingAddr };
        var groups = await checkoutService.GetOrderGroupsAsync(new GetOrderGroupsParameters { Basket = basket, Session = session });
        groups.Success.ShouldBeTrue();
        session.SelectedShippingOptions = groups.Groups.ToDictionary(g => g.GroupId, _ => $"so:{shippingOption.Id}");
        var backorderInvRes = await invoiceService.CreateOrderFromBasketAsync(basket, session);
        backorderInvRes.Success.ShouldBeTrue(string.Join("; ", backorderInvRes.Messages.Select(m => m.Message)));
        var backorderInvoice = backorderInvRes.ResultObject!;
        var paymentService = _fixture.GetService<IPaymentService>();
        var backorderPayRes = await paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = backorderInvoice.Id,
            ProviderAlias = "manual",
            TransactionId = "txn-rma-bo-2",
            Amount = backorderInvoice.Total
        });
        backorderPayRes.Success.ShouldBeTrue(string.Join("; ", backorderPayRes.Messages.Select(m => m.Message)));
        var backorderOrder = backorderInvoice.Orders!.Single();
        backorderOrder.Status.ShouldBe(OrderStatus.AwaitingStock);

        // Buyer 1 returns & restocks 1 unit -> StockAdjustedNotification promotes Order 2 to ReadyToFulfill!
        var reason = await CreateReasonAsync("Too small");
        var ret = (await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
        {
            InvoiceId = inv1.Id,
            ReturnType = ReturnType.Refund,
            AutoApprove = true,
            LineItems = [new CreateReturnLineItemParameters { OriginalLineItemId = li1.Id, QuantityRequested = 1, ReturnReasonId = reason.Id }]
        })).ResultObject!;

        var receiveRes = await _returnService.ReceiveReturnAsync(new ReceiveReturnParameters
        {
            ReturnId = ret.Id,
            AutoRestock = false,
            LineItems = [new ReceiveReturnLineItemParameters { ReturnLineItemId = ret.LineItems!.Single().Id, QuantityReceived = 1, Condition = ReturnLineItemCondition.New, ShouldRestock = true }]
        });
        receiveRes.Success.ShouldBeTrue();

        var restockRes = await _returnService.RestockItemsAsync(new RestockReturnItemsParameters
        {
            ReturnId = ret.Id,
            LineItems = [new RestockReturnLineItemParameters { ReturnLineItemId = ret.LineItems!.Single().Id, QuantityToRestock = 1, WarehouseId = warehouse.Id }]
        });
        restockRes.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var promotedOrder = await _fixture.DbContext.Orders.AsNoTracking().SingleAsync(o => o.Id == backorderOrder.Id);
        promotedOrder.Status.ShouldBe(OrderStatus.ReadyToFulfill);
    }
}
