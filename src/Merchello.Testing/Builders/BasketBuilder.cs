using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Locality.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Testing.Builders;

/// <summary>
/// Fluent builder for creating <see cref="Basket"/> instances in tests.
/// </summary>
public class BasketBuilder
{
    private readonly Basket _basket;

    public BasketBuilder()
    {
        _basket = TestEntityFactory.CreateBasket();
        _basket.Id = GuidExtensions.NewSequentialGuid;
        _basket.Currency = "USD";
        _basket.CurrencySymbol = "$";
        _basket.DateCreated = DateTime.UtcNow;
        _basket.DateUpdated = DateTime.UtcNow;
        _basket.BillingAddress = new Address { CountryCode = "US", Email = "buyer@example.test" };
        _basket.ShippingAddress = new Address { CountryCode = "US", Email = "buyer@example.test" };
    }

    public BasketBuilder WithId(Guid id)
    {
        _basket.Id = id;
        return this;
    }

    public BasketBuilder WithStoreId(Guid? storeId)
    {
        _basket.StoreId = storeId;
        return this;
    }

    public BasketBuilder WithCustomerId(Guid? customerId)
    {
        _basket.CustomerId = customerId;
        return this;
    }

    public BasketBuilder WithCurrency(string currencyCode, string? symbol = null)
    {
        _basket.Currency = currencyCode.Trim().ToUpperInvariant();
        if (!string.IsNullOrWhiteSpace(symbol))
        {
            _basket.CurrencySymbol = symbol;
        }

        return this;
    }

    public BasketBuilder WithPricesIncludeTax(bool pricesIncludeTax = true)
    {
        _basket.PricesIncludeTax = pricesIncludeTax;
        RecalculateSimpleTotals();
        return this;
    }

    public BasketBuilder WithCulture(string culture)
    {
        _basket.Culture = culture;
        return this;
    }

    public BasketBuilder WithBillingAddress(Address address)
    {
        _basket.BillingAddress = address;
        return this;
    }

    public BasketBuilder WithShippingAddress(Address address)
    {
        _basket.ShippingAddress = address;
        return this;
    }

    public BasketBuilder AddProduct(Product product, int quantity = 1, decimal? taxRate = null)
    {
        var line = TestEntityFactory.CreateLineItem();
        line.Id = GuidExtensions.NewSequentialGuid;
        line.ProductId = product.Id;
        line.Sku = product.Sku;
        line.Name = product.Name;
        line.Quantity = quantity;
        line.Amount = product.Price;
        line.Cost = product.CostOfGoods;
        line.LineItemType = LineItemType.Product;
        line.IsTaxable = taxRate is null || taxRate.Value > 0m;
        line.TaxRate = taxRate ?? product.ProductRoot?.TaxGroup?.TaxPercentage ?? 0m;
        line.TaxGroupId = product.ProductRoot?.TaxGroupId;
        _basket.LineItems.Add(line);
        RecalculateSimpleTotals();
        return this;
    }

    public BasketBuilder AddCustomLineItem(string name, decimal unitAmount, int quantity = 1, string? sku = null, decimal taxRate = 0m)
    {
        var line = TestEntityFactory.CreateLineItem();
        line.Id = GuidExtensions.NewSequentialGuid;
        line.Name = name;
        line.Sku = sku ?? $"CUSTOM-{_basket.LineItems.Count + 1}";
        line.Quantity = quantity;
        line.Amount = unitAmount;
        line.LineItemType = LineItemType.Custom;
        line.IsTaxable = taxRate > 0m;
        line.TaxRate = taxRate;
        _basket.LineItems.Add(line);
        RecalculateSimpleTotals();
        return this;
    }

    public BasketBuilder AddDiscount(string name, decimal discountAmount)
    {
        var negativeAmount = discountAmount > 0m ? -discountAmount : discountAmount;
        var line = TestEntityFactory.CreateLineItem();
        line.Id = GuidExtensions.NewSequentialGuid;
        line.Name = name;
        line.Quantity = 1;
        line.Amount = negativeAmount;
        line.LineItemType = LineItemType.Discount;
        _basket.LineItems.Add(line);
        RecalculateSimpleTotals();
        return this;
    }

    public BasketBuilder WithShipping(decimal shippingCost)
    {
        _basket.Shipping = shippingCost;
        RecalculateSimpleTotals();
        return this;
    }

    public BasketBuilder RecalculateSimpleTotals()
    {
        var productLines = _basket.LineItems
            .Where(l => l.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .ToList();
        var productSubTotal = productLines.Sum(l => l.Amount * l.Quantity);
        var discountTotal = _basket.LineItems
            .Where(l => l.LineItemType == LineItemType.Discount)
            .Sum(l => Math.Abs(l.Amount * l.Quantity));
        var adjusted = Math.Max(0m, productSubTotal - discountTotal);
        var discountRatio = productSubTotal > 0m ? adjusted / productSubTotal : 0m;

        var tax = _basket.PricesIncludeTax
            ? productLines.Where(l => l.IsTaxable && l.TaxRate > 0m).Sum(l =>
            {
                var lineGross = Math.Round(l.Amount * l.Quantity * discountRatio, 2, MidpointRounding.AwayFromZero);
                var lineNet = Math.Round(lineGross / (1m + (l.TaxRate / 100m)), 2, MidpointRounding.AwayFromZero);
                return lineGross - lineNet;
            })
            : productLines.Where(l => l.IsTaxable && l.TaxRate > 0m).Sum(l =>
                Math.Round(l.Amount * l.Quantity * discountRatio * (l.TaxRate / 100m), 2, MidpointRounding.AwayFromZero));

        _basket.SubTotal = productSubTotal;
        _basket.Discount = discountTotal;
        _basket.AdjustedSubTotal = adjusted;
        _basket.Tax = tax;
        _basket.Total = _basket.PricesIncludeTax
            ? _basket.AdjustedSubTotal + _basket.Shipping + (_basket.PaymentFee ?? 0m)
            : _basket.AdjustedSubTotal + _basket.Shipping + _basket.Tax + (_basket.PaymentFee ?? 0m);
        return this;
    }

    public Basket Build() => _basket;
}
