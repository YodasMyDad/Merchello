using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Providers.Interfaces;
using Merchello.Core.Accounting.Providers.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Shared.Reflection;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.MilestoneP2;

[Collection("Integration Tests")]
public class ComposableDiscountEngineTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ComposableDiscountEngineTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public void RuleProviderRegistry_DiscoversAllFiveBuiltInRuleProviders()
    {
        var registry = _fixture.GetService<IDiscountRuleProviderRegistry>();
        var providers = registry.GetAllProviders();
        var aliases = providers.Select(p => p.Alias).ToHashSet(StringComparer.OrdinalIgnoreCase);

        aliases.ShouldContain("payment-method");
        aliases.ShouldContain("shipping-method");
        aliases.ShouldContain("country");
        aliases.ShouldContain("order-property");
        aliases.ShouldContain("line-item-property");
    }

    [Fact]
    public async Task DiscountEngine_EvaluatesAllAnyNegateAndFunnelRuleTrees()
    {
        var discountService = _fixture.GetService<IDiscountService>();
        var discountEngine = _fixture.GetService<IDiscountEngine>();
        var shippingOptionId = Guid.NewGuid();

        // Composable tree:
        // Match ALL:
        //   - Match ANY: payment-method=stripe OR shipping-method={shippingOptionId}
        //   - NOT country=AQ (negated)
        //   - order-property channel=vip
        //   - FUNNEL: line-item-property tag=promo -> line-item-property tier=gold
        var ruleTree = new DiscountRuleNode
        {
            NodeType = "Group",
            Operator = DiscountRuleGroupOperator.All,
            Children =
            [
                new DiscountRuleNode
                {
                    NodeType = "Group",
                    Operator = DiscountRuleGroupOperator.Any,
                    Children =
                    [
                        new DiscountRuleNode
                        {
                            NodeType = "Rule",
                            RuleAlias = "payment-method",
                            Settings = new Dictionary<string, string> { ["providerAliases"] = "stripe" }
                        },
                        new DiscountRuleNode
                        {
                            NodeType = "Rule",
                            RuleAlias = "shipping-method",
                            Settings = new Dictionary<string, string> { ["shippingOptionIds"] = shippingOptionId.ToString() }
                        }
                    ]
                },
                new DiscountRuleNode
                {
                    NodeType = "Rule",
                    RuleAlias = "country",
                    Negate = true,
                    Settings = new Dictionary<string, string> { ["addressType"] = "shipping", ["countryCodes"] = "AQ" }
                },
                new DiscountRuleNode
                {
                    NodeType = "Rule",
                    RuleAlias = "order-property",
                    Settings = new Dictionary<string, string>
                    {
                        ["key"] = "channel",
                        ["operator"] = "equals",
                        ["value"] = "vip"
                    }
                },
                new DiscountRuleNode
                {
                    NodeType = "Group",
                    Operator = DiscountRuleGroupOperator.Funnel,
                    Children =
                    [
                        new DiscountRuleNode
                        {
                            NodeType = "Rule",
                            RuleAlias = "line-item-property",
                            Settings = new Dictionary<string, string>
                            {
                                ["key"] = "tag",
                                ["operator"] = "equals",
                                ["value"] = "promo"
                            }
                        },
                        new DiscountRuleNode
                        {
                            NodeType = "Rule",
                            RuleAlias = "line-item-property",
                            Settings = new Dictionary<string, string>
                            {
                                ["key"] = "tier",
                                ["operator"] = "equals",
                                ["value"] = "gold"
                            }
                        }
                    ]
                }
            ]
        };

        var create = await discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "VIP Funnel Promo",
            Category = DiscountCategory.AmountOffProducts,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.Percentage,
            Value = 25m,
            RuleTree = ruleTree
        });
        create.Success.ShouldBeTrue();
        var discount = create.ResultObject!;

        var line1Id = Guid.NewGuid();
        var line2Id = Guid.NewGuid();
        var line3Id = Guid.NewGuid();

        var context = new DiscountContext
        {
            CurrencyCode = "USD",
            SubTotal = 250m,
            ShippingAddress = new Address { CountryCode = "US" },
            SelectedPaymentProviderAlias = "manual",
            SelectedShippingOptionId = shippingOptionId,
            OrderExtendedData = new Dictionary<string, object> { ["channel"] = "vip" },
            LineItems =
            [
                // Matches BOTH funnel stages -> $100 * 25% = $25 discount
                new DiscountContextLineItem
                {
                    LineItemId = line1Id,
                    ProductId = Guid.NewGuid(),
                    ProductRootId = Guid.NewGuid(),
                    Quantity = 1,
                    UnitPrice = 100m,
                    LineTotal = 100m,
                    ExtendedData = new Dictionary<string, object> { ["tag"] = "promo", ["tier"] = "gold" }
                },
                // Matches only stage 1 -> filtered out by funnel
                new DiscountContextLineItem
                {
                    LineItemId = line2Id,
                    ProductId = Guid.NewGuid(),
                    ProductRootId = Guid.NewGuid(),
                    Quantity = 1,
                    UnitPrice = 100m,
                    LineTotal = 100m,
                    ExtendedData = new Dictionary<string, object> { ["tag"] = "promo", ["tier"] = "silver" }
                },
                // Matches neither -> filtered out by funnel
                new DiscountContextLineItem
                {
                    LineItemId = line3Id,
                    ProductId = Guid.NewGuid(),
                    ProductRootId = Guid.NewGuid(),
                    Quantity = 1,
                    UnitPrice = 50m,
                    LineTotal = 50m
                }
            ]
        };

        var calc = await discountEngine.CalculateAsync(discount, context);
        calc.Success.ShouldBeTrue();
        calc.TotalDiscountAmount.ShouldBe(25m);

        // Negated country rule fails when shipping country is AQ
        context.ShippingAddress = new Address { CountryCode = "AQ" };
        var blockedCalc = await discountEngine.CalculateAsync(discount, context);
        blockedCalc.Success.ShouldBeTrue();
        blockedCalc.TotalDiscountAmount.ShouldBe(0m);
    }

    [Fact]
    public async Task DiscountEngine_SupportsPaymentFeeReward_CurrencyValues_AndSpendTiers()
    {
        var discountService = _fixture.GetService<IDiscountService>();
        var discountEngine = _fixture.GetService<IDiscountEngine>();

        // 1. PaymentFee reward capped at PaymentFeeTotal
        var feeWaiver = await discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "Bank Transfer Fee Waiver",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.FixedAmount,
            Value = 10m,
            RewardType = DiscountRewardType.PaymentFee
        });
        feeWaiver.Success.ShouldBeTrue();

        var feeContext = new DiscountContext
        {
            CurrencyCode = "USD",
            SubTotal = 100m,
            PaymentFeeTotal = 4.50m
        };
        var feeResult = await discountEngine.CalculateAsync(feeWaiver.ResultObject!, feeContext);
        feeResult.Success.ShouldBeTrue();
        feeResult.TotalDiscountAmount.ShouldBe(4.50m);

        // 2. Per-currency fixed value override
        var currencyDiscount = await discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "Multi-Currency Fixed Off",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.FixedAmount,
            Value = 15m,
            CurrencyValues = new Dictionary<string, decimal>
            {
                ["GBP"] = 12m,
                ["EUR"] = 14m
            }
        });
        currencyDiscount.Success.ShouldBeTrue();

        var gbpCalc = await discountEngine.CalculateAsync(currencyDiscount.ResultObject!, new DiscountContext
        {
            CurrencyCode = "GBP",
            SubTotal = 100m
        });
        gbpCalc.TotalDiscountAmount.ShouldBe(12m);

        var usdCalc = await discountEngine.CalculateAsync(currencyDiscount.ResultObject!, new DiscountContext
        {
            CurrencyCode = "USD",
            SubTotal = 100m
        });
        usdCalc.TotalDiscountAmount.ShouldBe(15m);

        // 3. Tiered spend brackets
        var tieredDiscount = await discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "Spend More Save More",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.Percentage,
            Value = 5m,
            Tiers =
            [
                new DiscountTier { MinThreshold = 50m, ValueType = DiscountValueType.Percentage, Value = 10m },
                new DiscountTier { MinThreshold = 100m, ValueType = DiscountValueType.Percentage, Value = 20m }
            ]
        });
        tieredDiscount.Success.ShouldBeTrue();

        var tier1Calc = await discountEngine.CalculateAsync(tieredDiscount.ResultObject!, new DiscountContext
        {
            CurrencyCode = "USD",
            SubTotal = 80m
        });
        tier1Calc.TotalDiscountAmount.ShouldBe(8m); // 10% of 80

        var tier2Calc = await discountEngine.CalculateAsync(tieredDiscount.ResultObject!, new DiscountContext
        {
            CurrencyCode = "USD",
            SubTotal = 150m
        });
        tier2Calc.TotalDiscountAmount.ShouldBe(30m); // 20% of 150
    }

    [Fact]
    public async Task BulkCouponPool_GeneratesResolvesRevokesAndAtomicallyRedeemsSingleUseCodes()
    {
        var discountService = _fixture.GetService<IDiscountService>();
        var dataBuilder = _fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer("coupon@example.com", "Alex", "Rivera");
        var invoice1 = dataBuilder.CreateInvoice("coupon@example.com", total: 90m, customer: customer);
        var invoice2 = dataBuilder.CreateInvoice("coupon@example.com", total: 90m, customer: customer);
        await dataBuilder.SaveChangesAsync();

        var create = await discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "Spring Campaign Pool",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            ValueType = DiscountValueType.FixedAmount,
            Value = 10m,
            IsBulkCodePool = true
        });
        create.Success.ShouldBeTrue();
        var discount = create.ResultObject!;

        var gen = await discountService.GenerateBulkCouponCodesAsync(new GenerateBulkCouponCodesParameters
        {
            DiscountId = discount.Id,
            Count = 5,
            Prefix = "SPRING-",
            CodeLength = 6,
            BatchName = "Batch-1",
            MaxRedemptions = 1
        });
        gen.Success.ShouldBeTrue();
        gen.ResultObject!.Count.ShouldBe(5);
        gen.ResultObject.All(c => c.Code.StartsWith("SPRING-", StringComparison.OrdinalIgnoreCase)).ShouldBeTrue();

        var firstCode = gen.ResultObject[0];
        var secondCode = gen.ResultObject[1];

        // Lookup by pool code resolves parent discount and marks code unavailable
        var resolved = await discountService.GetByCodeAsync(firstCode.Code);
        resolved.ShouldNotBeNull();
        resolved!.Id.ShouldBe(discount.Id);

        (await discountService.IsCodeAvailableAsync(firstCode.Code)).ShouldBeFalse();

        // Atomic single-use redemption succeeds once and rejects second invoice
        var redeemedFirst = await discountService.TryRedeemBulkCouponCodeAsync(firstCode.Code, customer.Id, invoice1.Id);
        redeemedFirst.ShouldBeTrue();

        var redeemedDuplicate = await discountService.TryRedeemBulkCouponCodeAsync(firstCode.Code, customer.Id, invoice2.Id);
        redeemedDuplicate.ShouldBeFalse();

        // Once depleted, GetByCodeAsync no longer resolves it
        var depletedLookup = await discountService.GetByCodeAsync(firstCode.Code);
        depletedLookup.ShouldBeNull();

        // Revoking second code prevents redemption and lookup
        var revoke = await discountService.RevokeBulkCouponCodeAsync(discount.Id, secondCode.Id);
        revoke.Success.ShouldBeTrue();
        (await discountService.GetByCodeAsync(secondCode.Code)).ShouldBeNull();
        (await discountService.TryRedeemBulkCouponCodeAsync(secondCode.Code, customer.Id, invoice2.Id)).ShouldBeFalse();

        // Query bulk codes filtered by batch
        var page = await discountService.GetBulkCouponCodesAsync(discount.Id, page: 1, pageSize: 20, batchName: "Batch-1");
        page.TotalItems.ShouldBe(5);
    }

    [Fact]
    public async Task PriceAdjusterPipeline_AppliesPreTaxPriceAdjustersAndPostTaxAmountAdjustersWithAuditMetadata()
    {
        var basket = new Basket
        {
            Id = Guid.NewGuid(),
            Currency = "USD",
            CurrencySymbol = "$",
            ShippingAddress = new Address { CountryCode = "US" },
            BillingAddress = new Address { CountryCode = "US" },
            LineItems =
            [
                LineItemFactory.CreateCustomLineItem(
                    orderId: Guid.Empty,
                    name: "Industrial Valve",
                    sku: "VALVE-1",
                    amount: 100m,
                    cost: 50m,
                    quantity: 1,
                    isTaxable: false,
                    taxRate: 0m)
            ]
        };

        var mockPipeline = new Mock<IPriceAdjusterPipeline>();
        mockPipeline
            .Setup(p => p.ApplyPriceAdjustersAsync(It.IsAny<PriceAdjusterContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new PriceAdjustment
                {
                    AdjusterAlias = "b2b-contract",
                    Name = "Contract Rebate",
                    Amount = -10m,
                    Metadata = new Dictionary<string, string> { ["tier"] = "enterprise" }
                }
            ]);
        mockPipeline
            .Setup(p => p.ApplyAmountAdjustersAsync(It.IsAny<PriceAdjusterContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new PriceAdjustment
                {
                    AdjusterAlias = "charity-roundup",
                    Name = "Charity Round-Up",
                    Amount = 2.50m
                }
            ]);

        var calcService = new BasketCalculationService(
            _fixture.GetService<ILineItemService>(),
            _fixture.GetService<Core.Shipping.Services.Interfaces.IShippingQuoteService>(),
            _fixture.GetService<Core.ExchangeRates.Services.Interfaces.IExchangeRateCache>(),
            _fixture.GetService<ICurrencyService>(),
            Microsoft.Extensions.Options.Options.Create(new Core.Shared.Models.MerchelloSettings { StoreCurrencyCode = "USD" }),
            NullLogger<BasketCalculationService>.Instance,
            taxService: _fixture.GetService<Core.Accounting.Services.Interfaces.ITaxService>(),
            taxOrchestrationService: _fixture.GetService<Core.Tax.Services.Interfaces.ITaxOrchestrationService>(),
            storeSettingsService: _fixture.GetService<Core.Settings.Services.Interfaces.IMerchelloStoreSettingsService>(),
            priceAdjusterPipeline: mockPipeline.Object);

        await calcService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = "US",
            ShippingAmountOverride = 0m
        });

        basket.SubTotal.ShouldBe(100m);
        basket.Discount.ShouldBe(10m);
        basket.AdjustedSubTotal.ShouldBe(90m);
        basket.Total.ShouldBe(92.50m); // 100 - 10 (price adjuster) + 2.50 (amount adjuster)
        basket.AppliedPriceAdjustments.Count.ShouldBe(2);
        basket.AppliedPriceAdjustments[0].AdjusterAlias.ShouldBe("b2b-contract");
        basket.AppliedPriceAdjustments[1].AdjusterAlias.ShouldBe("charity-roundup");
    }
}
