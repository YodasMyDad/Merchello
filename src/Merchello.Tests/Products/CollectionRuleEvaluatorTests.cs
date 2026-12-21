using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Products;

public class CollectionRuleEvaluatorTests
{
    private static readonly DateTime FixedNow = new(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
    private static readonly Guid ApparelTypeId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static SmartCollectionProductSnapshot CreateSampleProduct(
        string rootName = "Organic Merino Hoodie",
        string? vendor = "Acme Knitwear",
        Guid? productTypeId = null,
        string? productTypeName = "Apparel",
        string? productTypeAlias = "apparel",
        List<string>? tags = null,
        bool isInStock = true,
        List<SmartCollectionVariantSnapshot>? variants = null) =>
        new()
        {
            ProductRootId = Guid.NewGuid(),
            RootName = rootName,
            Vendor = vendor,
            ProductTypeId = productTypeId ?? ApparelTypeId,
            ProductTypeName = productTypeName,
            ProductTypeAlias = productTypeAlias,
            Tags = tags ?? ["Winter", "Organic Cotton"],
            IsInStock = isInStock,
            Variants = variants ??
            [
                new SmartCollectionVariantSnapshot
                {
                    VariantId = Guid.NewGuid(),
                    Sku = "HOODIE-S",
                    IsDefault = true,
                    Price = 79.99m,
                    PreviousPrice = 99.99m,
                    OnSale = true,
                    DateCreated = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc),
                    HasRegularStock = true
                },
                new SmartCollectionVariantSnapshot
                {
                    VariantId = Guid.NewGuid(),
                    Sku = "HOODIE-L",
                    IsDefault = false,
                    Price = 89.99m,
                    PreviousPrice = null,
                    OnSale = false,
                    DateCreated = new DateTime(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc),
                    HasRegularStock = true
                }
            ]
        };

    [Fact]
    public void ValidateRules_RejectsEmptyNullOverMaxAndInvalidInputs()
    {
        CollectionRuleEvaluator.ValidateRules(null).IsValid.ShouldBeFalse();
        CollectionRuleEvaluator.ValidateRules([]).IsValid.ShouldBeFalse();

        var tooMany = Enumerable.Range(0, CollectionRuleEvaluator.MaxRulesPerCollection + 1)
            .Select(_ => new CollectionRule
            {
                Field = CollectionRuleField.Tag,
                Operator = CollectionRuleOperator.Equals,
                Value = "sale"
            })
            .ToList();
        CollectionRuleEvaluator.ValidateRules(tooMany).IsValid.ShouldBeFalse();

        // Unsupported operator for numeric/boolean/date fields
        CollectionRuleEvaluator.ValidateRules([
            new CollectionRule { Field = CollectionRuleField.Price, Operator = CollectionRuleOperator.Contains, Value = "10" }
        ]).IsValid.ShouldBeFalse();

        CollectionRuleEvaluator.ValidateRules([
            new CollectionRule { Field = CollectionRuleField.InStock, Operator = CollectionRuleOperator.GreaterThan, Value = "true" }
        ]).IsValid.ShouldBeFalse();

        // Negative, non-numeric, or comma-decimal price
        CollectionRuleEvaluator.ValidateRules([
            new CollectionRule { Field = CollectionRuleField.Price, Operator = CollectionRuleOperator.GreaterThan, Value = "-5" }
        ]).IsValid.ShouldBeFalse();

        CollectionRuleEvaluator.ValidateRules([
            new CollectionRule { Field = CollectionRuleField.Price, Operator = CollectionRuleOperator.Equals, Value = "19,99" }
        ]).IsValid.ShouldBeFalse();

        CollectionRuleEvaluator.ValidateRules([
            new CollectionRule { Field = CollectionRuleField.CompareAtPrice, Operator = CollectionRuleOperator.Equals, Value = "abc" }
        ]).IsValid.ShouldBeFalse();

        // Invalid boolean
        CollectionRuleEvaluator.ValidateRules([
            new CollectionRule { Field = CollectionRuleField.OnSale, Operator = CollectionRuleOperator.Equals, Value = "yes" }
        ]).IsValid.ShouldBeFalse();

        // Invalid date
        CollectionRuleEvaluator.ValidateRules([
            new CollectionRule { Field = CollectionRuleField.DateCreated, Operator = CollectionRuleOperator.GreaterThan, Value = "not-a-date" }
        ]).IsValid.ShouldBeFalse();

        // Blank value
        CollectionRuleEvaluator.ValidateRules([
            new CollectionRule { Field = CollectionRuleField.Vendor, Operator = CollectionRuleOperator.Equals, Value = "   " }
        ]).IsValid.ShouldBeFalse();
    }

    [Fact]
    public void ValidateRules_AcceptsValidRulesAcrossAllNineFields()
    {
        var rules = new List<CollectionRule>
        {
            new() { Field = CollectionRuleField.Price, Operator = CollectionRuleOperator.GreaterThan, Value = "25.50" },
            new() { Field = CollectionRuleField.CompareAtPrice, Operator = CollectionRuleOperator.LessThan, Value = "150" },
            new() { Field = CollectionRuleField.OnSale, Operator = CollectionRuleOperator.Equals, Value = "true" },
            new() { Field = CollectionRuleField.InStock, Operator = CollectionRuleOperator.NotEquals, Value = "false" },
            new() { Field = CollectionRuleField.Tag, Operator = CollectionRuleOperator.Contains, Value = "winter" },
            new() { Field = CollectionRuleField.Vendor, Operator = CollectionRuleOperator.StartsWith, Value = "Acme" },
            new() { Field = CollectionRuleField.ProductType, Operator = CollectionRuleOperator.Equals, Value = "apparel" },
            new() { Field = CollectionRuleField.Title, Operator = CollectionRuleOperator.Contains, Value = "Hoodie" },
            new() { Field = CollectionRuleField.DateCreated, Operator = CollectionRuleOperator.GreaterThan, Value = "30d" },
            new() { Field = CollectionRuleField.DateCreated, Operator = CollectionRuleOperator.LessThan, Value = "2026-12-31" }
        };

        var result = CollectionRuleEvaluator.ValidateRules(rules);
        result.IsValid.ShouldBeTrue();
        result.Errors.ShouldBeEmpty();
    }

    [Fact]
    public void Evaluate_PriceAndCompareAtPrice_HandlesMultiVariantSemantics()
    {
        var product = CreateSampleProduct();

        // Price variants: 79.99 and 89.99
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.Price, Operator = CollectionRuleOperator.Equals, Value = "79.99" }, FixedNow).ShouldBeTrue();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.Price, Operator = CollectionRuleOperator.Equals, Value = "50.00" }, FixedNow).ShouldBeFalse();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.Price, Operator = CollectionRuleOperator.NotEquals, Value = "79.99" }, FixedNow).ShouldBeFalse();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.Price, Operator = CollectionRuleOperator.NotEquals, Value = "50.00" }, FixedNow).ShouldBeTrue();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.Price, Operator = CollectionRuleOperator.GreaterThan, Value = "85" }, FixedNow).ShouldBeTrue();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.Price, Operator = CollectionRuleOperator.GreaterThan, Value = "90" }, FixedNow).ShouldBeFalse();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.Price, Operator = CollectionRuleOperator.LessThan, Value = "80" }, FixedNow).ShouldBeTrue();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.Price, Operator = CollectionRuleOperator.LessThan, Value = "79.99" }, FixedNow).ShouldBeFalse();

        // CompareAtPrice variants: 99.99 and null
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.CompareAtPrice, Operator = CollectionRuleOperator.Equals, Value = "99.99" }, FixedNow).ShouldBeTrue();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.CompareAtPrice, Operator = CollectionRuleOperator.NotEquals, Value = "99.99" }, FixedNow).ShouldBeFalse();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.CompareAtPrice, Operator = CollectionRuleOperator.NotEquals, Value = "120" }, FixedNow).ShouldBeTrue();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.CompareAtPrice, Operator = CollectionRuleOperator.GreaterThan, Value = "95" }, FixedNow).ShouldBeTrue();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.CompareAtPrice, Operator = CollectionRuleOperator.LessThan, Value = "100" }, FixedNow).ShouldBeTrue();
    }

    [Fact]
    public void Evaluate_OnSaleAndInStock_EvaluatesBooleansAccurately()
    {
        var saleProduct = CreateSampleProduct(isInStock: true);
        CollectionRuleEvaluator.EvaluateRule(saleProduct, new CollectionRule { Field = CollectionRuleField.OnSale, Operator = CollectionRuleOperator.Equals, Value = "true" }, FixedNow).ShouldBeTrue();
        CollectionRuleEvaluator.EvaluateRule(saleProduct, new CollectionRule { Field = CollectionRuleField.OnSale, Operator = CollectionRuleOperator.NotEquals, Value = "false" }, FixedNow).ShouldBeTrue();
        CollectionRuleEvaluator.EvaluateRule(saleProduct, new CollectionRule { Field = CollectionRuleField.InStock, Operator = CollectionRuleOperator.Equals, Value = "true" }, FixedNow).ShouldBeTrue();
        CollectionRuleEvaluator.EvaluateRule(saleProduct, new CollectionRule { Field = CollectionRuleField.InStock, Operator = CollectionRuleOperator.Equals, Value = "false" }, FixedNow).ShouldBeFalse();

        // Stale PreviousPrice with OnSale = false must NOT count as on sale (consistent with storefront pricing)
        var stalePreviousPrice = CreateSampleProduct(
            isInStock: false,
            variants:
            [
                new SmartCollectionVariantSnapshot
                {
                    VariantId = Guid.NewGuid(),
                    Price = 40m,
                    PreviousPrice = 60m,
                    OnSale = false,
                    DateCreated = FixedNow
                }
            ]);
        CollectionRuleEvaluator.EvaluateRule(stalePreviousPrice, new CollectionRule { Field = CollectionRuleField.OnSale, Operator = CollectionRuleOperator.Equals, Value = "true" }, FixedNow).ShouldBeFalse();
        CollectionRuleEvaluator.EvaluateRule(stalePreviousPrice, new CollectionRule { Field = CollectionRuleField.CompareAtPrice, Operator = CollectionRuleOperator.Equals, Value = "60" }, FixedNow).ShouldBeFalse();
        CollectionRuleEvaluator.EvaluateRule(stalePreviousPrice, new CollectionRule { Field = CollectionRuleField.InStock, Operator = CollectionRuleOperator.Equals, Value = "false" }, FixedNow).ShouldBeTrue();
    }

    [Fact]
    public void Evaluate_TagVendorProductTypeAndTitle_HandlesAllStringOperatorsCaseInsensitively()
    {
        var product = CreateSampleProduct();

        // Tag
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.Tag, Operator = CollectionRuleOperator.Equals, Value = "winter" }, FixedNow).ShouldBeTrue();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.Tag, Operator = CollectionRuleOperator.NotEquals, Value = "winter" }, FixedNow).ShouldBeFalse();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.Tag, Operator = CollectionRuleOperator.NotEquals, Value = "summer" }, FixedNow).ShouldBeTrue();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.Tag, Operator = CollectionRuleOperator.Contains, Value = "cotton" }, FixedNow).ShouldBeTrue();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.Tag, Operator = CollectionRuleOperator.StartsWith, Value = "org" }, FixedNow).ShouldBeTrue();

        // Vendor
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.Vendor, Operator = CollectionRuleOperator.Equals, Value = "acme knitwear" }, FixedNow).ShouldBeTrue();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.Vendor, Operator = CollectionRuleOperator.NotEquals, Value = "Other Brand" }, FixedNow).ShouldBeTrue();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.Vendor, Operator = CollectionRuleOperator.Contains, Value = "knit" }, FixedNow).ShouldBeTrue();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.Vendor, Operator = CollectionRuleOperator.StartsWith, Value = "ACME" }, FixedNow).ShouldBeTrue();

        // ProductType matches ID, Alias, or Name
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.ProductType, Operator = CollectionRuleOperator.Equals, Value = ApparelTypeId.ToString() }, FixedNow).ShouldBeTrue();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.ProductType, Operator = CollectionRuleOperator.Equals, Value = "apparel" }, FixedNow).ShouldBeTrue();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.ProductType, Operator = CollectionRuleOperator.Equals, Value = "APPAREL" }, FixedNow).ShouldBeTrue();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.ProductType, Operator = CollectionRuleOperator.NotEquals, Value = "footwear" }, FixedNow).ShouldBeTrue();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.ProductType, Operator = CollectionRuleOperator.Contains, Value = "par" }, FixedNow).ShouldBeTrue();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.ProductType, Operator = CollectionRuleOperator.StartsWith, Value = "app" }, FixedNow).ShouldBeTrue();

        // Title
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.Title, Operator = CollectionRuleOperator.Contains, Value = "merino" }, FixedNow).ShouldBeTrue();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.Title, Operator = CollectionRuleOperator.StartsWith, Value = "organic" }, FixedNow).ShouldBeTrue();
    }

    [Fact]
    public void Evaluate_DateCreated_SupportsFixedIsoDatesAndRelativeDays()
    {
        // Earliest variant DateCreated is 2026-11-20 (26 days before FixedNow 2026-12-16)
        var product = CreateSampleProduct();

        // Relative days: "30d" -> cutoff 2026-11-16 12:00 UTC -> 2026-11-20 is within last 30 days
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.DateCreated, Operator = CollectionRuleOperator.GreaterThan, Value = "30d" }, FixedNow).ShouldBeTrue();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.DateCreated, Operator = CollectionRuleOperator.GreaterThan, Value = "-30d" }, FixedNow).ShouldBeTrue();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.DateCreated, Operator = CollectionRuleOperator.GreaterThan, Value = "10d" }, FixedNow).ShouldBeFalse();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.DateCreated, Operator = CollectionRuleOperator.LessThan, Value = "10d" }, FixedNow).ShouldBeTrue();

        // Fixed ISO dates
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.DateCreated, Operator = CollectionRuleOperator.Equals, Value = "2026-11-20" }, FixedNow).ShouldBeTrue();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.DateCreated, Operator = CollectionRuleOperator.NotEquals, Value = "2026-11-21" }, FixedNow).ShouldBeTrue();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.DateCreated, Operator = CollectionRuleOperator.GreaterThan, Value = "2026-11-01" }, FixedNow).ShouldBeTrue();
        CollectionRuleEvaluator.EvaluateRule(product, new CollectionRule { Field = CollectionRuleField.DateCreated, Operator = CollectionRuleOperator.LessThan, Value = "2026-11-15" }, FixedNow).ShouldBeFalse();
    }

    [Fact]
    public void Evaluate_MatchModeAllVsAny_AndEmptyRules()
    {
        var product = CreateSampleProduct();
        var rules = new List<CollectionRule>
        {
            new() { Field = CollectionRuleField.Vendor, Operator = CollectionRuleOperator.Equals, Value = "Acme Knitwear" },
            new() { Field = CollectionRuleField.Price, Operator = CollectionRuleOperator.LessThan, Value = "10" }
        };

        CollectionRuleEvaluator.Evaluate(product, CollectionRuleMatchMode.All, rules, FixedNow).ShouldBeFalse();
        CollectionRuleEvaluator.Evaluate(product, CollectionRuleMatchMode.Any, rules, FixedNow).ShouldBeTrue();
        CollectionRuleEvaluator.Evaluate(product, CollectionRuleMatchMode.All, [], FixedNow).ShouldBeFalse();
        CollectionRuleEvaluator.Evaluate(product, CollectionRuleMatchMode.Any, null, FixedNow).ShouldBeFalse();
    }
}
