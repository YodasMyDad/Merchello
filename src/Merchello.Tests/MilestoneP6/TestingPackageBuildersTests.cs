using Merchello.Core.Products.Models;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Tax.Services.Models;
using Merchello.Testing.Builders;
using Merchello.Testing.Host;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.MilestoneP6;

public class TestingPackageBuildersTests
{
    [Fact]
    public async Task InMemoryMerchelloTestHost_AndFluentBuilders_SupportFullUnitAndPersistenceTesting()
    {
        using var host = new InMemoryMerchelloTestHost(storeCurrencyCode: "GBP", defaultShippingCountry: "GB");
        host.SetExchangeRate("EUR", "GBP", 0.85m);

        var store = new StoreBuilder()
            .WithStoreKey("uk")
            .WithDisplayName("UK Boutique")
            .WithCurrency("GBP")
            .WithDefaultCountry("GB")
            .WithPricesIncludeTax(true, homeTaxCountryCode: "GB")
            .Build();

        var customer = new CustomerBuilder()
            .WithEmail("vip@boutique.test")
            .WithName("Clara", "Oswald")
            .WithTaxExempt(true, "GB999888777")
            .WithAccountTerms(30, creditLimit: 5000m)
            .Build();

        var product = new ProductBuilder()
            .WithName("Monthly Coffee Subscription")
            .WithSku("COFFEE-SUB-1")
            .WithPrice(20.00m, previousPrice: 24.00m)
            .WithCostOfGoods(7.50m)
            .WithStatus(ProductStatus.Active)
            .AsSubscription(BillingInterval.Monthly, intervalCount: 1, trialDays: 14)
            .Build();

        var bundle = new ProductBuilder()
            .WithName("Starter Kit Bundle")
            .WithSku("KIT-01")
            .WithPrice(59.99m)
            .AsBundle(BundleFulfilmentMode.ExplodeComponents)
            .AddBundleComponent(product.Id, quantity: 2)
            .Build();

        var basket = new BasketBuilder()
            .WithStoreId(store.Id)
            .WithCustomerId(customer.Id)
            .WithCurrency("GBP", "£")
            .WithPricesIncludeTax(true)
            .AddProduct(product, quantity: 2, taxRate: 20m)
            .AddDiscount("VIP10", 4.00m)
            .WithShipping(5.00m)
            .Build();

        var invoice = new InvoiceBuilder()
            .WithStoreId(store.Id)
            .WithCustomer(customer)
            .WithInvoiceNumber("UK-10001")
            .WithCurrency("EUR", "€")
            .WithStoreCurrency("GBP")
            .WithExchangeRate(0.85m, "test-fx")
            .AddLineItem("Espresso Grinder", 85.00m, 1, "GRIND-1", 20m)
            .WithPayment(102.00m, "stripe")
            .Build();

        // Assertions on builders
        product.OnSale.ShouldBeTrue();
        product.ProductRoot.IsSubscriptionProduct.ShouldBeTrue();
        product.ProductRoot.SubscriptionTrialDays.ShouldBe(14);
        bundle.IsBundle.ShouldBeTrue();
        bundle.BundleComponents.Count.ShouldBe(1);
        basket.SubTotal.ShouldBe(40.00m);
        basket.Discount.ShouldBe(4.00m);
        basket.AdjustedSubTotal.ShouldBe(36.00m);
        invoice.TotalInStoreCurrency.ShouldNotBeNull();
        invoice.Payments!.Count.ShouldBe(1);

        // Verify real TaxCalculationService wired inside InMemoryMerchelloTestHost (B2B tax-exempt gross VAT stripping)
        var taxResult = host.TaxCalculationService.CalculateOrderTax(new OrderTaxInput
        {
            PricesIncludeTax = true,
            IsTaxExempt = true,
            HomeTaxRate = 20m,
            TaxableItems =
            [
                new TaxableItemWithDiscounts
                {
                    ItemTotal = 20.00m,
                    TaxRate = 20m,
                    IsTaxable = true
                }
            ]
        }, "GBP");

        taxResult.TotalTax.ShouldBe(0m);
        taxResult.GrossSubtotalAdjustment.ShouldBe(-3.33m);

        // Verify SeedAsync + ScopeProvider + Reset()
        await host.SeedAsync(db =>
        {
            db.MerchelloStores.Add(store);
            db.Customers.Add(customer);
            return Task.CompletedTask;
        });

        using (var scope = host.ScopeProvider.CreateScope())
        {
            var count = await scope.ExecuteWithContextAsync(db => db.Customers.CountAsync());
            scope.Complete();
            count.ShouldBe(1);
        }

        host.Reset();

        await using var afterReset = host.CreateDbContext();
        (await afterReset.Customers.CountAsync()).ShouldBe(0);
    }
}
