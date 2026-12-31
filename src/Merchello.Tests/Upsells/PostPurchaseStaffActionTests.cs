using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Strategies.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Upsells.Dtos;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Upsells;

/// <summary>
/// What staff do to an order during the post-purchase window: a hold ends the offer, and an item they sell or take off
/// by hand is never mixed up with a charge that has not settled yet.
/// </summary>
[Collection("Integration Tests")]
public class PostPurchaseStaffActionTests : IClassFixture<ServiceTestFixture>
{
    private const string TransactionId = "pi_pending_upsell";

    private readonly ServiceTestFixture _fixture;
    private readonly IInvoiceService _invoiceService;
    private readonly IPaymentService _paymentService;
    private readonly Mock<ISavedPaymentMethodService> _savedMethods = new();
    private readonly List<decimal> _charges = [];
    private PaymentResult _chargeOutcome = PaymentResult.Pending(TransactionId, 0m);

    public PostPurchaseStaffActionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _invoiceService = fixture.GetService<IInvoiceService>();
        _paymentService = fixture.GetService<IPaymentService>();
    }

    private static string State(Invoice i, Scenario s) =>
        $"qty {Qty(i, s)}, orders {string.Join(",", i.Orders!.Select(o => o.Status))}, paid {i.Payments!.Sum(p => p.Amount)} of {i.Total}; keys: {string.Join(",", i.ExtendedData.Keys)}; notes: {string.Join(" | ", i.Notes.Select(n => n.Description))}";

    private static int Qty(Invoice i, Scenario s) =>
        i.Orders!.SelectMany(o => o.LineItems!).Where(li => li.ProductId == s.ProductId).Sum(li => li.Quantity);

    private async Task HandAddAsync(Scenario s, EditInvoiceDto? request = null)
    {
        var order = (await GetInvoiceAsync(s)).Orders!.First();
        var edit = await _fixture.GetService<IInvoiceEditService>().EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = s.InvoiceId,
            Request = request ?? new EditInvoiceDto
            {
                ProductsToAdd = [new AddProductToOrderDto { ProductId = s.ProductId, Quantity = 1, WarehouseId = order.WarehouseId, ShippingOptionId = order.ShippingOptionId }]
            },
            AuthorName = "Staff"
        });
        edit.Success.ShouldBeTrue(edit.ErrorMessage);
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task PayAsync(Scenario s, string tx, decimal amount)
    {
        (await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        { InvoiceId = s.InvoiceId, ProviderAlias = "stripe", TransactionId = tx, Amount = amount })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<Scenario> UnknownAsync(string currency = "GBP", bool gross = false)
    {
        var s = await CreateScenarioAsync();
        if (currency != "GBP")
            await _fixture.DbContext.Invoices.ExecuteUpdateAsync(x => x.SetProperty(i => i.CurrencyCode, currency).SetProperty(i => i.StoreCurrencyCode, "GBP").SetProperty(i => i.PricingExchangeRate, 0.8547m));
        if (gross)
        {
            await _fixture.DbContext.Invoices.ExecuteUpdateAsync(x => x.SetProperty(i => i.PricesIncludeTax, true));
        }
        _fixture.DbContext.ChangeTracker.Clear();
        _chargeOutcome = PaymentResult.TransientFailure("Gateway timeout");
        AssertProcessing(await AddAsync(s));
        return s;
    }

    [Theory]
    [InlineData("GBP", false)]
    [InlineData("EUR", false)]
    [InlineData("GBP", true)]
    [InlineData("EUR", true)]
    public async Task ItemSoldByHandInAnyCurrency_IsNotTakenForTheCharge(string currency, bool gross)
    {
        var s = await UnknownAsync(currency, gross);
        var before = (await GetInvoiceAsync(s)).Total;
        await SetStatusAsync(s, OrderStatus.ReadyToFulfill);
        await HandAddAsync(s);
        var delta = (await GetInvoiceAsync(s)).Total - before;
        delta.ShouldBe(_charges[0], $"before {before}");
        await PayAsync(s, "pi_link", _charges[0]);
        await PayAsync(s, "pi_link", _charges[0]);
        await Service().InitializePostPurchaseAsync(new InitializePostPurchaseParameters { InvoiceId = s.InvoiceId, ProviderAlias = "stripe" });
        await Service().ReleaseExpiredHoldsAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var i = await GetInvoiceAsync(s);
        Qty(i, s).ShouldBe(1, State(i, s));
        i.Payments!.Count.ShouldBe(2);
        i.Orders!.Single().Status.ShouldBe(OrderStatus.ReadyToFulfill, State(i, s));
        i.ExtendedData.ContainsKey("PostPurchaseNeedsReview").ShouldBeFalse(State(i, s));
        // shopper state
        (await Service().GetAvailableUpsellsAsync(s.InvoiceId)).ShouldBeNull();
    }

    [Fact]
    public async Task ChargeStoredWithoutInvoiceTotal_IsNotLost()
    {
        var s = await UnknownAsync();
        await UpdateExtendedDataAsync(s, d =>
        {
            var n = System.Text.Json.Nodes.JsonNode.Parse(d["PostPurchasePendingCharge"].UnwrapJsonElement()!.ToString()!)!.AsObject();
            n.Remove("InvoiceTotal").ShouldBeTrue();
            n.Remove("IsOrderChanged");
            d["PostPurchasePendingCharge"] = n.ToJsonString();
        });
        await SettleAsync(s);
        var i = await GetInvoiceAsync(s);
        (Qty(i, s) == 1 || i.ExtendedData.ContainsKey("PostPurchaseNeedsReview")).ShouldBeTrue(State(i, s));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task HandSalePaidManually_ThenTheChargeSettles_StaffAreTold(int days)
    {
        var s = await UnknownAsync();
        await SetStatusAsync(s, OrderStatus.ReadyToFulfill);
        await HandAddAsync(s);
        (await _paymentService.RecordManualPaymentAsync(new RecordManualPaymentParameters
        { InvoiceId = s.InvoiceId, Amount = _charges[0], PaymentMethod = "Cash", DateReceived = DateTime.UtcNow.Date.AddDays(days) })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
        await SettleAsync(s);
        var i = await GetInvoiceAsync(s);
        i.ExtendedData.ContainsKey("PostPurchaseNeedsReview").ShouldBeTrue(State(i, s));
    }

    [Fact]
    public async Task StaffSwapAnotherItemOutWithRefund_AndSellTheItem_IsNotFlagged()
    {
        var s = await UnknownAsync();
        await SetStatusAsync(s, OrderStatus.ReadyToFulfill);
        var line = (await GetInvoiceAsync(s)).Orders!.Single().LineItems!.First();
        await HandAddAsync(s);
        await HandAddAsync(s, new EditInvoiceDto { RemovedLineItems = [new RemoveLineItemDto { Id = line.Id, ShouldReturnToStock = true }] });
        var total = (await GetInvoiceAsync(s)).Total;
        var p = await _fixture.DbContext.Payments.AsNoTracking().SingleAsync();
        (await _paymentService.RecordManualRefundAsync(new RecordManualRefundParameters { PaymentId = p.Id, Amount = 48m, Reason = "Removed" })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
        await PayAsync(s, "pi_link", _charges[0]);
        var i = await GetInvoiceAsync(s);
        i.Payments!.Sum(x => x.Amount).ShouldBe(i.Total, State(i, s));
        i.ExtendedData.ContainsKey("PostPurchaseNeedsReview").ShouldBeFalse(State(i, s));
    }

    [Fact]
    public async Task ChargePaysForTheHandSale_ThenRefundAfter_ChangesNothingMore()
    {
        var s = await UnknownAsync();
        await HandAddAsync(s);
        await SettleAsync(s);
        var i = await GetInvoiceAsync(s);
        i.Orders!.Single().Status.ShouldBe(OrderStatus.OnHold, State(i, s));
        await SetStatusAsync(s, OrderStatus.ReadyToFulfill);
        var p = i.Payments!.OrderBy(x => x.DateCreated).Last();
        (await _paymentService.RecordManualRefundAsync(new RecordManualRefundParameters { PaymentId = p.Id, Amount = 5m, Reason = "Goodwill" })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
        await Service().ReleaseExpiredHoldsAsync();
        // a second item sold by hand at the same price is still told apart
        await HandAddAsync(s);
        await PayAsync(s, "pi_link2", _charges[0]);
        i = await GetInvoiceAsync(s);
        Qty(i, s).ShouldBe(2, State(i, s));
        i.Orders!.Single().Status.ShouldBe(OrderStatus.ReadyToFulfill, State(i, s));
        i.ExtendedData.ContainsKey("PostPurchaseNeedsReview").ShouldBeFalse(State(i, s));
        // the charge arrives at last
        await PayAsync(s, "pi_late", _charges[0]);
        i = await GetInvoiceAsync(s);
        Qty(i, s).ShouldBe(2, State(i, s));
        i.ExtendedData.ContainsKey("PostPurchaseNeedsReview").ShouldBeTrue(State(i, s));
    }

    [Fact]
    public async Task StaffEditRacesSettlement_ItemIsNeverAddedTwice()
    {
        var s = await UnknownAsync();
        await SetStatusAsync(s, OrderStatus.ReadyToFulfill);
        // The invoice settlement reads is the one from just before the staff edit.
        var stale = await GetInvoiceAsync(s);
        await SettleAsync(s, deferNotification: true);
        stale = await GetInvoiceAsync(s);
        await HandAddAsync(s);
        var inv = new Mock<IInvoiceService>();
        inv.Setup(x => x.GetInvoiceAsync(s.InvoiceId, It.IsAny<CancellationToken>())).ReturnsAsync(stale);
        await Service(inv.Object).InitializePostPurchaseAsync(new InitializePostPurchaseParameters { InvoiceId = s.InvoiceId, ProviderAlias = "stripe" });
        _fixture.DbContext.ChangeTracker.Clear();
        var i = await GetInvoiceAsync(s);
        Qty(i, s).ShouldBe(1, State(i, s));
        i.Payments!.Sum(x => x.Amount).ShouldBe(i.Total, State(i, s));
    }

    [Fact]
    public async Task OrderOnHoldBeforeThePayment_GetsNoOffer()
    {
        var s = await CreateScenarioAsync(isHeldByStaff: true);

        var opened = await Service().InitializePostPurchaseAsync(
            new InitializePostPurchaseParameters { InvoiceId = s.InvoiceId, ProviderAlias = "stripe" });

        opened.Data.ShouldBeFalse();
        (await Service().IsPostPurchaseWindowValidAsync(s.InvoiceId)).ShouldBeFalse();
        (await Service().GetAvailableUpsellsAsync(s.InvoiceId)).ShouldBeNull();
        var invoice = await GetInvoiceAsync(s);
        invoice.ExtendedData.ShouldNotContainKey("PostPurchaseEligible");
        invoice.Orders!.Single().Status.ShouldBe(OrderStatus.OnHold);
    }

    [Theory]
    [InlineData(true)] // Somebody typed the address of the account
    [InlineData(false)] // Control: the account holder ordered
    public async Task ACardOfTheAccount_IsOfferedOnlyForAnOrderOfTheAccountHolder(bool isPlacedWithoutAccount)
    {
        var s = await CreateScenarioAsync();
        var service = _fixture.GetService<IPostPurchaseUpsellService>();
        (await service.SkipUpsellsAsync(s.InvoiceId)).Success.ShouldBeTrue();
        if (isPlacedWithoutAccount)
            await UpdateExtendedDataAsync(s, d => d[Merchello.Core.Constants.ExtendedDataKeys.PlacedWithoutAccount] = true);
        _fixture.DbContext.ChangeTracker.Clear();

        var opened = await service.InitializePostPurchaseAsync(
            new InitializePostPurchaseParameters { InvoiceId = s.InvoiceId, ProviderAlias = "stripe" });

        opened.Success.ShouldBe(!isPlacedWithoutAccount);
        _fixture.DbContext.ChangeTracker.Clear();
        var invoice = await GetInvoiceAsync(s);
        invoice.ExtendedData.ContainsKey("PostPurchaseEligible").ShouldBe(!isPlacedWithoutAccount);
        invoice.Orders!.Single().Status.ShouldBe(isPlacedWithoutAccount ? OrderStatus.ReadyToFulfill : OrderStatus.OnHold);
    }

    [Fact]
    public async Task OpenWindow_OffersTheItem()
    {
        var s = await CreateScenarioAsync();

        (await Service().IsPostPurchaseWindowValidAsync(s.InvoiceId)).ShouldBeTrue();
        (await Service().GetAvailableUpsellsAsync(s.InvoiceId))!.Suggestions.ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrderTakenOverDuringTheWindow_OffersNothingAndChargesNothing(bool isDispute)
    {
        var s = await CreateScenarioAsync();
        if (isDispute)
        {
            await _fixture.DbContext.Payments.ExecuteUpdateAsync(x => x.SetProperty(p => p.IsDisputed, true));
            _fixture.DbContext.ChangeTracker.Clear();
        }
        else
        {
            await SetStatusAsync(s, OrderStatus.OnHold);
        }

        (await Service().IsPostPurchaseWindowValidAsync(s.InvoiceId)).ShouldBeFalse();
        (await Service().PreviewAddToOrderAsync(new PreviewPostPurchaseParameters
        {
            InvoiceId = s.InvoiceId, ProductId = s.ProductId, Quantity = 1
        })).ShouldBeNull();
        (await AddAsync(s)).Success.ShouldBeFalse();
        (await Service().GetAvailableUpsellsAsync(s.InvoiceId)).ShouldBeNull();

        _charges.ShouldBeEmpty();
        var invoice = await GetInvoiceAsync(s);
        Qty(invoice, s).ShouldBe(0);
        invoice.Orders!.Single().Status.ShouldBe(OrderStatus.OnHold);
    }

    /// <summary>
    /// The offer page, the summary, the charge and the order name one price. An exempt customer pays without tax, also
    /// when the shop shows or stores its prices with tax. Abroad, the tax inside the price is still that of the shop's
    /// own country.
    /// </summary>
    [Theory]
    [InlineData(false, false, false, 12, 14.40)]
    [InlineData(false, true, false, 14.40, 14.40)]
    [InlineData(true, true, false, 12, 12)]
    [InlineData(false, false, true, 12, 12)]
    [InlineData(false, true, true, 12, 12)]
    [InlineData(true, false, true, 10, 10)]
    [InlineData(true, true, true, 10, 10)]
    [InlineData(true, true, true, 10, 10, "NO")]
    [InlineData(false, true, true, 12, 12, "NO")]
    public async Task OfferSummaryChargeAndOrder_NameOnePrice(
        bool isGrossShop, bool showsTax, bool isExempt, decimal offered, decimal charged, string country = "GB")
    {
        var runtime = await _fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync();
        MerchelloSettings[] settings = [runtime.Merchello, _fixture.GetService<IOptions<MerchelloSettings>>().Value];
        var original = settings.Select(s => (s.PricesIncludeTax, s.DisplayPricesIncTax, s.HomeTaxCountryCode)).ToList();
        try
        {
            foreach (var s in settings)
            {
                (s.PricesIncludeTax, s.DisplayPricesIncTax, s.HomeTaxCountryCode) = (isGrossShop, showsTax, "GB");
            }

            _chargeOutcome = PaymentResult.Completed(TransactionId, 0m);
            var scenario = await CreateScenarioAsync(country: country);
            var db = _fixture.DbContext;
            if (isGrossShop)
            {
                await db.Invoices.ExecuteUpdateAsync(x => x.SetProperty(i => i.PricesIncludeTax, true).SetProperty(i => i.SubTotal, 48m));
                await db.LineItems.ExecuteUpdateAsync(x => x.SetProperty(l => l.Amount, 48m));
            }

            if (isExempt)
            {
                await db.Customers.ExecuteUpdateAsync(x => x.SetProperty(c => c.TaxExempt, true));
                await db.Invoices.ExecuteUpdateAsync(x => x
                    .SetProperty(i => i.Tax, 0m).SetProperty(i => i.SubTotal, 40m).SetProperty(i => i.Total, 40m));
                await db.Payments.ExecuteUpdateAsync(x => x.SetProperty(p => p.Amount, 40m));
                await UpdateExtendedDataAsync(scenario, d => d["IsTaxExempt"] = true);
            }

            db.ChangeTracker.Clear();
            var totalBefore = (await GetInvoiceAsync(scenario)).Total;

            var offer = await Service().GetAvailableUpsellsAsync(scenario.InvoiceId);
            var summary = await Service().PreviewAddToOrderAsync(
                new PreviewPostPurchaseParameters { InvoiceId = scenario.InvoiceId, ProductId = scenario.ProductId, Quantity = 1 });
            var added = await AddAsync(scenario);

            added.Data!.Success.ShouldBeTrue(added.ErrorMessage);
            offer!.Suggestions.ShouldHaveSingleItem().Products.ShouldHaveSingleItem().Price.ShouldBe(offered);
            summary!.Total.ShouldBe(charged);
            _charges.ShouldBe([charged]);
            ((await GetInvoiceAsync(scenario)).Total - totalBefore).ShouldBe(charged);
        }
        finally
        {
            foreach (var (s, old) in settings.Zip(original))
            {
                (s.PricesIncludeTax, s.DisplayPricesIncTax, s.HomeTaxCountryCode) = old;
            }
        }
    }

    private static void AssertProcessing(OperationResult<PostPurchaseResultDto> result)
    {
        result.Success.ShouldBeTrue();
        result.Data!.Success.ShouldBeFalse();
        result.Data.IsPending.ShouldBeTrue();
        result.Data.ErrorMessage!.ShouldContain("still being processed");
        result.Data.AmountCharged.ShouldBe(0m);
    }

    private async Task<OperationResult<PostPurchaseResultDto>> AddAsync(Scenario scenario, int quantity = 1)
    {
        var result = await Service().AddToOrderAsync(new AddPostPurchaseUpsellParameters
        {
            InvoiceId = scenario.InvoiceId,
            ProductId = scenario.ProductId,
            UpsellRuleId = scenario.UpsellRuleId,
            SavedPaymentMethodId = scenario.SavedMethodId,
            Quantity = quantity
        });
        _fixture.DbContext.ChangeTracker.Clear();
        return result;
    }

    /// <summary>Records the payment the way the payment webhook does.</summary>
    private async Task SettleAsync(Scenario scenario, bool deferNotification = false)
    {
        var result = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = scenario.InvoiceId,
            ProviderAlias = "stripe",
            TransactionId = TransactionId,
            Amount = _charges[0],
            Description = "Payment via stripe webhook",
            DeferCreatedNotification = deferNotification
        });
        result.Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task SetStatusAsync(Scenario scenario, OrderStatus status)
    {
        var result = await _invoiceService.UpdateOrderStatusAsync(
            new UpdateOrderStatusParameters { OrderId = scenario.OrderId, NewStatus = status });
        result.Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task UpdateExtendedDataAsync(Scenario scenario, Action<Dictionary<string, object>> mutate)
    {
        var invoice = await _fixture.DbContext.Invoices.SingleAsync(i => i.Id == scenario.InvoiceId);
        mutate(invoice.ExtendedData);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<Invoice> GetInvoiceAsync(Scenario scenario) =>
        (await _invoiceService.GetInvoiceAsync(scenario.InvoiceId))!;

    private PostPurchaseUpsellService Service(IInvoiceService? invoiceService = null) => new(
        _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
        invoiceService ?? _invoiceService,
        _fixture.GetService<IInvoiceEditService>(),
        _fixture.GetService<LineItemFactory>(),
        _fixture.GetService<BasketFactory>(),
        _savedMethods.Object,
        _paymentService,
        _fixture.GetService<IPaymentProviderManager>(),
        _fixture.GetService<IUpsellEngine>(),
        _fixture.GetService<IUpsellAnalyticsService>(),
        _fixture.GetService<ICurrencyService>(),
        _fixture.GetService<IShippingService>(),
        _fixture.GetService<IOrderGroupingStrategyResolver>(),
        _fixture.GetService<IUpsellContextBuilder>(),
        _fixture.GetService<IInventoryService>(),
        _fixture.GetService<IOptions<MerchelloSettings>>(),
        _fixture.GetService<IOptions<UpsellSettings>>(),
        NullLogger<PostPurchaseUpsellService>.Instance);

    /// <summary>A paid order inside an open post-purchase window, held by the real service.</summary>
    private async Task<Scenario> CreateScenarioAsync(bool isHeldByStaff = false, string country = "GB")
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Post Purchase Warehouse", "GB");
        var shippingOption = builder.CreateShippingOption("Standard Delivery", warehouse, fixedCost: 0m);
        shippingOption.SetShippingCosts(
            [new ShippingCost { ShippingOptionId = shippingOption.Id, CountryCode = "GB", Cost = 0m }]);
        builder.AddServiceRegion(warehouse, "GB");
        var taxGroup = builder.CreateTaxGroup("Standard VAT", 20m);
        if (country != "GB")
        {
            shippingOption.SetShippingCosts(
                [new ShippingCost { ShippingOptionId = shippingOption.Id, CountryCode = country, Cost = 0m }]);
            builder.AddServiceRegion(warehouse, country);
            _fixture.DbContext.TaxGroupRates.Add(
                new TaxGroupRate { TaxGroupId = taxGroup.Id, CountryCode = country, TaxPercentage = 25m });
        }


        var baseRoot = builder.CreateProductRoot("Base Product", taxGroup);
        var baseProduct = builder.CreateProduct("Base Product Variant", baseRoot, price: 40m);
        builder.AddWarehouseToProductRoot(baseRoot, warehouse);
        builder.CreateProductWarehouse(baseProduct, warehouse, stock: 100);

        var upsellRoot = builder.CreateProductRoot("Upsell Product", taxGroup);
        var upsellProduct = builder.CreateProduct("Upsell Product Variant", upsellRoot, price: 12m);
        builder.AddWarehouseToProductRoot(upsellRoot, warehouse);
        builder.CreateProductWarehouse(upsellProduct, warehouse, stock: 100);

        var customer = builder.CreateCustomer("pending@example.com");
        var savedMethod = builder.CreateSavedPaymentMethod(customer, expiryYear: DateTime.UtcNow.Year + 2, isDefault: true);
        var invoice = builder.CreateInvoice(customerEmail: customer.Email, total: 48m, customer: customer);
        invoice.SubTotal = 40m;
        invoice.Tax = 8m;
        if (country != "GB")
        {
            invoice.ShippingAddress = builder.CreateTestAddress(countryCode: country);
            invoice.BillingAddress = builder.CreateTestAddress(countryCode: country);
        }

        var order = builder.CreateOrder(invoice, warehouse, shippingOption, status: OrderStatus.ReadyToFulfill);
        builder.CreateLineItem(order, product: baseProduct, name: "Base Product", quantity: 1, amount: 40m, taxRate: 20m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        _savedMethods.Setup(x => x.GetPaymentMethodAsync(savedMethod.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(savedMethod);
        _savedMethods.Setup(x => x.ChargeAsync(It.IsAny<ChargeSavedMethodParameters>(), It.IsAny<CancellationToken>()))
            .Returns(async (ChargeSavedMethodParameters p, CancellationToken _) =>
            {
                _charges.Add(p.Amount!.Value);
                var result = new CrudResult<PaymentResult> { ResultObject = _chargeOutcome };
                if (!_chargeOutcome.Success)
                    result.AddErrorMessage(_chargeOutcome.ErrorMessage!);
                return result;
            });

        var upsells = _fixture.GetService<IUpsellService>();
        var rule = await upsells.CreateAsync(new CreateUpsellParameters
        {
            Name = "Post-Purchase Offer",
            Heading = "Add this to your order",
            DisplayLocation = UpsellDisplayLocation.Confirmation,
            CheckoutMode = CheckoutUpsellMode.PostPurchase,
            TriggerRules =
            [
                new CreateUpsellTriggerRuleParameters
                {
                    TriggerType = UpsellTriggerType.SpecificProducts,
                    TriggerIds = [baseRoot.Id]
                }
            ],
            RecommendationRules =
            [
                new CreateUpsellRecommendationRuleParameters
                {
                    RecommendationType = UpsellRecommendationType.SpecificProducts,
                    RecommendationIds = [upsellRoot.Id]
                }
            ]
        });
        rule.Success.ShouldBeTrue();
        (await upsells.ActivateAsync(rule.ResultObject!.Id)).Success.ShouldBeTrue();

        var scenario = new Scenario(invoice.Id, order.Id, upsellProduct.Id, rule.ResultObject.Id, savedMethod.Id);
        if (isHeldByStaff)
            await SetStatusAsync(scenario, OrderStatus.OnHold);

        // Paying the order opens the window and holds the order, exactly as it does for a webhook payment.
        (await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            TransactionId = "pi_checkout",
            Amount = 48m
        })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        var opened = (await _invoiceService.GetInvoiceAsync(invoice.Id))!;
        opened.Orders!.Single().Status.ShouldBe(OrderStatus.OnHold);
        if (!isHeldByStaff)
            opened.ExtendedData.ShouldContainKey("PostPurchaseEligible");

        return scenario;
    }

    private sealed record Scenario(Guid InvoiceId, Guid OrderId, Guid ProductId, Guid UpsellRuleId, Guid SavedMethodId);
}
