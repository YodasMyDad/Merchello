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

    [Fact]
    public async Task S12_10_TestEfCoreScopeProviderProxy_SupportsAmbientNestingAtomicRollbackAndPostCompleteGuard()
    {
        using var host = new InMemoryMerchelloTestHost();
        var customerA = new CustomerBuilder().WithEmail("outer@example.test").Build();
        var customerB = new CustomerBuilder().WithEmail("inner@example.test").Build();

        // 1. Nested scope sees outer uncommitted write and rolls back BOTH writes when outer scope does not complete
        using (var outer = host.ScopeProvider.CreateScope())
        {
            await outer.ExecuteWithContextAsync(async db =>
            {
                db.Customers.Add(customerA);
                await db.SaveChangesAsync();
                return true;
            });

            using (var inner = host.ScopeProvider.CreateScope())
            {
                var sawOuter = await inner.ExecuteWithContextAsync(async db =>
                {
                    var exists = await db.Customers.AnyAsync(c => c.Id == customerA.Id);
                    db.Customers.Add(customerB);
                    await db.SaveChangesAsync();
                    return exists;
                });
                sawOuter.ShouldBeTrue();
                inner.Complete();
            }

            // Intentionally do NOT call outer.Complete()
        }

        await using (var verifyRollback = host.CreateDbContext())
        {
            (await verifyRollback.Customers.CountAsync()).ShouldBe(0);
        }

        // 2. Uncompleted inner scope poisons outer scope so even outer.Complete() rolls back atomically
        var customerC = new CustomerBuilder().WithEmail("outer-poison@example.test").Build();
        using (var outer = host.ScopeProvider.CreateScope())
        {
            await outer.ExecuteWithContextAsync(async db =>
            {
                db.Customers.Add(customerC);
                await db.SaveChangesAsync();
                return true;
            });

            using (var inner = host.ScopeProvider.CreateScope())
            {
                // Intentionally omit inner.Complete()
                _ = await inner.ExecuteWithContextAsync(db => db.Customers.CountAsync());
            }

            outer.Complete();
        }

        await using (var verifyPoisoned = host.CreateDbContext())
        {
            (await verifyPoisoned.Customers.CountAsync()).ShouldBe(0);
        }

        // 3. Calling ExecuteWithContextAsync after Complete() throws InvalidOperationException
        using (var completedScope = host.ScopeProvider.CreateScope())
        {
            completedScope.Complete();
            await Should.ThrowAsync<InvalidOperationException>(() =>
                completedScope.ExecuteWithContextAsync(db => db.Customers.CountAsync()));
        }
    }

    [Fact]
    public async Task S12_10_BuildersWithId_SyncChildForeignKeysAndPersistCleanly()
    {
        using var host = new InMemoryMerchelloTestHost();
        var customInvoiceId = Guid.NewGuid();
        var customProductId = Guid.NewGuid();
        var componentProduct = new ProductBuilder().WithName("Component").WithSku("COMP-1").Build();

        var bundle = new ProductBuilder()
            .WithName("Bundle")
            .WithSku("BUND-1")
            .AsBundle()
            .AddBundleComponent(componentProduct.Id, quantity: 2)
            .WithId(customProductId)
            .Build();

        bundle.Id.ShouldBe(customProductId);
        bundle.BundleComponents.ShouldAllBe(c => c.BundleProductId == customProductId);

        var customer = new CustomerBuilder().WithEmail("builder-fk@example.test").Build();
        var invoice = new InvoiceBuilder()
            .WithCustomer(customer)
            .AddLineItem("Item 1", 25m)
            .WithPayment(25m)
            .WithId(customInvoiceId)
            .Build();

        invoice.Id.ShouldBe(customInvoiceId);
        invoice.Orders!.ShouldAllBe(o => o.InvoiceId == customInvoiceId);
        invoice.Orders!.SelectMany(o => o.LineItems!).ShouldAllBe(l => l.InvoiceId == customInvoiceId);
        invoice.Payments!.ShouldAllBe(p => p.InvoiceId == customInvoiceId);

        await host.SeedAsync(db =>
        {
            db.Customers.Add(customer);
            db.Invoices.Add(invoice);
            return Task.CompletedTask;
        });

        await using var verifyDb = host.CreateDbContext();
        (await verifyDb.Invoices.CountAsync(i => i.Id == customInvoiceId)).ShouldBe(1);
        (await verifyDb.Payments.CountAsync(p => p.InvoiceId == customInvoiceId)).ShouldBe(1);
    }

    [Fact]
    public async Task S14_01_MaxLengthEnforcingSaveChangesInterceptor_RejectsOversizedIdempotencyKeyOnSqlite()
    {
        using var host = new InMemoryMerchelloTestHost();
        var customer = new CustomerBuilder().WithEmail("maxlen@example.test").Build();
        var invoice = new InvoiceBuilder()
            .WithCustomer(customer)
            .AddLineItem("Upsell", 19.99m)
            .WithPayment(19.99m)
            .Build();
        invoice.Payments!.Single().IdempotencyKey = new string('k', 257); // MaxLength(256) in PaymentDbMapping

        var ex = await Should.ThrowAsync<DbUpdateException>(() => host.SeedAsync(db =>
        {
            db.Customers.Add(customer);
            db.Invoices.Add(invoice);
            return Task.CompletedTask;
        }));
        ex.Message.ShouldContain("truncated");
    }
}
