using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Subscriptions.Models;

namespace Merchello.Testing.Builders;

/// <summary>
/// Fluent builder for creating <see cref="ProductRoot"/> and default <see cref="Product"/> variants in tests.
/// </summary>
public class ProductBuilder
{
    private readonly ProductRoot _root;
    private readonly Product _product;

    public ProductBuilder()
    {
        var rootId = GuidExtensions.NewSequentialGuid;
        var productId = GuidExtensions.NewSequentialGuid;

        var taxGroupId = GuidExtensions.NewSequentialGuid;
        var productTypeId = GuidExtensions.NewSequentialGuid;

        var taxGroup = TestEntityFactory.CreateTaxGroup();
        taxGroup.Id = taxGroupId;
        taxGroup.Name = $"Standard Tax {taxGroupId.ToString("N")[..6]}";
        taxGroup.TaxPercentage = 0m;

        var productType = TestEntityFactory.CreateProductType();
        productType.Id = productTypeId;
        productType.Name = $"Default Type {productTypeId.ToString("N")[..6]}";
        productType.Alias = $"default-type-{productTypeId.ToString("N")[..6]}";

        _root = TestEntityFactory.CreateProductRoot();
        _root.Id = rootId;
        _root.RootName = "Test Product";
        _root.RootUrl = $"test-product-{rootId.ToString("N")[..8]}";
        _root.Status = ProductStatus.Active;
        _root.TaxGroupId = taxGroupId;
        _root.TaxGroup = taxGroup;
        _root.ProductTypeId = productTypeId;
        _root.ProductType = productType;

        _product = TestEntityFactory.CreateProduct();
        _product.Id = productId;
        _product.ProductRootId = rootId;
        _product.ProductRoot = _root;
        _product.Default = true;
        _product.Name = "Test Product";
        _product.Sku = $"SKU-{productId.ToString("N")[..8].ToUpperInvariant()}";
        _product.Price = 25.00m;
        _product.CostOfGoods = 10.00m;
        _product.AvailableForPurchase = true;
        _product.CanPurchase = true;

        _root.Products.Add(_product);
    }

    public ProductBuilder WithId(Guid productId)
    {
        _product.Id = productId;
        foreach (var component in _product.BundleComponents)
        {
            component.BundleProductId = productId;
        }

        return this;
    }

    public ProductBuilder WithRootId(Guid rootId)
    {
        _root.Id = rootId;
        _product.ProductRootId = rootId;
        return this;
    }

    public ProductBuilder WithName(string name)
    {
        _root.RootName = name;
        _product.Name = name;
        return this;
    }

    public ProductBuilder WithRootUrl(string rootUrl)
    {
        _root.RootUrl = rootUrl;
        return this;
    }

    public ProductBuilder WithSku(string sku)
    {
        _product.Sku = sku;
        return this;
    }

    public ProductBuilder WithPrice(decimal price, decimal? previousPrice = null)
    {
        _product.Price = price;
        if (previousPrice.HasValue)
        {
            _product.OnSale = true;
            _product.PreviousPrice = previousPrice.Value;
        }

        return this;
    }

    public ProductBuilder WithCostOfGoods(decimal costOfGoods)
    {
        _product.CostOfGoods = costOfGoods;
        return this;
    }

    public ProductBuilder WithTaxGroupId(Guid taxGroupId)
    {
        _root.TaxGroupId = taxGroupId;
        _root.TaxGroup = null!;
        return this;
    }

    public ProductBuilder WithTaxGroup(TaxGroup taxGroup)
    {
        _root.TaxGroupId = taxGroup.Id;
        _root.TaxGroup = taxGroup;
        return this;
    }

    public ProductBuilder WithProductTypeId(Guid productTypeId)
    {
        _root.ProductTypeId = productTypeId;
        _root.ProductType = null!;
        return this;
    }

    public ProductBuilder WithProductType(ProductType productType)
    {
        _root.ProductTypeId = productType.Id;
        _root.ProductType = productType;
        return this;
    }

    public ProductBuilder WithStatus(ProductStatus status)
    {
        _root.Status = status;
        return this;
    }

    public ProductBuilder WithSchedule(DateTime? publishAtUtc, DateTime? unpublishAtUtc = null)
    {
        _root.PublishAtUtc = publishAtUtc;
        _root.UnpublishAtUtc = unpublishAtUtc;
        return this;
    }

    public ProductBuilder AsDigital(string deliveryMethod = "InstantDownload", int expiryDays = 7, int maxDownloads = 5)
    {
        _root.IsDigitalProduct = true;
        _root.ExtendedData[Constants.ExtendedDataKeys.IsDigital] = true;
        _root.ExtendedData[Constants.ExtendedDataKeys.DigitalDeliveryMethod] = deliveryMethod;
        _root.ExtendedData[Constants.ExtendedDataKeys.DownloadLinkExpiryDays] = expiryDays.ToString();
        _root.ExtendedData[Constants.ExtendedDataKeys.MaxDownloadsPerLink] = maxDownloads.ToString();
        return this;
    }

    public ProductBuilder AsSubscription(BillingInterval interval = BillingInterval.Monthly, int intervalCount = 1, int? trialDays = null)
    {
        _root.IsSubscriptionProduct = true;
        _root.SubscriptionBillingInterval = interval;
        _root.SubscriptionBillingIntervalCount = intervalCount;
        _root.SubscriptionTrialDays = trialDays;
        return this;
    }

    public ProductBuilder AsBundle(BundleFulfilmentMode mode = BundleFulfilmentMode.ExplodeComponents)
    {
        _product.IsBundle = true;
        _product.BundleFulfilmentMode = mode;
        return this;
    }

    public ProductBuilder AddBundleComponent(Guid componentProductId, int quantity = 1, bool isOptional = false, decimal? priceAdjustment = null)
    {
        _product.IsBundle = true;
        _product.BundleComponents.Add(new ProductBundleComponent
        {
            Id = GuidExtensions.NewSequentialGuid,
            BundleProductId = _product.Id,
            ComponentProductId = componentProductId,
            Quantity = quantity,
            IsOptional = isOptional,
            PriceAdjustment = priceAdjustment,
            SortOrder = _product.BundleComponents.Count
        });
        return this;
    }

    public ProductBuilder WithExtendedData(string key, object value)
    {
        _root.ExtendedData[key] = value;
        return this;
    }

    public ProductRoot BuildRoot() => _root;

    public Product Build() => _product;
}
