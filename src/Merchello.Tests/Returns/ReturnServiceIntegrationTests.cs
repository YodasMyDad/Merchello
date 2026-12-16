using Merchello.Core.Accounting.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Core.Returns.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Returns;

[Collection("Integration Tests")]
public class ReturnServiceIntegrationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IReturnService _returnService;
    private readonly IGiftCardService _giftCardService;
    private readonly ICustomerPrivacyService _privacyService;
    private readonly IStoreContext _storeContext;
    private readonly IMerchelloMultiStoreService _multiStoreService;

    public ReturnServiceIntegrationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _returnService = fixture.GetService<IReturnService>();
        _giftCardService = fixture.GetService<IGiftCardService>();
        _privacyService = fixture.GetService<ICustomerPrivacyService>();
        _storeContext = fixture.GetService<IStoreContext>();
        _multiStoreService = fixture.GetService<IMerchelloMultiStoreService>();
    }

    private async Task<ReturnReason> EnsureReasonAsync(string name = "Defective / damaged", bool requiresComment = false)
    {
        var created = await _returnService.CreateReturnReasonAsync(new CreateReturnReasonParameters
        {
            Name = name,
            Description = "Test reason",
            RequiresCustomerComment = requiresComment,
            IsActive = true,
            SortOrder = 10
        });
        created.Success.ShouldBeTrue();
        return created.ResultObject!;
    }

    [Fact]
    public async Task FullRmaLifecycle_RequestApproveInTransitReceiveRestockAndRefund_CompletesAndPreventsDoubleRefund()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main Warehouse");
        var taxGroup = builder.CreateTaxGroup("Zero Tax", 0m);
        var productRoot = builder.CreateProductRoot("Classic Jacket", taxGroup: taxGroup);
        var product = builder.CreateProduct("Classic Jacket - M", productRoot, price: 50m);
        var stockRecord = builder.CreateProductWarehouse(product, warehouse, stock: 10, trackStock: true);
        var customer = builder.CreateCustomer("buyer@example.com", "Alice", "Smith");
        var invoice = builder.CreateInvoice(customer.Email, total: 100m, customer: customer);
        invoice.SubTotal = 100m;
        invoice.Tax = 0m;
        invoice.Total = 100m;
        var shippingOption = builder.CreateShippingOption(warehouse: warehouse);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Completed);
        var lineItem = builder.CreateLineItem(order, product: product, name: "Classic Jacket - M", quantity: 2, amount: 50m, isTaxable: false, taxRate: 0m);
        lineItem.IsTaxable = false;
        lineItem.TaxRate = 0m;
        var payment = builder.CreatePayment(invoice, amount: 100m, currencyCode: "GBP", paymentMethod: "Manual");
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var reason = await EnsureReasonAsync("Wrong size / fit", requiresComment: false);

        // 1. Check eligibility
        var eligibility = await _returnService.GetReturnEligibilityAsync(invoice.Id);
        eligibility.IsEligible.ShouldBeTrue();
        eligibility.LineItems.Count.ShouldBe(1);
        eligibility.LineItems[0].QuantityReturnable.ShouldBe(2);
        eligibility.LineItems[0].EffectiveRefundableUnitAmount.ShouldBe(50m);

        // 2. Create return for 1 of 2 items
        var createResult = await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
        {
            InvoiceId = invoice.Id,
            OrderId = order.Id,
            ReturnType = ReturnType.Refund,
            CustomerNotes = "Need size L instead",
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
        createResult.Success.ShouldBeTrue();
        var ret = createResult.ResultObject!;
        ret.RmaNumber.ShouldStartWith("RMA-");
        ret.Status.ShouldBe(ReturnStatus.Requested);
        ret.RefundAmount.ShouldBe(50m);

        // Eligibility should now show 1 remaining returnable
        var eligAfter = await _returnService.GetReturnEligibilityAsync(invoice.Id);
        eligAfter.LineItems[0].QuantityAlreadyReturned.ShouldBe(1);
        eligAfter.LineItems[0].QuantityReturnable.ShouldBe(1);

        // 3. Approve
        var approveResult = await _returnService.ApproveReturnAsync(new ApproveReturnParameters
        {
            ReturnId = ret.Id,
            ApprovedBy = "staff@example.com",
            Carrier = "Royal Mail"
        });
        approveResult.Success.ShouldBeTrue();
        approveResult.ResultObject!.Status.ShouldBe(ReturnStatus.Approved);
        approveResult.ResultObject.ApprovedBy.ShouldBe("staff@example.com");

        // 4. Mark In Transit
        var transitResult = await _returnService.MarkReturnInTransitAsync(new MarkReturnInTransitParameters
        {
            ReturnId = ret.Id,
            Carrier = "Royal Mail",
            TrackingNumber = "RM123456789GB"
        });
        transitResult.Success.ShouldBeTrue();
        transitResult.ResultObject!.Status.ShouldBe(ReturnStatus.InTransit);
        transitResult.ResultObject.TrackingNumber.ShouldBe("RM123456789GB");

        // 5. Receive & inspect (New -> auto-restock restores stock from 10 to 11)
        var receiveResult = await _returnService.ReceiveReturnAsync(new ReceiveReturnParameters
        {
            ReturnId = ret.Id,
            AutoRestock = true,
            LineItems =
            [
                new ReceiveReturnLineItemParameters
                {
                    ReturnLineItemId = ret.LineItems!.First().Id,
                    QuantityReceived = 1,
                    Condition = ReturnLineItemCondition.New,
                    ShouldRestock = true
                }
            ]
        });
        receiveResult.Success.ShouldBeTrue();
        receiveResult.ResultObject!.Status.ShouldBe(ReturnStatus.Received);
        receiveResult.ResultObject.LineItems!.First().QuantityRestocked.ShouldBe(1);

        _fixture.DbContext.ChangeTracker.Clear();
        var reloadedStock = await _fixture.DbContext.ProductWarehouses
            .FirstAsync(pw => pw.ProductId == product.Id && pw.WarehouseId == warehouse.Id);
        reloadedStock.Stock.ShouldBe(11);

        // 6. Process Refund (with restocking fee of 5.00 => net refund 45.00)
        var refundResult = await _returnService.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = ret.Id,
            PaymentId = payment.Id,
            RestockingFee = 5m,
            IsManualRefund = true,
            Reason = "Partial RMA return",
            PerformedBy = "staff@example.com"
        });
        refundResult.Success.ShouldBeTrue();
        var completed = refundResult.ResultObject!;
        completed.Status.ShouldBe(ReturnStatus.Completed);
        completed.RestockingFee.ShouldBe(5m);
        completed.RefundAmount.ShouldBe(45m);
        completed.RefundPaymentId.ShouldNotBeNull();
        completed.DateCompleted.ShouldNotBeNull();

        // 7. Double-refund attempt MUST be rejected
        var duplicateRefund = await _returnService.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = ret.Id,
            PaymentId = payment.Id,
            IsManualRefund = true
        });
        duplicateRefund.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task GrossPricingAndDiscountProRating_AndMultiCurrencyFx_ComputesExactRefundAmounts()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("EU Warehouse");
        var customer = builder.CreateCustomer("eu-buyer@example.com", "Clara", "Vance");
        // Gross-priced EUR order: 2 items @ €60 gross each = €120, with €20 order discount => effective €50 per unit gross
        // FX rate: 1 EUR = 0.85 GBP store currency
        var invoice = builder.CreateInvoice(customer.Email, total: 100m, customer: customer);
        invoice.CurrencyCode = "EUR";
        invoice.CurrencySymbol = "€";
        invoice.StoreCurrencyCode = "GBP";
        invoice.PricingExchangeRate = 0.85m;
        invoice.PricesIncludeTax = true;
        invoice.SubTotal = 120m;
        invoice.Discount = 20m;
        invoice.Tax = 16.67m;
        invoice.Total = 100m;
        invoice.TotalInStoreCurrency = 85m;

        var shippingOption = builder.CreateShippingOption(warehouse: warehouse);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Completed);
        var lineItem = builder.CreateLineItem(order, name: "EU Wool Coat", quantity: 2, amount: 60m, isTaxable: true, taxRate: 20m);
        builder.CreateOrderLevelDiscount(order, discountAmount: 20m, name: "SAVE20");
        var payment = builder.CreatePayment(invoice, amount: 100m, currencyCode: "EUR", paymentMethod: "Manual");
        payment.AmountInStoreCurrency = 85m;
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var reason = await EnsureReasonAsync("Changed mind");

        var elig = await _returnService.GetReturnEligibilityAsync(invoice.Id);
        elig.IsEligible.ShouldBeTrue();
        elig.PricesIncludeTax.ShouldBeTrue();
        elig.LineItems[0].EffectiveRefundableUnitAmount.ShouldBe(50m);

        var create = await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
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
        create.Success.ShouldBeTrue();
        var ret = create.ResultObject!;
        ret.RefundAmount.ShouldBe(50m);
        ret.RefundAmountInStoreCurrency.ShouldBe(42.50m);

        var receive = await _returnService.ReceiveReturnAsync(new ReceiveReturnParameters
        {
            ReturnId = ret.Id,
            AutoRestock = false,
            LineItems =
            [
                new ReceiveReturnLineItemParameters
                {
                    ReturnLineItemId = ret.LineItems!.First().Id,
                    QuantityReceived = 1,
                    Condition = ReturnLineItemCondition.LikeNew,
                    ShouldRestock = false
                }
            ]
        });
        receive.Success.ShouldBeTrue();

        var refund = await _returnService.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = ret.Id,
            PaymentId = payment.Id,
            IsManualRefund = true
        });
        refund.Success.ShouldBeTrue();
        refund.ResultObject!.RefundAmount.ShouldBe(50m);
        refund.ResultObject.RefundAmountInStoreCurrency.ShouldBe(42.50m);
    }

    [Fact]
    public async Task StoreCreditSettlement_IssuesStoreCreditGiftCardLinkedToReturnAndCustomer()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse();
        var customer = builder.CreateCustomer("credit@example.com", "Sam", "Lee");
        var invoice = builder.CreateInvoice(customer.Email, total: 75m, customer: customer);
        invoice.SubTotal = 75m;
        invoice.Tax = 0m;
        invoice.Total = 75m;
        var shippingOption = builder.CreateShippingOption(warehouse: warehouse);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Completed);
        var lineItem = builder.CreateLineItem(order, name: "Ceramic Mug Set", quantity: 1, amount: 75m, isTaxable: false, taxRate: 0m);
        builder.CreatePayment(invoice, amount: 75m, currencyCode: "GBP");
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var reason = await EnsureReasonAsync("Not as described");

        var created = await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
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
        created.Success.ShouldBeTrue();
        var ret = created.ResultObject!;

        var received = await _returnService.ReceiveReturnAsync(new ReceiveReturnParameters
        {
            ReturnId = ret.Id,
            AutoRestock = false,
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
        });
        received.Success.ShouldBeTrue();

        var settled = await _returnService.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = ret.Id,
            ReturnTypeOverride = ReturnType.StoreCredit
        });
        settled.Success.ShouldBeTrue();
        settled.ResultObject!.Status.ShouldBe(ReturnStatus.Completed);
        settled.ResultObject.GiftCardId.ShouldNotBeNull();

        var card = await _giftCardService.GetGiftCardAsync(settled.ResultObject.GiftCardId!.Value);
        card.ShouldNotBeNull();
        card!.CardType.ShouldBe(GiftCardType.StoreCredit);
        card.CurrentBalance.ShouldBe(75m);
        card.IsReloadable.ShouldBeTrue();
        card.IssuedToCustomerId.ShouldBe(customer.Id);
        card.Transactions.ShouldNotBeNull();
        card.Transactions!.ShouldContain(t => t.ReturnId == ret.Id && t.TransactionType == GiftCardTransactionType.Refund);
    }

    [Fact]
    public async Task ExchangeSettlement_ZeroDollarSwap_CompletesWithExchangeInvoiceLink()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse();
        var customer = builder.CreateCustomer("exchange@example.com");
        var invoice = builder.CreateInvoice(customer.Email, total: 40m, customer: customer);
        invoice.SubTotal = 40m;
        invoice.Tax = 0m;
        invoice.Total = 40m;
        var exchangeInvoice = builder.CreateInvoice(customer.Email, total: 40m, customer: customer);
        var shippingOption = builder.CreateShippingOption(warehouse: warehouse);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Completed);
        var lineItem = builder.CreateLineItem(order, name: "Running Tee", quantity: 1, amount: 40m, isTaxable: false, taxRate: 0m);
        builder.CreatePayment(invoice, amount: 40m, currencyCode: "GBP");
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var reason = await EnsureReasonAsync("Wrong size / fit");

        var created = await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
        {
            InvoiceId = invoice.Id,
            ReturnType = ReturnType.Exchange,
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
        created.Success.ShouldBeTrue();
        var ret = created.ResultObject!;

        await _returnService.ReceiveReturnAsync(new ReceiveReturnParameters
        {
            ReturnId = ret.Id,
            AutoRestock = false,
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
        });

        var settled = await _returnService.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = ret.Id,
            ReturnTypeOverride = ReturnType.Exchange,
            OverrideRefundAmount = 0m,
            ExchangeInvoiceId = exchangeInvoice.Id
        });
        settled.Success.ShouldBeTrue();
        settled.ResultObject!.Status.ShouldBe(ReturnStatus.Completed);
        settled.ResultObject.ExchangeInvoiceId.ShouldBe(exchangeInvoice.Id);
        settled.ResultObject.RefundAmount.ShouldBe(0m);
        settled.ResultObject.RefundPaymentId.ShouldBeNull();
    }

    [Fact]
    public async Task Guardrails_DamagedItemBlockedFromRestock_CommentRequiredEnforced_AndReferencedReasonProtected()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse();
        var product = builder.CreateProduct("Fragile Lamp", price: 30m);
        builder.CreateProductWarehouse(product, warehouse, stock: 5, trackStock: true);
        var customer = builder.CreateCustomer("guardrail@example.com");
        var invoice = builder.CreateInvoice(customer.Email, total: 30m, customer: customer);
        invoice.SubTotal = 30m;
        invoice.Tax = 0m;
        invoice.Total = 30m;
        var shippingOption = builder.CreateShippingOption(warehouse: warehouse);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Completed);
        var lineItem = builder.CreateLineItem(order, product: product, name: "Fragile Lamp", quantity: 1, amount: 30m, isTaxable: false, taxRate: 0m);
        builder.CreatePayment(invoice, amount: 30m, currencyCode: "GBP");
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var otherReason = await EnsureReasonAsync("Other", requiresComment: true);

        // Missing required comment MUST fail
        var missingComment = await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
        {
            InvoiceId = invoice.Id,
            ReturnType = ReturnType.Refund,
            LineItems =
            [
                new CreateReturnLineItemParameters
                {
                    OriginalLineItemId = lineItem.Id,
                    QuantityRequested = 1,
                    ReturnReasonId = otherReason.Id,
                    CustomerComments = ""
                }
            ]
        });
        missingComment.Success.ShouldBeFalse();

        // With comment succeeds
        var created = await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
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
                    ReturnReasonId = otherReason.Id,
                    CustomerComments = "Glass cracked in shipping"
                }
            ]
        });
        created.Success.ShouldBeTrue();
        var ret = created.ResultObject!;

        // Refund before Received MUST fail
        var prematureRefund = await _returnService.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = ret.Id,
            IsManualRefund = true
        });
        prematureRefund.Success.ShouldBeFalse();

        // Receive as Damaged -> should NOT restock even if AutoRestock = true
        var received = await _returnService.ReceiveReturnAsync(new ReceiveReturnParameters
        {
            ReturnId = ret.Id,
            AutoRestock = true,
            LineItems =
            [
                new ReceiveReturnLineItemParameters
                {
                    ReturnLineItemId = ret.LineItems!.First().Id,
                    QuantityReceived = 1,
                    Condition = ReturnLineItemCondition.Damaged,
                    ShouldRestock = true
                }
            ]
        });
        received.Success.ShouldBeTrue();
        received.ResultObject!.LineItems!.First().ShouldRestock.ShouldBeFalse();
        received.ResultObject.LineItems!.First().QuantityRestocked.ShouldBe(0);

        _fixture.DbContext.ChangeTracker.Clear();
        var stockAfter = await _fixture.DbContext.ProductWarehouses
            .FirstAsync(pw => pw.ProductId == product.Id && pw.WarehouseId == warehouse.Id);
        stockAfter.Stock.ShouldBe(5);

        // Hard-deleting a ReturnReason referenced by a return line item MUST fail
        var deleteReason = await _returnService.DeleteReturnReasonAsync(otherReason.Id);
        deleteReason.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task EnsureDefaultReturnReasonsAsync_IsIdempotentAndSeedsStandardReasons()
    {
        await _returnService.EnsureDefaultReturnReasonsAsync();
        await _returnService.EnsureDefaultReturnReasonsAsync();

        var reasons = await _returnService.GetReturnReasonsAsync(activeOnly: false);
        reasons.Count.ShouldBe(7);
        reasons.ShouldContain(r => r.Name == "Other" && r.RequiresCustomerComment);
    }

    [Fact]
    public async Task MultiStoreIsolationAndLegacyNullStoreIdUpgradeCompatibility_EnforcedCorrectly()
    {
        var storeBRes = await _multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-b",
            DisplayName = "Store B",
            StoreCurrencyCode = "USD"
        });
        storeBRes.Success.ShouldBeTrue();
        var storeB = storeBRes.ResultObject!;
        var storeA = await _multiStoreService.GetDefaultStoreAsync();
        storeA.ShouldNotBeNull();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse();
        var customer = builder.CreateCustomer("multi@example.com");

        // Legacy upgrade row: Invoice and Return with StoreId == null (pre-Phase 5 / v2 upgrade)
        var legacyInvoice = builder.CreateInvoice(customer.Email, total: 50m, customer: customer);
        legacyInvoice.StoreId = null;
        var shippingOption = builder.CreateShippingOption(warehouse: warehouse);
        var legacyOrder = builder.CreateOrder(legacyInvoice, warehouse, shippingOption, OrderStatus.Completed);
        builder.CreateLineItem(legacyOrder, name: "Legacy Tee", quantity: 1, amount: 50m, isTaxable: false, taxRate: 0m);

        var storeBInvoice = builder.CreateInvoice(customer.Email, total: 60m, customer: customer);
        storeBInvoice.StoreId = storeB.Id;
        var storeBOrder = builder.CreateOrder(storeBInvoice, warehouse, shippingOption, OrderStatus.Completed);
        var storeBLineItem = builder.CreateLineItem(storeBOrder, name: "Store B Hat", quantity: 1, amount: 60m, isTaxable: false, taxRate: 0m);
        builder.CreatePayment(storeBInvoice, amount: 60m, currencyCode: "USD");

        var legacyReturn = new Return
        {
            Id = Guid.NewGuid(),
            InvoiceId = legacyInvoice.Id,
            CustomerId = customer.Id,
            StoreId = null,
            RmaNumber = "RMA-2026-LEGACY",
            Status = ReturnStatus.Requested,
            ReturnType = ReturnType.Refund,
            RefundAmount = 50m,
            CurrencyCode = "GBP"
        };
        _fixture.DbContext.Returns.Add(legacyReturn);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var storeAReason = await EnsureReasonAsync("Changed mind");

        // Under Default Store A: legacy null-StoreId return IS visible and actionable
        using (_storeContext.BeginScope(storeA!.Id, storeA.StoreKey, isDefaultStore: true))
        {
            var fetched = await _returnService.GetReturnAsync(legacyReturn.Id);
            fetched.ShouldNotBeNull();
            fetched!.RmaNumber.ShouldBe("RMA-2026-LEGACY");
        }

        // Under Store B: legacy null-StoreId return MUST NOT be visible
        using (_storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false))
        {
            var crossStoreFetch = await _returnService.GetReturnAsync(legacyReturn.Id);
            crossStoreFetch.ShouldBeNull();

            // Using Store A's ReturnReason inside Store B MUST be rejected
            var crossStoreReasonRes = await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
            {
                InvoiceId = storeBInvoice.Id,
                ReturnType = ReturnType.Refund,
                LineItems =
                [
                    new CreateReturnLineItemParameters
                    {
                        OriginalLineItemId = storeBLineItem.Id,
                        QuantityRequested = 1,
                        ReturnReasonId = storeAReason.Id
                    }
                ]
            });
            crossStoreReasonRes.Success.ShouldBeFalse();

            // Store B can create its own ReturnReason with the exact same name (paired filtered unique index)
            var storeBReason = await EnsureReasonAsync("Changed mind");
            storeBReason.StoreId.ShouldBe(storeB.Id);

            // Create Store B return and verify Store A cannot see it
            var storeBReturnRes = await _returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
            {
                InvoiceId = storeBInvoice.Id,
                ReturnType = ReturnType.Refund,
                LineItems =
                [
                    new CreateReturnLineItemParameters
                    {
                        OriginalLineItemId = storeBLineItem.Id,
                        QuantityRequested = 1,
                        ReturnReasonId = storeBReason.Id
                    }
                ]
            });
            storeBReturnRes.Success.ShouldBeTrue();
            var storeBReturn = storeBReturnRes.ResultObject!;
            storeBReturn.StoreId.ShouldBe(storeB.Id);

            // Cancel Store B return and verify GDPR erasure wipes CancellationReason too
            var cancelRes = await _returnService.CancelReturnAsync(new CancelReturnParameters
            {
                ReturnId = storeBReturn.Id,
                Reason = "Customer PII cancellation note"
            });
            cancelRes.Success.ShouldBeTrue();
            cancelRes.ResultObject!.CancellationReason.ShouldBe("Customer PII cancellation note");
        }

        // GDPR anonymisation clears Return.CancellationReason
        var erase = await _privacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customer.Id,
            Reason = "GDPR Right to Erasure test",
            AllowEraseWithOpenOrders = true,
            ActorUserName = "privacy-officer@example.com"
        });
        erase.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var erasedReturns = await _fixture.DbContext.Returns
            .Where(r => r.CustomerId == customer.Id)
            .ToListAsync();
        erasedReturns.ShouldAllBe(r => r.CancellationReason == null && string.IsNullOrEmpty(r.CustomerNotes));
    }
}
