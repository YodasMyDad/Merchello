using System.Text;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Discounts;

[Collection("Integration Tests")]
public class Phase19DiscountPolishTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IDiscountService _discountService;
    private readonly IDiscountEngine _discountEngine;
    private readonly ICurrencyService _currencyService;

    public Phase19DiscountPolishTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _discountService = fixture.GetService<IDiscountService>();
        _discountEngine = fixture.GetService<IDiscountEngine>();
        _currencyService = fixture.GetService<ICurrencyService>();
    }

    private static DiscountContext BuildOrderContext(
        decimal subTotal = 100m,
        decimal shippingTotal = 0m,
        Guid? customerId = null,
        string? customerEmail = null,
        Guid? basketId = null,
        string? channel = Constants.InvoiceSources.Web,
        Guid? marketId = null,
        DiscountSelectionMode selectionMode = DiscountSelectionMode.Priority,
        List<DiscountContextShippingOption>? shippingOptions = null)
    {
        var lineItemId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var productRootId = Guid.NewGuid();
        return new DiscountContext
        {
            CustomerId = customerId,
            CustomerEmail = customerEmail,
            BasketId = basketId,
            SubTotal = subTotal,
            ShippingTotal = shippingTotal,
            CurrencyCode = "USD",
            Channel = channel,
            MarketId = marketId,
            SelectionMode = selectionMode,
            ShippingOptions = shippingOptions ?? [],
            ShippingAddress = new Address { CountryCode = "US" },
            LineItems =
            [
                new DiscountContextLineItem
                {
                    LineItemId = lineItemId,
                    ProductId = productId,
                    ProductRootId = productRootId,
                    Sku = "TEST-SKU-1",
                    Quantity = 1,
                    UnitPrice = subTotal,
                    LineTotal = subTotal
                }
            ]
        };
    }

    #region First-Order-Only Eligibility

    [Fact]
    public async Task FirstOrderOnly_NewCustomerAndNewGuestEmail_Succeeds()
    {
        var created = await _discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "Welcome 15%",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            Code = "WELCOME15",
            ValueType = DiscountValueType.Percentage,
            Value = 15m,
            FirstOrderOnly = true,
            StartsAt = DateTime.UtcNow.AddHours(-1)
        });
        created.Success.ShouldBeTrue();

        var validation = await _discountEngine.ValidateCodeAsync(
            "WELCOME15",
            BuildOrderContext(customerEmail: "brand.new@example.com"));

        validation.IsValid.ShouldBeTrue();
        validation.Discount.ShouldNotBeNull();
    }

    [Fact]
    public async Task FirstOrderOnly_MissingIdentity_FailsClosed()
    {
        var created = await _discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "Welcome Identity Required",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            Code = "WELCOME-ID",
            ValueType = DiscountValueType.Percentage,
            Value = 10m,
            FirstOrderOnly = true,
            StartsAt = DateTime.UtcNow.AddHours(-1)
        });
        created.Success.ShouldBeTrue();

        var validation = await _discountEngine.ValidateCodeAsync(
            "WELCOME-ID",
            BuildOrderContext(customerId: null, customerEmail: null));

        validation.IsValid.ShouldBeFalse();
        validation.ErrorCode.ShouldBe(DiscountValidationErrorCode.FirstOrderOnly);
    }

    [Fact]
    public async Task FirstOrderOnly_ReturningCustomerOrGuestEmail_Rejected_CancelledIgnored_CurrentBasketRetryAllowed()
    {
        var created = await _discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "First Order Only",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            Code = "FIRST10",
            ValueType = DiscountValueType.FixedAmount,
            Value = 10m,
            FirstOrderOnly = true,
            StartsAt = DateTime.UtcNow.AddHours(-1)
        });
        created.Success.ShouldBeTrue();

        var builder = _fixture.CreateDataBuilder();
        var returningCustomer = builder.CreateCustomer(email: "returning@example.com");
        var paidInvoice = builder.CreateInvoice(customerEmail: "returning@example.com", total: 50m, customer: returningCustomer);
        paidInvoice.IsCancelled = false;

        var cancelledCustomer = builder.CreateCustomer(email: "cancelled.only@example.com");
        var cancelledInvoice = builder.CreateInvoice(customerEmail: "cancelled.only@example.com", total: 50m, customer: cancelledCustomer);
        cancelledInvoice.IsCancelled = true;

        var retryBasketId = Guid.NewGuid();
        var retryCustomer = builder.CreateCustomer(email: "retry.buyer@example.com");
        var unpaidRetryInvoice = builder.CreateInvoice(customerEmail: "retry.buyer@example.com", total: 50m, customer: retryCustomer);
        unpaidRetryInvoice.BasketId = retryBasketId;
        await builder.SaveChangesAsync();

        // 1. Returning customer by CustomerId -> rejected
        var byCustomerId = await _discountEngine.ValidateCodeAsync(
            "FIRST10",
            BuildOrderContext(customerId: returningCustomer.Id));
        byCustomerId.IsValid.ShouldBeFalse();
        byCustomerId.ErrorCode.ShouldBe(DiscountValidationErrorCode.FirstOrderOnly);

        // 2. Returning guest by normalized email (uppercase + whitespace) -> rejected
        var byGuestEmail = await _discountEngine.ValidateCodeAsync(
            "FIRST10",
            BuildOrderContext(customerEmail: "  RETURNING@Example.COM "));
        byGuestEmail.IsValid.ShouldBeFalse();
        byGuestEmail.ErrorCode.ShouldBe(DiscountValidationErrorCode.FirstOrderOnly);

        // 3. Customer with ONLY a cancelled order -> allowed
        var cancelledResult = await _discountEngine.ValidateCodeAsync(
            "FIRST10",
            BuildOrderContext(customerId: cancelledCustomer.Id, customerEmail: "cancelled.only@example.com"));
        cancelledResult.IsValid.ShouldBeTrue();

        // 4. Customer retrying checkout on current basket's unpaid invoice -> allowed
        var retryResult = await _discountEngine.ValidateCodeAsync(
            "FIRST10",
            BuildOrderContext(customerId: retryCustomer.Id, customerEmail: "retry.buyer@example.com", basketId: retryBasketId));
        retryResult.IsValid.ShouldBeTrue();
    }

    #endregion

    #region Best Discount Wins vs Priority Selection Mode

    [Fact]
    public async Task SelectCombinableDiscountsAsync_PriorityVsBestDiscountWins_SelectsExpectedWinner()
    {
        var lowSavingsHighPriority = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "$5 Off (Priority 10)",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.FixedAmount,
            Value = 5m,
            Priority = 10,
            CanCombineWithOrderDiscounts = false
        };

        var highSavingsLowPriority = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "$20 Off (Priority 50)",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.FixedAmount,
            Value = 20m,
            Priority = 50,
            CanCombineWithOrderDiscounts = false
        };

        var priorityCtx = BuildOrderContext(subTotal: 100m, selectionMode: DiscountSelectionMode.Priority);
        var priorityWinner = await _discountEngine.SelectCombinableDiscountsAsync(
            [lowSavingsHighPriority, highSavingsLowPriority],
            priorityCtx);
        priorityWinner.Count.ShouldBe(1);
        priorityWinner[0].Id.ShouldBe(lowSavingsHighPriority.Id);

        var bestCtx = BuildOrderContext(subTotal: 100m, selectionMode: DiscountSelectionMode.BestDiscountWins);
        var bestWinner = await _discountEngine.SelectCombinableDiscountsAsync(
            [lowSavingsHighPriority, highSavingsLowPriority],
            bestCtx);
        bestWinner.Count.ShouldBe(1);
        bestWinner[0].Id.ShouldBe(highSavingsLowPriority.Id);
    }

    [Fact]
    public async Task SelectCombinableDiscountsAsync_BestDiscountWins_PrefersCombinablePairWhenTotalSavingsHigher()
    {
        var single15 = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "$15 Non-Combinable",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.FixedAmount,
            Value = 15m,
            Priority = 10,
            CanCombineWithOrderDiscounts = false,
            CanCombineWithShippingDiscounts = false
        };

        var order10 = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "$10 Combinable Order",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.FixedAmount,
            Value = 10m,
            Priority = 20,
            CanCombineWithOrderDiscounts = true,
            CanCombineWithShippingDiscounts = true
        };

        var ship8 = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "$8 Combinable Shipping",
            Category = DiscountCategory.FreeShipping,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.FixedAmount,
            Value = 8m,
            Priority = 30,
            CanCombineWithOrderDiscounts = true,
            CanCombineWithShippingDiscounts = true
        };

        var ctx = BuildOrderContext(subTotal: 100m, shippingTotal: 10m, selectionMode: DiscountSelectionMode.BestDiscountWins);
        var winners = await _discountEngine.SelectCombinableDiscountsAsync([single15, order10, ship8], ctx);

        winners.Select(d => d.Id).ShouldBe([order10.Id, ship8.Id], ignoreOrder: true);
    }

    #endregion

    #region MaxDiscountAmount Caps & Partial/Multi-Warehouse Shipping Discounts

    [Fact]
    public async Task MaxDiscountAmount_CapsOrderProductAndShippingDiscounts()
    {
        // Order cap: 50% of $100 = $50 -> capped at $20
        var orderDiscount = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "50% Off up to $20",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.Percentage,
            Value = 50m,
            MaxDiscountAmount = 20m
        };
        var orderResult = await _discountEngine.CalculateAsync(orderDiscount, BuildOrderContext(subTotal: 100m));
        orderResult.Success.ShouldBeTrue();
        orderResult.OrderDiscountAmount.ShouldBe(20m);
        orderResult.TotalDiscountAmount.ShouldBe(20m);

        // Product cap across 2 line items: 50% of ($60 + $40) = $50 -> proportionally capped at $15
        var productDiscount = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "50% Off Products max $15",
            Category = DiscountCategory.AmountOffProducts,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.Percentage,
            Value = 50m,
            MaxDiscountAmount = 15m
        };
        var twoLineCtx = BuildOrderContext(subTotal: 100m);
        twoLineCtx.LineItems =
        [
            new DiscountContextLineItem { LineItemId = Guid.NewGuid(), ProductId = Guid.NewGuid(), ProductRootId = Guid.NewGuid(), Sku = "A", Quantity = 1, UnitPrice = 60m, LineTotal = 60m },
            new DiscountContextLineItem { LineItemId = Guid.NewGuid(), ProductId = Guid.NewGuid(), ProductRootId = Guid.NewGuid(), Sku = "B", Quantity = 1, UnitPrice = 40m, LineTotal = 40m }
        ];
        var productResult = await _discountEngine.CalculateAsync(productDiscount, twoLineCtx);
        productResult.Success.ShouldBeTrue();
        productResult.ProductDiscountAmount.ShouldBe(15m);
        productResult.DiscountedLineItems.Sum(x => x.TotalDiscount).ShouldBe(15m);

        // Shipping cap: 50% of $30 = $15 -> capped at $10
        var shippingDiscount = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "50% Off Shipping max $10",
            Category = DiscountCategory.FreeShipping,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.Percentage,
            Value = 50m,
            MaxDiscountAmount = 10m
        };
        var shipResult = await _discountEngine.CalculateAsync(shippingDiscount, BuildOrderContext(subTotal: 100m, shippingTotal: 30m));
        shipResult.Success.ShouldBeTrue();
        shipResult.ShippingDiscountAmount.ShouldBe(10m);
    }

    [Fact]
    public async Task PartialShippingDiscounts_AndMultiWarehousePerGroupEvaluation_DiscountsOnlyEligibleGroups()
    {
        var standardOptionId = Guid.NewGuid();
        var expressOptionId = Guid.NewGuid();

        var multiGroupOptions = new List<DiscountContextShippingOption>
        {
            new() { GroupId = Guid.NewGuid(), ShippingOptionId = standardOptionId, SelectionKey = $"so:{standardOptionId}", Cost = 10m },
            new() { GroupId = Guid.NewGuid(), ShippingOptionId = expressOptionId, SelectionKey = $"so:{expressOptionId}", Cost = 25m }
        };

        var freeStandardOnly = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "Free Standard Shipping",
            Category = DiscountCategory.FreeShipping,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.Free,
            Value = 0m,
            FreeShippingConfigJson = System.Text.Json.JsonSerializer.Serialize(new DiscountFreeShippingConfig
            {
                CountryScope = FreeShippingCountryScope.AllCountries,
                AllowedShippingOptionIds = System.Text.Json.JsonSerializer.Serialize(new[] { standardOptionId })
            })
        };

        var ctx = BuildOrderContext(subTotal: 100m, shippingTotal: 35m, shippingOptions: multiGroupOptions);
        ctx.SelectedShippingOptionIds = [standardOptionId, expressOptionId];

        var result = await _discountEngine.CalculateAsync(freeStandardOnly, ctx);
        result.Success.ShouldBeTrue();
        result.ShippingDiscountAmount.ShouldBe(10m);

        // 50% off eligible standard group ($10 * 50% = $5)
        var halfOffStandard = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "50% Off Standard Shipping",
            Category = DiscountCategory.FreeShipping,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.Percentage,
            Value = 50m,
            FreeShippingConfigJson = freeStandardOnly.FreeShippingConfigJson
        };
        var halfResult = await _discountEngine.CalculateAsync(halfOffStandard, ctx);
        halfResult.Success.ShouldBeTrue();
        halfResult.ShippingDiscountAmount.ShouldBe(5m);

        // Fixed $7.50 off shipping
        var fixedOff = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "$7.50 Off Shipping",
            Category = DiscountCategory.FreeShipping,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.FixedAmount,
            Value = 7.50m
        };
        var fixedResult = await _discountEngine.CalculateAsync(fixedOff, ctx);
        fixedResult.Success.ShouldBeTrue();
        fixedResult.ShippingDiscountAmount.ShouldBe(7.50m);
    }

    #endregion

    #region Channel & Market Scoping

    [Fact]
    public async Task ChannelAndMarketScoping_EnforcesAllowedChannelsAndMarkets()
    {
        var ukMarketId = Guid.NewGuid();
        var usMarketId = Guid.NewGuid();

        var created = await _discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "Web UK Only",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            Code = "WEBUK10",
            ValueType = DiscountValueType.Percentage,
            Value = 10m,
            AllowedChannels = [Constants.InvoiceSources.Web],
            AllowedMarketIds = [ukMarketId],
            StartsAt = DateTime.UtcNow.AddHours(-1)
        });
        created.Success.ShouldBeTrue();

        // Matching channel + market -> valid
        var ok = await _discountEngine.ValidateCodeAsync(
            "WEBUK10",
            BuildOrderContext(channel: Constants.InvoiceSources.Web, marketId: ukMarketId));
        ok.IsValid.ShouldBeTrue();

        // Wrong channel -> ChannelNotAllowed
        var wrongChannel = await _discountEngine.ValidateCodeAsync(
            "WEBUK10",
            BuildOrderContext(channel: Constants.InvoiceSources.Ucp, marketId: ukMarketId));
        wrongChannel.IsValid.ShouldBeFalse();
        wrongChannel.ErrorCode.ShouldBe(DiscountValidationErrorCode.ChannelNotAllowed);

        // Wrong market -> MarketNotAllowed
        var wrongMarket = await _discountEngine.ValidateCodeAsync(
            "WEBUK10",
            BuildOrderContext(channel: Constants.InvoiceSources.Web, marketId: usMarketId));
        wrongMarket.IsValid.ShouldBeFalse();
        wrongMarket.ErrorCode.ShouldBe(DiscountValidationErrorCode.MarketNotAllowed);

        // Missing market -> MarketNotAllowed
        var noMarket = await _discountEngine.ValidateCodeAsync(
            "WEBUK10",
            BuildOrderContext(channel: Constants.InvoiceSources.Web, marketId: null));
        noMarket.IsValid.ShouldBeFalse();
        noMarket.ErrorCode.ShouldBe(DiscountValidationErrorCode.MarketNotAllowed);
    }

    #endregion

    #region Streaming Bulk Coupon CSV Export & Formula Neutralization

    [Fact]
    public async Task BulkCouponCsvExport_StreamsCodesAndNeutralizesFormulaInjection()
    {
        var created = await _discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "VIP Bulk Pool",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            IsBulkCodePool = true,
            ValueType = DiscountValueType.Percentage,
            Value = 10m,
            StartsAt = DateTime.UtcNow.AddHours(-1)
        });
        created.Success.ShouldBeTrue();
        var discountId = created.ResultObject!.Id;

        var gen = await _discountService.GenerateBulkCouponCodesAsync(new GenerateBulkCouponCodesParameters
        {
            DiscountId = discountId,
            Count = 5,
            Prefix = "VIP-",
            BatchName = "=SUM(A1:A5)",
            MaxRedemptions = 1
        });
        gen.Success.ShouldBeTrue();
        gen.ResultObject!.Count.ShouldBe(5);

        // Verify streaming service returns all 5 ordered by Code and respects redeemedOnly=false
        var streamed = new List<DiscountCouponCode>();
        await foreach (var c in _discountService.StreamBulkCouponCodesAsync(discountId, batchName: "=SUM(A1:A5)", redeemedOnly: false))
        {
            streamed.Add(c);
        }
        streamed.Count.ShouldBe(5);
        streamed.Select(c => c.Code).ShouldBe(streamed.Select(c => c.Code).OrderBy(x => x, StringComparer.Ordinal).ToList());

        // Verify controller streams UTF-8 BOM + CSV with formula-neutralized batch name
        var controller = new DiscountsApiController(
            _discountService,
            new Mock<IDiscountRuleNameResolver>().Object,
            _currencyService,
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }));
        var httpContext = new DefaultHttpContext();
        using var responseStream = new MemoryStream();
        httpContext.Response.Body = responseStream;
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var exportResult = await controller.ExportBulkCodes(discountId, batchName: "=SUM(A1:A5)", redeemedOnly: false);
        await exportResult.ExecuteResultAsync(new ActionContext(
            httpContext,
            new Microsoft.AspNetCore.Routing.RouteData(),
            new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor()));

        // Verify DiscountSelectionMode serializes/deserializes cleanly as JSON string enum (as used by Backoffice Store Settings)
        var serializedMode = System.Text.Json.JsonSerializer.Serialize(DiscountSelectionMode.BestDiscountWins);
        serializedMode.ShouldBe("\"BestDiscountWins\"");
        System.Text.Json.JsonSerializer.Deserialize<DiscountSelectionMode>("\"BestDiscountWins\"")
            .ShouldBe(DiscountSelectionMode.BestDiscountWins);

        httpContext.Response.StatusCode.ShouldBe(StatusCodes.Status200OK);
        httpContext.Response.ContentType.ShouldNotBeNull();
        httpContext.Response.ContentType!.ShouldContain("text/csv");

        var bytes = responseStream.ToArray();
        // UTF-8 BOM prefix
        bytes[0].ShouldBe((byte)0xEF);
        bytes[1].ShouldBe((byte)0xBB);
        bytes[2].ShouldBe((byte)0xBF);

        var csvText = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        var lines = csvText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        lines.Length.ShouldBe(6); // header + 5 rows
        lines[0].ShouldContain("Code,BatchName,Status");
        // Formula injection neutralized with leading apostrophe
        lines[1].ShouldContain("'=SUM(A1:A5)");
    }

    #endregion

    #region Upgrade Compatibility

    [Fact]
    public async Task LegacyDiscountWithNullNewColumns_ContinuesWorkingIdentically()
    {
        var created = await _discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "Legacy 10% Off",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            Code = "LEGACY10",
            ValueType = DiscountValueType.Percentage,
            Value = 10m,
            StartsAt = DateTime.UtcNow.AddHours(-1)
        });
        created.Success.ShouldBeTrue();
        var discount = created.ResultObject!;
        discount.FirstOrderOnly.ShouldBeFalse();
        discount.MaxDiscountAmount.ShouldBeNull();
        discount.AllowedChannelsJson.ShouldBeNull();
        discount.AllowedMarketIdsJson.ShouldBeNull();

        var validation = await _discountEngine.ValidateCodeAsync(
            "LEGACY10",
            BuildOrderContext(channel: null, marketId: null, customerId: null, customerEmail: null));
        validation.IsValid.ShouldBeTrue();

        var calc = await _discountEngine.CalculateAsync(discount, BuildOrderContext(subTotal: 100m));
        calc.Success.ShouldBeTrue();
        calc.TotalDiscountAmount.ShouldBe(10m);

        // Legacy FreeShipping rows created without explicit ValueType (FixedAmount=0, Value=0) remain 100% free shipping
        var legacyFreeShipping = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "Legacy Free Ship",
            Status = DiscountStatus.Active,
            Category = DiscountCategory.FreeShipping,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.FixedAmount,
            Value = 0m,
            StartsAt = DateTime.UtcNow.AddHours(-1)
        };
        var legacyShipCalc = await _discountEngine.CalculateAsync(legacyFreeShipping, BuildOrderContext(subTotal: 100m, shippingTotal: 15m));
        legacyShipCalc.Success.ShouldBeTrue();
        legacyShipCalc.ShippingDiscountAmount.ShouldBe(15m);
    }

    #endregion
}
