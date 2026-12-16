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
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.ConfigSync.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Returns.Factories;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Core.Returns.Services.Parameters;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Services.Interfaces;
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
            snapshot.StoreSettings.Returns.ShouldNotBeNull();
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
}
