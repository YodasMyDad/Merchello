using System.Data;
using System.Data.Common;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Customers.Factories;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Models;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.Services;
using Merchello.Core.Protocols.Services.Interfaces;
using Merchello.Core.Protocols.Webhooks;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Factories;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Upgrade.Services;
using Merchello.Core.Warehouses.Factories;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Data;

/// <summary>
/// Regression tests verifying fixes from the Merchello EF Core &amp; Umbraco EFCoreScope audit:
/// wrapped SQLite connections without custom ef_* functions, automatic concurrency token rotation,
/// atomic Id-scoped idempotency replacement, >1,000-ID IN-clause chunking, local-to-UTC discount
/// date conversion, housekeeping sweeps when key rotation is disabled, and |DataDirectory| resolution.
/// </summary>
public class EfCoreAuditRegressionTests
{
    [Fact]
    public async Task WrappedSqliteConnection_WithoutEfCustomFunctions_SupportsProductFeedCustomerGiftCardsAndStatementSorting()
    {
        // Simulate Umbraco's SqlitePreferDeferredTransactionsConnection wrapper, which does NOT derive
        // from SqliteConnection, so EF Core cannot register custom SQLite functions (ef_compare, ef_mul, etc.).
        using var innerSqlite = new SqliteConnection("Data Source=:memory:");
        await innerSqlite.OpenAsync();
        using var wrappedConnection = new NonSqliteWrapperConnection(innerSqlite);

        var options = new DbContextOptionsBuilder<MerchelloDbContext>()
            .UseSqlite(wrappedConnection)
            .Options;

        await using (var setupDb = new MerchelloDbContext(options))
        {
            await setupDb.Database.EnsureCreatedAsync();

            // Prove ef_compare is genuinely absent on this wrapped connection
            await Should.ThrowAsync<SqliteException>(async () =>
                await setupDb.Database.ExecuteSqlRawAsync("SELECT ef_compare('1', '2')"));

            var taxGroup = new TaxGroup { Name = "Standard", TaxPercentage = 20m };
            var productType = new ProductType { Name = "Physical", Alias = "physical" };
            var root = new ProductRoot
            {
                Id = GuidExtensions.NewSequentialGuid,
                RootName = "Audit Widget",
                TaxGroupId = taxGroup.Id,
                ProductTypeId = productType.Id,
                IsDigitalProduct = false
            };
            var onSaleProduct = new Product
            {
                ProductRootId = root.Id,
                Name = "Audit Widget - Sale",
                Sku = "AUDIT-SALE-1",
                Price = 25.00m,
                PreviousPrice = 40.00m,
                OnSale = true,
                AvailableForPurchase = true,
                CanPurchase = true
            };
            var fullPriceProduct = new Product
            {
                ProductRootId = root.Id,
                Name = "Audit Widget - Full",
                Sku = "AUDIT-FULL-1",
                Price = 120.00m,
                OnSale = false,
                AvailableForPurchase = true,
                CanPurchase = true
            };

            var customer = new Customer
            {
                Email = "giftcard-holder@example.com",
                FirstName = "Ada",
                LastName = "Lovelace",
                HasAccountTerms = true
            };
            var giftCard = new GiftCard
            {
                Code = "GC-AUDIT-001",
                InitialBalance = 50m,
                CurrentBalance = 35.50m,
                CurrencyCode = "USD",
                Status = GiftCardStatus.Active,
                IssuedToCustomerId = customer.Id
            };

            var invoice1 = new Invoice
            {
                CustomerId = customer.Id,
                InvoiceNumber = "INV-AUDIT-001",
                CurrencyCode = "USD",
                StoreCurrencyCode = "USD",
                Total = 150.00m,
                TotalInStoreCurrency = 150.00m
            };
            var invoice2 = new Invoice
            {
                CustomerId = customer.Id,
                InvoiceNumber = "INV-AUDIT-002",
                CurrencyCode = "EUR",
                StoreCurrencyCode = "USD",
                Total = 200.00m,
                PricingExchangeRate = 1.25m,
                TotalInStoreCurrency = null // exercises PricingExchangeRate multiplication branch in SQL
            };

            setupDb.TaxGroups.Add(taxGroup);
            setupDb.ProductTypes.Add(productType);
            setupDb.RootProducts.Add(root);
            setupDb.Products.AddRange(onSaleProduct, fullPriceProduct);
            setupDb.Customers.Add(customer);
            setupDb.GiftCards.Add(giftCard);
            setupDb.Invoices.AddRange(invoice1, invoice2);
            await setupDb.SaveChangesAsync();
        }

        var scopeProvider = CreateScopeProvider(() => new MerchelloDbContext(options));

        // 1. ProductFeedCatalogPipeline: OnlyOnSale + MinPrice + MaxPrice (previously emitted ef_compare)
        var pipeline = new ProductFeedCatalogPipeline(
            scopeProvider,
            Mock.Of<IExchangeRateCache>(),
            Mock.Of<ITaxService>(),
            Mock.Of<IProductFeedResolverRegistry>(),
            Mock.Of<IProductFeedMediaUrlResolver>(),
            Mock.Of<IShippingOptionEligibilityService>(),
            Mock.Of<IShippingProviderManager>(),
            Mock.Of<IHttpContextAccessor>(),
            Mock.Of<ICurrencyService>(),
            Options.Create(new MerchelloSettings()),
            Mock.Of<ILogger>());

        var filteredProducts = await pipeline.QueryProductBatchAsync(
            new ProductFeedFilterConfig
            {
                OnlyOnSale = true,
                MinPrice = 10m,
                MaxPrice = 50m
            },
            lastProductId: null,
            batchSize: 50,
            CancellationToken.None);

        filteredProducts.Count.ShouldBe(1);
        filteredProducts[0].Sku.ShouldBe("AUDIT-SALE-1");

        // 2. CustomerService.DeleteAsync: GiftCard CurrentBalance > 0 blocker check (previously emitted ef_compare)
        Guid customerId;
        await using (var lookupDb = new MerchelloDbContext(options))
        {
            customerId = await lookupDb.Customers.Select(c => c.Id).FirstAsync();
        }

        var customerService = new CustomerService(
            scopeProvider,
            new CustomerFactory(),
            Mock.Of<IMerchelloNotificationPublisher>(),
            Mock.Of<ILogger<CustomerService>>());

        var deleteResult = await customerService.DeleteAsync(customerId, CancellationToken.None);
        deleteResult.Success.ShouldBeFalse();
        deleteResult.Messages.ShouldContain(m =>
            m.Message != null && m.Message.Contains("gift card", StringComparison.OrdinalIgnoreCase));

        // 3. StatementService.GetOutstandingInvoicesPagedAsync with SortBy = "total" (previously emitted ef_compare + ef_mul)
        var paymentServiceMock = new Mock<IPaymentService>();
        paymentServiceMock
            .Setup(p => p.CalculatePaymentStatus(It.IsAny<CalculatePaymentStatusParameters>()))
            .Returns<CalculatePaymentStatusParameters>(p => new PaymentStatusDetails
            {
                Status = InvoicePaymentStatus.Unpaid,
                StatusDisplay = "Unpaid",
                BalanceDue = p.InvoiceTotal,
                BalanceDueInStoreCurrency = p.InvoiceTotalInStoreCurrency ?? p.InvoiceTotal
            });

        var statementService = new StatementService(
            scopeProvider,
            paymentServiceMock.Object,
            new CurrencyService(Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" })),
            Mock.Of<IPdfService>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }));

        var sortedDesc = await statementService.GetOutstandingInvoicesPagedAsync(
            new OutstandingInvoicesQueryParameters
            {
                Page = 1,
                PageSize = 10,
                SortBy = "total",
                SortDirection = "desc"
            },
            CancellationToken.None);

        var sortedItems = sortedDesc.Items.ToList();
        sortedItems.Count.ShouldBe(2);
        sortedItems[0].InvoiceNumber.ShouldBe("INV-AUDIT-002"); // 200 * 1.25 = 250 > 150
        sortedItems[1].InvoiceNumber.ShouldBe("INV-AUDIT-001");
    }

    [Fact]
    public async Task MerchelloDbContext_RotatesConcurrencyTokens_OnBasketProtocolSessionAndProductWarehouse()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<MerchelloDbContext>()
            .UseSqlite(connection)
            .Options;

        var basketId = GuidExtensions.NewSequentialGuid;
        var sessionId = GuidExtensions.NewSequentialGuid;
        var productId = GuidExtensions.NewSequentialGuid;
        var warehouseId = GuidExtensions.NewSequentialGuid;

        await using (var setupDb = new MerchelloDbContext(options))
        {
            await setupDb.Database.EnsureCreatedAsync();

            var taxGroup = new TaxGroup { Name = "Std", TaxPercentage = 10m };
            var productType = new ProductType { Name = "Goods", Alias = "goods" };
            var root = new ProductRoot { Id = GuidExtensions.NewSequentialGuid, RootName = "Item", TaxGroupId = taxGroup.Id, ProductTypeId = productType.Id };
            var product = new Product { Id = productId, ProductRootId = root.Id, Name = "V1", Sku = "SKU-CONC-1", Price = 10m };
            var warehouse = new Warehouse { Id = warehouseId, Name = "Main", Code = "MAIN" };
            var pw = new ProductWarehouse { ProductId = productId, WarehouseId = warehouseId, Stock = 10, TrackStock = true };
            var basket = new Basket { Id = basketId, Currency = "USD", CurrencySymbol = "$" };
            var protocolSession = new ProtocolSession
            {
                Id = sessionId,
                Protocol = "ucp",
                AgentId = "https://agent.example.com/profile",
                Status = "incomplete",
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1)
            };

            setupDb.TaxGroups.Add(taxGroup);
            setupDb.ProductTypes.Add(productType);
            setupDb.RootProducts.Add(root);
            setupDb.Products.Add(product);
            setupDb.Warehouses.Add(warehouse);
            setupDb.ProductWarehouses.Add(pw);
            setupDb.Baskets.Add(basket);
            setupDb.ProtocolSessions.Add(protocolSession);
            await setupDb.SaveChangesAsync();
        }

        // Concurrent Basket update -> second save must throw DbUpdateConcurrencyException
        await using (var db1 = new MerchelloDbContext(options))
        await using (var db2 = new MerchelloDbContext(options))
        {
            var b1 = await db1.Baskets.FirstAsync(b => b.Id == basketId);
            var b2 = await db2.Baskets.FirstAsync(b => b.Id == basketId);
            var initialStamp = b1.ConcurrencyStamp;

            b1.SubTotal = 42m;
            await db1.SaveChangesAsync();
            b1.ConcurrencyStamp.ShouldNotBe(initialStamp);

            b2.SubTotal = 99m;
            await Should.ThrowAsync<DbUpdateConcurrencyException>(() => db2.SaveChangesAsync());
        }

        // Concurrent ProtocolSession update -> second save must throw DbUpdateConcurrencyException
        await using (var db1 = new MerchelloDbContext(options))
        await using (var db2 = new MerchelloDbContext(options))
        {
            var s1 = await db1.ProtocolSessions.FirstAsync(s => s.Id == sessionId);
            var s2 = await db2.ProtocolSessions.FirstAsync(s => s.Id == sessionId);
            var initialStamp = s1.ConcurrencyStamp;

            s1.Status = "ready_for_complete";
            await db1.SaveChangesAsync();
            s1.ConcurrencyStamp.ShouldNotBe(initialStamp);

            s2.Status = "canceled";
            await Should.ThrowAsync<DbUpdateConcurrencyException>(() => db2.SaveChangesAsync());
        }

        // Concurrent ProductWarehouse update -> second save must throw DbUpdateConcurrencyException
        await using (var db1 = new MerchelloDbContext(options))
        await using (var db2 = new MerchelloDbContext(options))
        {
            var pw1 = await db1.ProductWarehouses.FirstAsync(x => x.ProductId == productId && x.WarehouseId == warehouseId);
            var pw2 = await db2.ProductWarehouses.FirstAsync(x => x.ProductId == productId && x.WarehouseId == warehouseId);
            var initialVersion = pw1.RowVersion.ToArray();

            pw1.Stock = 8;
            await db1.SaveChangesAsync();
            pw1.RowVersion.ShouldNotBe(initialVersion);

            pw2.Stock = 5;
            await Should.ThrowAsync<DbUpdateConcurrencyException>(() => db2.SaveChangesAsync());
        }
    }

    [Fact]
    public async Task S14_09_AllConcurrencyTokenEntities_AutoRotateTokenOnSaveChangesAsync()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<MerchelloDbContext>()
            .UseSqlite(connection)
            .Options;

        await using (var setupDb = new MerchelloDbContext(options))
        {
            await setupDb.Database.EnsureCreatedAsync();

            var discoveredEntities = setupDb.Model.GetEntityTypes()
                .Where(et => et.GetProperties().Any(p => p.IsConcurrencyToken))
                .Select(et => et.ClrType.Name)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();

            // Exhaustive model-driven completeness check: any new entity declaring IsConcurrencyToken()
            // must be added here AND handled by MerchelloDbContext.UpdateConcurrencyTokens().
            discoveredEntities.ShouldBe(
                ["Basket", "GiftCard", "ProductWarehouse", "ProtocolSession", "Return", "Shipment"],
                "Update this test and MerchelloDbContext.UpdateConcurrencyTokens() whenever a new concurrency-tracked entity is added.");
        }

        // Seed all 6 concurrency-token entities
        var basketId = GuidExtensions.NewSequentialGuid;
        var giftCardId = GuidExtensions.NewSequentialGuid;
        var sessionId = GuidExtensions.NewSequentialGuid;
        var warehouseId = GuidExtensions.NewSequentialGuid;
        var productRootId = GuidExtensions.NewSequentialGuid;
        var productId = GuidExtensions.NewSequentialGuid;
        var invoiceId = GuidExtensions.NewSequentialGuid;
        var orderId = GuidExtensions.NewSequentialGuid;
        var shipmentId = GuidExtensions.NewSequentialGuid;
        var returnId = GuidExtensions.NewSequentialGuid;

        await using (var seedDb = new MerchelloDbContext(options))
        {
            seedDb.Baskets.Add(new Basket { Id = basketId, Currency = "USD", CurrencySymbol = "$" });
            seedDb.GiftCards.Add(new Core.GiftCards.Models.GiftCard
            {
                Id = giftCardId,
                Code = "GC-CONC-1234",
                CurrencyCode = "USD",
                InitialBalance = 100m,
                CurrentBalance = 100m
            });
            seedDb.ProtocolSessions.Add(new ProtocolSession
            {
                Id = sessionId,
                Protocol = "ucp",
                AgentId = "https://agent.example.com/profile",
                Status = "incomplete",
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1)
            });

            var taxGroup = new TaxGroup { Id = GuidExtensions.NewSequentialGuid, Name = "Standard", TaxPercentage = 20m };
            var productType = new ProductType { Id = GuidExtensions.NewSequentialGuid, Name = "Default", Alias = "default" };
            var productRoot = new ProductRoot
            {
                Id = productRootId,
                RootName = "Root",
                TaxGroupId = taxGroup.Id,
                ProductTypeId = productType.Id
            };
            var product = new Product { Id = productId, ProductRootId = productRootId, Name = "V1", Sku = "SKU-CONC" };
            var warehouse = new Warehouse { Id = warehouseId, Name = "WH" };
            var shippingOption = new ShippingOption { Id = GuidExtensions.NewSequentialGuid, WarehouseId = warehouseId, Name = "Std" };
            var customerId = GuidExtensions.NewSequentialGuid;
            var customer = new Core.Customers.Models.Customer
            {
                Id = customerId,
                Email = "conc@example.com",
                FirstName = "Conc",
                LastName = "Tester"
            };
            var invoice = new Invoice
            {
                Id = invoiceId,
                CustomerId = customerId,
                InvoiceNumber = "INV-CONC-1",
                CurrencyCode = "USD",
                StoreCurrencyCode = "USD",
                Total = 100m,
                TotalInStoreCurrency = 100m
            };
            var order = new Order
            {
                Id = orderId,
                InvoiceId = invoiceId,
                WarehouseId = warehouseId,
                ShippingOptionId = shippingOption.Id,
                Status = OrderStatus.ReadyToFulfill
            };
            var shipment = new Shipment
            {
                Id = shipmentId,
                OrderId = orderId,
                WarehouseId = warehouseId
            };
            var rmaReturn = new Core.Returns.Models.Return
            {
                Id = returnId,
                RmaNumber = "RMA-CONC-1",
                InvoiceId = invoiceId,
                OrderId = orderId,
                CustomerId = customerId
            };

            seedDb.Customers.Add(customer);
            seedDb.TaxGroups.Add(taxGroup);
            seedDb.ProductTypes.Add(productType);
            seedDb.RootProducts.Add(productRoot);
            seedDb.Products.Add(product);
            seedDb.Warehouses.Add(warehouse);
            seedDb.ShippingOptions.Add(shippingOption);
            seedDb.ProductWarehouses.Add(new ProductWarehouse { ProductId = productId, WarehouseId = warehouseId, Stock = 10 });
            seedDb.Invoices.Add(invoice);
            seedDb.Orders.Add(order);
            seedDb.Shipments.Add(shipment);
            seedDb.Returns.Add(rmaReturn);
            await seedDb.SaveChangesAsync();
        }

        // Verify GiftCard auto-rotates ConcurrencyStamp and rejects stale writer
        await using (var db1 = new MerchelloDbContext(options))
        await using (var db2 = new MerchelloDbContext(options))
        {
            var g1 = await db1.GiftCards.SingleAsync(x => x.Id == giftCardId);
            var g2 = await db2.GiftCards.SingleAsync(x => x.Id == giftCardId);
            var before = g1.ConcurrencyStamp;

            g1.CurrentBalance = 80m;
            await db1.SaveChangesAsync();
            g1.ConcurrencyStamp.ShouldNotBe(before);

            g2.CurrentBalance = 60m;
            await Should.ThrowAsync<DbUpdateConcurrencyException>(() => db2.SaveChangesAsync());
        }

        // Verify Return auto-rotates ConcurrencyStamp and rejects stale writer
        await using (var db1 = new MerchelloDbContext(options))
        await using (var db2 = new MerchelloDbContext(options))
        {
            var r1 = await db1.Returns.SingleAsync(x => x.Id == returnId);
            var r2 = await db2.Returns.SingleAsync(x => x.Id == returnId);
            var before = r1.ConcurrencyStamp;

            r1.StaffNotes = "Updated by writer 1";
            await db1.SaveChangesAsync();
            r1.ConcurrencyStamp.ShouldNotBe(before);

            r2.StaffNotes = "Stale writer 2";
            await Should.ThrowAsync<DbUpdateConcurrencyException>(() => db2.SaveChangesAsync());
        }

        // Verify Shipment auto-rotates RowVersion and rejects stale writer
        await using (var db1 = new MerchelloDbContext(options))
        await using (var db2 = new MerchelloDbContext(options))
        {
            var sh1 = await db1.Shipments.SingleAsync(x => x.Id == shipmentId);
            var sh2 = await db2.Shipments.SingleAsync(x => x.Id == shipmentId);
            var before = (sh1.RowVersion ?? []).ToArray();

            sh1.TrackingNumber = "TRK-1";
            await db1.SaveChangesAsync();
            (sh1.RowVersion ?? []).ShouldNotBe(before);

            sh2.TrackingNumber = "TRK-STALE";
            await Should.ThrowAsync<DbUpdateConcurrencyException>(() => db2.SaveChangesAsync());
        }

        // Verify Basket, ProtocolSession, and ProductWarehouse auto-rotate too
        await using (var db1 = new MerchelloDbContext(options))
        {
            var b = await db1.Baskets.SingleAsync(x => x.Id == basketId);
            var bBefore = b.ConcurrencyStamp;
            b.SubTotal = 42m;
            await db1.SaveChangesAsync();
            b.ConcurrencyStamp.ShouldNotBe(bBefore);

            var ps = await db1.ProtocolSessions.SingleAsync(x => x.Id == sessionId);
            var psBefore = ps.ConcurrencyStamp;
            ps.Status = "ready_for_complete";
            await db1.SaveChangesAsync();
            ps.ConcurrencyStamp.ShouldNotBe(psBefore);

            var pw = await db1.ProductWarehouses.SingleAsync(x => x.ProductId == productId && x.WarehouseId == warehouseId);
            var pwBefore = pw.RowVersion.ToArray();
            pw.Stock = 9;
            await db1.SaveChangesAsync();
            pw.RowVersion.ShouldNotBe(pwBefore);
        }
    }

    [Fact]
    public async Task UcpIdempotencyStore_AcquireAsync_ReplacesExpiredRowAndPreservesLiveRowOnConcurrentReplay()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<MerchelloDbContext>()
            .UseSqlite(connection)
            .Options;

        await using (var setupDb = new MerchelloDbContext(options))
        {
            await setupDb.Database.EnsureCreatedAsync();
        }

        var scopeProvider = CreateScopeProvider(() => new MerchelloDbContext(options));
        var store = new UcpIdempotencyStore(scopeProvider, Mock.Of<ILogger<UcpIdempotencyStore>>());

        // Seed an expired record for key "idem-1"
        var firstAcquire = await store.AcquireAsync("ucp", "agent-1", "POST", "/sessions", "idem-1", "hash-old");
        firstAcquire.Outcome.ShouldBe(IdempotencyAcquireOutcome.Acquired);
        firstAcquire.CompositeKeyHash.ShouldNotBeNull();
        await store.CompleteAsync(firstAcquire.CompositeKeyHash!, 200, "application/json", "{\"ok\":1}");

        // Force expiration on the stored row
        await using (var expireDb = new MerchelloDbContext(options))
        {
            var row = await expireDb.ProtocolIdempotencyRecords.FirstAsync();
            row.ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5);
            await expireDb.SaveChangesAsync();
        }

        // Re-acquiring should delete expired row by Id and insert a fresh live row
        var reacquire = await store.AcquireAsync("ucp", "agent-1", "POST", "/sessions", "idem-1", "hash-new");
        reacquire.Outcome.ShouldBe(IdempotencyAcquireOutcome.Acquired);
        reacquire.CompositeKeyHash.ShouldNotBeNull();

        // Concurrent caller with the same key sees InProgress (live row is NOT deleted)
        var concurrent = await store.AcquireAsync("ucp", "agent-1", "POST", "/sessions", "idem-1", "hash-new");
        concurrent.Outcome.ShouldBe(IdempotencyAcquireOutcome.InProgress);

        // ReleaseInProgressAsync via ExecuteDeleteAsync cleans it up cleanly even if called twice
        await store.ReleaseInProgressAsync(reacquire.CompositeKeyHash!);
        await store.ReleaseInProgressAsync(reacquire.CompositeKeyHash!);

        await using (var verifyDb = new MerchelloDbContext(options))
        {
            (await verifyDb.ProtocolIdempotencyRecords.CountAsync()).ShouldBe(0);
        }
    }

    [Fact]
    public async Task CustomerPrivacyService_HandlesMoreThan1000InvoicesWithoutExceedingSqliteParameterLimit()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<MerchelloDbContext>()
            .UseSqlite(connection)
            .Options;

        var customerId = GuidExtensions.NewSequentialGuid;
        const int invoiceCount = 1050; // Exceeds SQLite's 999 parameter cap without chunking

        await using (var setupDb = new MerchelloDbContext(options))
        {
            await setupDb.Database.EnsureCreatedAsync();

            var customer = new Customer
            {
                Id = customerId,
                Email = "high-volume@example.com",
                FirstName = "Grace",
                LastName = "Hopper"
            };
            setupDb.Customers.Add(customer);

            for (var i = 0; i < invoiceCount; i++)
            {
                setupDb.Invoices.Add(new Invoice
                {
                    CustomerId = customerId,
                    InvoiceNumber = $"INV-HV-{i:D4}",
                    CurrencyCode = "USD",
                    StoreCurrencyCode = "USD",
                    Total = 10m,
                    TotalInStoreCurrency = 10m
                });
            }

            await setupDb.SaveChangesAsync();
        }

        var scopeProvider = CreateScopeProvider(() => new MerchelloDbContext(options));
        var privacyService = new CustomerPrivacyService(
            scopeProvider,
            new AddressFactory(),
            new AuditTrailEntryFactory(),
            Mock.Of<IMerchelloNotificationPublisher>(),
            Mock.Of<ILogger<CustomerPrivacyService>>());

        var summaryResult = await privacyService.GetPrivacySummaryAsync(customerId, CancellationToken.None);
        summaryResult.Success.ShouldBeTrue();
        summaryResult.ResultObject.ShouldNotBeNull();
        summaryResult.ResultObject.InvoiceCount.ShouldBe(invoiceCount);

        var eraseResult = await privacyService.EraseCustomerAsync(
            new EraseCustomerParameters
            {
                CustomerId = customerId,
                ConfirmationEmail = "high-volume@example.com",
                Reason = "GDPR test"
            },
            CancellationToken.None);

        eraseResult.Success.ShouldBeTrue();
        eraseResult.ResultObject.ShouldNotBeNull();
        eraseResult.ResultObject.InvoicesPreservedAndScrubbed.ShouldBe(invoiceCount);
    }

    [Fact]
    public async Task UcpSigningKeyRotationJob_StillPrunesExpiredRecords_WhenKeyRotationDaysIsZero()
    {
        var signingKeyStore = new Mock<ISigningKeyStore>();
        var idempotencyStore = new Mock<IUcpIdempotencyStore>();
        idempotencyStore.Setup(x => x.PruneExpiredAsync(It.IsAny<CancellationToken>())).ReturnsAsync(3);
        var sessionStore = new Mock<IProtocolSessionStore>();
        sessionStore.Setup(x => x.PruneExpiredAsync(It.IsAny<CancellationToken>())).ReturnsAsync(2);

        var services = new ServiceCollection();
        services.AddSingleton(signingKeyStore.Object);
        services.AddSingleton(idempotencyStore.Object);
        services.AddSingleton(sessionStore.Object);
        await using var serviceProvider = services.BuildServiceProvider();

        var job = new UcpSigningKeyRotationJob(
            serviceProvider.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<ISeedDataInstallationState>(),
            Options.Create(new ProtocolSettings
            {
                Ucp = new UcpSettings { SigningKeyRotationDays = 0 }
            }),
            Mock.Of<IRuntimeState>(),
            Mock.Of<ILogger<UcpSigningKeyRotationJob>>());

        await job.RotateIfDueAsync(CancellationToken.None);

        signingKeyStore.Verify(x => x.RotateKeysIfDueAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        idempotencyStore.Verify(x => x.PruneExpiredAsync(It.IsAny<CancellationToken>()), Times.Once);
        sessionStore.Verify(x => x.PruneExpiredAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DiscountDbMapping_ConvertsLocalDateTimeToUtcInsteadOfMislabellingKind()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<MerchelloDbContext>()
            .UseSqlite(connection)
            .Options;

        var localStart = new DateTime(2026, 6, 15, 14, 30, 0, DateTimeKind.Local);
        var expectedUtcStart = localStart.ToUniversalTime();
        var discountId = GuidExtensions.NewSequentialGuid;

        await using (var setupDb = new MerchelloDbContext(options))
        {
            await setupDb.Database.EnsureCreatedAsync();

            setupDb.Discounts.Add(new Discount
            {
                Id = discountId,
                Name = "Summer Local Time Test",
                StartsAt = localStart,
                EndsAt = localStart.AddDays(5)
            });
            await setupDb.SaveChangesAsync();
        }

        await using (var verifyDb = new MerchelloDbContext(options))
        {
            var loaded = await verifyDb.Discounts.AsNoTracking().FirstAsync(d => d.Id == discountId);
            loaded.StartsAt.Kind.ShouldBe(DateTimeKind.Utc);
            loaded.StartsAt.ShouldBe(expectedUtcStart);
            loaded.EndsAt.ShouldNotBeNull();
            loaded.EndsAt.Value.Kind.ShouldBe(DateTimeKind.Utc);
            loaded.EndsAt.Value.ShouldBe(localStart.AddDays(5).ToUniversalTime());
        }
    }

    [Theory]
    [InlineData("Data Source=|DataDirectory|/Umbraco.sqlite.db;Cache=Shared;Foreign Keys=True;Pooling=True")]
    [InlineData("Data Source=|datadirectory|/Umbraco.sqlite.db;Cache=Shared;Foreign Keys=True;Pooling=True")]
    [InlineData("Data Source=|DATADIRECTORY|/Umbraco.sqlite.db;Cache=Shared;Foreign Keys=True;Pooling=True")]
    public void MerchelloDbContext_ResolveDataDirectory_ExpandsTokenCaseInsensitively(string rawConnectionString)
    {
        var previousDataDir = AppDomain.CurrentDomain.GetData("DataDirectory");
        try
        {
            AppDomain.CurrentDomain.SetData("DataDirectory", @"C:\Temp\UmbracoData");

            var resolved = MerchelloDbContext.ResolveDataDirectory(rawConnectionString);

            resolved.ShouldNotContain("|DataDirectory|", Case.Insensitive);
            resolved.ShouldContain(@"C:\Temp\UmbracoData");
        }
        finally
        {
            AppDomain.CurrentDomain.SetData("DataDirectory", previousDataDir);
        }
    }

    [Fact]
    public async Task SqliteMigrations_ApplyEndToEndFromScratch_AndEnforceFilteredUniquenessAndShipmentRestrict()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<MerchelloDbContext>()
            .UseSqlite(connection, b => b.MigrationsAssembly("Merchello.Core.Sqlite"))
            .Options;

        await using (var migrateDb = new MerchelloDbContext(options))
        {
            // Applies the entire SQLite migration chain including HardenSchemaConstraintsAndIndexes
            await migrateDb.Database.MigrateAsync();
        }

        // 1. Filtered unique index prevents duplicate country-level (RegionCode == null) TaxGroupRate on SQLite
        var taxGroupId = GuidExtensions.NewSequentialGuid;
        await using (var db = new MerchelloDbContext(options))
        {
            db.TaxGroups.Add(new TaxGroup { Id = taxGroupId, Name = "VAT", TaxPercentage = 20m });
            db.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = taxGroupId, CountryCode = "GB", RegionCode = null, TaxPercentage = 20m });
            await db.SaveChangesAsync();
        }

        await using (var db = new MerchelloDbContext(options))
        {
            db.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = taxGroupId, CountryCode = "GB", RegionCode = null, TaxPercentage = 15m });
            await Should.ThrowAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }

        // 2. Filtered unique index prevents duplicate country-level (RegionCode == null) ShippingTaxOverride on SQLite
        await using (var db = new MerchelloDbContext(options))
        {
            db.ShippingTaxOverrides.Add(new ShippingTaxOverride { CountryCode = "US", RegionCode = null, ShippingTaxGroupId = taxGroupId });
            await db.SaveChangesAsync();
        }

        await using (var db = new MerchelloDbContext(options))
        {
            db.ShippingTaxOverrides.Add(new ShippingTaxOverride { CountryCode = "US", RegionCode = null, ShippingTaxGroupId = null });
            await Should.ThrowAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }

        // 3. Warehouse with historical Shipment cannot be deleted (guarded by WarehouseService AND DeleteBehavior.Restrict)
        var warehouseId = GuidExtensions.NewSequentialGuid;
        await using (var db = new MerchelloDbContext(options))
        {
            var customer = new Customer { Email = "ship-restrict@example.com", FirstName = "Test", LastName = "User" };
            var warehouse = new Warehouse { Id = warehouseId, Name = "Historical WH", Code = "HIST-WH" };
            var invoice = new Invoice
            {
                CustomerId = customer.Id,
                InvoiceNumber = "INV-HIST-001",
                CurrencyCode = "USD",
                StoreCurrencyCode = "USD",
                Total = 20m,
                TotalInStoreCurrency = 20m
            };
            var order = new Order
            {
                InvoiceId = invoice.Id,
                WarehouseId = warehouseId,
                ShippingOptionId = GuidExtensions.NewSequentialGuid
            };
            var shipment = new Shipment
            {
                OrderId = order.Id,
                WarehouseId = warehouseId
            };

            db.Customers.Add(customer);
            db.Warehouses.Add(warehouse);
            db.Invoices.Add(invoice);
            db.Orders.Add(order);
            db.Shipments.Add(shipment);
            await db.SaveChangesAsync();
        }

        var scopeProvider = CreateScopeProvider(() => new MerchelloDbContext(options));
        var warehouseService = new WarehouseService(
            scopeProvider,
            new WarehouseFactory(),
            new ShippingOptionFactory(),
            Mock.Of<IProductService>(),
            Mock.Of<IMerchelloNotificationPublisher>(),
            Mock.Of<ILogger<WarehouseService>>());

        var deleteResult = await warehouseService.DeleteWarehouse(warehouseId, force: true, CancellationToken.None);
        deleteResult.Success.ShouldBeFalse();
        deleteResult.Messages.ShouldContain(m =>
            m.Message != null && m.Message.Contains("shipment", StringComparison.OrdinalIgnoreCase));

        // Direct DB delete is also blocked by FK DeleteBehavior.Restrict
        await using (var db = new MerchelloDbContext(options))
        {
            var wh = await db.Warehouses.FirstAsync(w => w.Id == warehouseId);
            db.Warehouses.Remove(wh);
            await Should.ThrowAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }
    }

    [Fact]
    public async Task SqliteMigrations_UpgradeFromPopulatedV1Database_DeduplicatesLegacyRowsAndPreservesData()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<MerchelloDbContext>()
            .UseSqlite(connection, b => b.MigrationsAssembly("Merchello.Core.Sqlite"))
            .Options;

        // Step 1: Migrate ONLY to v1.0.0 Initial schema
        await using (var v1Db = new MerchelloDbContext(options))
        {
            var migrator = v1Db.GetService<IMigrator>();
            await migrator.MigrateAsync("20260220140323_Initial");

            var appliedBefore = (await v1Db.Database.GetAppliedMigrationsAsync()).ToList();
            appliedBefore.ShouldBe(["20260220140323_Initial"]);
            UpgradeDetectionHelper.IsV1ToV2Upgrade(appliedBefore).ShouldBeTrue();
        }

        // Step 2: Populate realistic v1.0.0 rows INCLUDING legacy duplicate provider configs
        // and legacy duplicate country-level (StateOrProvinceCode IS NULL) tax rows
        var storeId = GuidExtensions.NewSequentialGuid.ToString().ToUpperInvariant();
        var customerId = GuidExtensions.NewSequentialGuid.ToString().ToUpperInvariant();
        var taxGroupId = GuidExtensions.NewSequentialGuid.ToString().ToUpperInvariant();
        var olderTaxRateId = GuidExtensions.NewSequentialGuid.ToString().ToUpperInvariant();
        var newerTaxRateId = GuidExtensions.NewSequentialGuid.ToString().ToUpperInvariant();
        var stateTaxRateId = GuidExtensions.NewSequentialGuid.ToString().ToUpperInvariant();
        var olderShippingOverrideId = GuidExtensions.NewSequentialGuid.ToString().ToUpperInvariant();
        var newerShippingOverrideId = GuidExtensions.NewSequentialGuid.ToString().ToUpperInvariant();
        var stateShippingOverrideId = GuidExtensions.NewSequentialGuid.ToString().ToUpperInvariant();
        var dupProviderOldId = GuidExtensions.NewSequentialGuid.ToString().ToUpperInvariant();
        var dupProviderNewId = GuidExtensions.NewSequentialGuid.ToString().ToUpperInvariant();
        var warehouseId = GuidExtensions.NewSequentialGuid.ToString().ToUpperInvariant();
        var invoiceId = GuidExtensions.NewSequentialGuid.ToString().ToUpperInvariant();
        var orderId = GuidExtensions.NewSequentialGuid.ToString().ToUpperInvariant();
        var shipmentId = GuidExtensions.NewSequentialGuid.ToString().ToUpperInvariant();
        var basketId = GuidExtensions.NewSequentialGuid.ToString().ToUpperInvariant();

        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = $$"""
                INSERT INTO "merchelloStores"
                    ("Id", "StoreKey", "InvoiceNumberPrefix", "DisplayPricesIncTax", "ShowStockLevels", "LowStockThreshold",
                     "StoreName", "StoreAddress", "UcpJson", "InvoiceRemindersJson", "PoliciesJson", "CheckoutJson",
                     "AbandonedCheckoutJson", "EmailJson", "DateCreatedUtc", "DateUpdatedUtc")
                VALUES
                    ('{{storeId}}', 'default', 'INV-', 1, 1, 5,
                     'Legacy Store', '1 High St', '{}', '{}', '{}', '{}', '{}', '{}',
                     '2026-02-20 12:00:00', '2026-02-20 12:00:00');

                INSERT INTO "merchelloCustomers"
                    ("Id", "Email", "FirstName", "LastName", "DateCreated", "DateUpdated", "IsFlagged", "AcceptsMarketing", "HasAccountTerms")
                VALUES
                    ('{{customerId}}', 'v1-upgrade@example.com', 'Legacy', 'Customer',
                     '2026-02-20 12:00:00', '2026-02-20 12:00:00', 0, 1, 0);

                INSERT INTO "merchelloProviderConfigurations"
                    ("Id", "ProviderKey", "DisplayName", "IsEnabled", "SortOrder", "CreateDate", "UpdateDate", "ProviderType")
                VALUES
                    ('{{dupProviderOldId}}', 'manual', 'Manual Old', 0, 1, '2026-02-20 12:00:00', '2026-02-20 12:00:00', 'Payment'),
                    ('{{dupProviderNewId}}', 'manual', 'Manual Active', 1, 0, '2026-02-20 12:00:00', '2026-02-21 12:00:00', 'Payment');

                INSERT INTO "merchelloTaxGroups"
                    ("Id", "Name", "TaxPercentage", "DateCreated", "DateUpdated")
                VALUES
                    ('{{taxGroupId}}', 'Standard VAT', '20', '2026-02-20 12:00:00', '2026-02-20 12:00:00');

                INSERT INTO "merchelloTaxGroupRates"
                    ("Id", "TaxGroupId", "CountryCode", "StateOrProvinceCode", "TaxPercentage", "DateCreated", "DateUpdated")
                VALUES
                    ('{{olderTaxRateId}}', '{{taxGroupId}}', 'GB', NULL, '15', '2026-02-20 10:00:00', '2026-02-20 10:00:00'),
                    ('{{newerTaxRateId}}', '{{taxGroupId}}', 'GB', NULL, '20', '2026-02-20 10:00:00', '2026-02-25 10:00:00'),
                    ('{{stateTaxRateId}}', '{{taxGroupId}}', 'US', 'CA', '8.25', '2026-02-20 10:00:00', '2026-02-20 10:00:00');

                INSERT INTO "merchelloShippingTaxOverrides"
                    ("Id", "CountryCode", "StateOrProvinceCode", "ShippingTaxGroupId", "DateCreated", "DateUpdated")
                VALUES
                    ('{{olderShippingOverrideId}}', 'US', NULL, NULL, '2026-02-20 10:00:00', '2026-02-20 10:00:00'),
                    ('{{newerShippingOverrideId}}', 'US', NULL, '{{taxGroupId}}', '2026-02-20 10:00:00', '2026-02-25 10:00:00'),
                    ('{{stateShippingOverrideId}}', 'US', 'CA', NULL, '2026-02-20 10:00:00', '2026-02-20 10:00:00');

                INSERT INTO "merchelloWarehouses"
                    ("Id", "Name", "Code", "Address", "DateCreated", "DateUpdated", "ExtendedData")
                VALUES
                    ('{{warehouseId}}', 'Legacy WH', 'WH-V1', '{}', '2026-02-20 12:00:00', '2026-02-20 12:00:00', '{}');

                INSERT INTO "merchelloInvoices"
                    ("Id", "CustomerId", "InvoiceNumber", "Channel", "Notes", "SubTotal", "CurrencyCode", "CurrencySymbol",
                     "StoreCurrencyCode", "Discount", "AdjustedSubTotal", "Tax", "Total", "DateCreated", "DateUpdated",
                     "IsDeleted", "IsCancelled", "ExtendedData")
                VALUES
                    ('{{invoiceId}}', '{{customerId}}', 'INV-V1-001', 'Web', '[]', '100', 'GBP', '£', 'GBP',
                     '0', '100', '20', '120', '2026-02-20 12:00:00', '2026-02-20 12:00:00', 0, 0, '{}');

                INSERT INTO "merchelloOrders"
                    ("Id", "InvoiceId", "WarehouseId", "ShippingOptionId", "ShippingCost", "Status",
                     "ExtendedData", "FulfilmentRetryCount", "DateCreated", "DateUpdated")
                VALUES
                    ('{{orderId}}', '{{invoiceId}}', '{{warehouseId}}', '{{GuidExtensions.NewSequentialGuid.ToString().ToUpperInvariant()}}',
                     '5', 0, '{}', 0, '2026-02-20 12:00:00', '2026-02-20 12:00:00');

                INSERT INTO "merchelloShipments"
                    ("Id", "OrderId", "LineItems", "Address", "CourierId", "WarehouseId", "TrackingNumber",
                     "ExtendedData", "DateCreated", "Status")
                VALUES
                    ('{{shipmentId}}', '{{orderId}}', '[]', '{}', '{{Guid.Empty.ToString().ToUpperInvariant()}}',
                     '{{warehouseId}}', 'TRACK-V1-123', '{}', '2026-02-20 12:00:00', 1);

                INSERT INTO "merchelloBaskets"
                    ("Id", "CustomerId", "LineItems", "DateCreated", "DateUpdated", "ConcurrencyStamp",
                     "SubTotal", "Discount", "AdjustedSubTotal", "Tax", "IsTaxEstimated", "Total", "Shipping",
                     "BillingAddress", "ShippingAddress")
                VALUES
                    ('{{basketId}}', '{{customerId}}', '[]', '2026-02-20 12:00:00', '2026-02-20 12:00:00', '{{Guid.NewGuid()}}',
                     '50', '0', '50', '10', 0, '60', '0', '{}', '{}');
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        // Step 3: Upgrade all the way through every v2.x migration to latest
        await using (var upgradeDb = new MerchelloDbContext(options))
        {
            await upgradeDb.Database.MigrateAsync();
            (await upgradeDb.Database.GetPendingMigrationsAsync()).ShouldBeEmpty();
        }

        // Step 4: Verify all legacy data survived and duplicates were cleaned up deterministically
        await using (var verifyDb = new MerchelloDbContext(options))
        {
            var store = await verifyDb.MerchelloStores.AsNoTracking().SingleAsync();
            store.StoreName.ShouldBe("Legacy Store");
            store.Mcp.ShouldNotBeNull();
            store.Mcp.Enabled.ShouldBeFalse();

            var customer = await verifyDb.Customers.AsNoTracking().SingleAsync();
            customer.Email.ShouldBe("v1-upgrade@example.com");
            customer.ExtendedData.ShouldNotBeNull();
            customer.IsAnonymized.ShouldBeFalse();

            var gbCountryRates = await verifyDb.TaxGroupRates.AsNoTracking()
                .Where(r => r.CountryCode == "GB" && r.RegionCode == null)
                .ToListAsync();
            gbCountryRates.Count.ShouldBe(1);
            gbCountryRates[0].Id.ShouldBe(Guid.Parse(newerTaxRateId));
            gbCountryRates[0].TaxPercentage.ShouldBe(20m);

            var caRate = await verifyDb.TaxGroupRates.AsNoTracking()
                .SingleAsync(r => r.CountryCode == "US" && r.RegionCode == "CA");
            caRate.TaxPercentage.ShouldBe(8.25m);

            var usCountryOverrides = await verifyDb.ShippingTaxOverrides.AsNoTracking()
                .Where(o => o.CountryCode == "US" && o.RegionCode == null)
                .ToListAsync();
            usCountryOverrides.Count.ShouldBe(1);
            usCountryOverrides[0].Id.ShouldBe(Guid.Parse(newerShippingOverrideId));
            usCountryOverrides[0].ShippingTaxGroupId.ShouldBe(Guid.Parse(taxGroupId));

            var caOverride = await verifyDb.ShippingTaxOverrides.AsNoTracking()
                .SingleAsync(o => o.CountryCode == "US" && o.RegionCode == "CA");
            caOverride.ShippingTaxGroupId.ShouldBeNull();

            var shipment = await verifyDb.Shipments.AsNoTracking().SingleAsync();
            shipment.TrackingNumber.ShouldBe("TRACK-V1-123");

            var basket = await verifyDb.Baskets.AsNoTracking().SingleAsync();
            basket.Total.ShouldBe(60m);

            // Upgraded Warehouse -> Shipment FK now enforces Restrict
            var warehouse = await verifyDb.Warehouses.SingleAsync();
            verifyDb.Warehouses.Remove(warehouse);
            await Should.ThrowAsync<DbUpdateException>(() => verifyDb.SaveChangesAsync());
        }
    }

    private static IEFCoreScopeProvider<MerchelloDbContext> CreateScopeProvider(Func<MerchelloDbContext> dbFactory)
    {
        var providerMock = new Mock<IEFCoreScopeProvider<MerchelloDbContext>>();
        providerMock
            .Setup(p => p.CreateScope(
                It.IsAny<Umbraco.Cms.Core.Scoping.RepositoryCacheMode>(),
                It.IsAny<bool?>()))
            .Returns(() =>
            {
                var scopeMock = new Mock<IEFCoreScope<MerchelloDbContext>>();
                scopeMock
                    .Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<It.IsAnyType>>>()))
                    .Returns(new InvocationFunc(invocation =>
                    {
                        var returnType = invocation.Method.GetGenericArguments()[0];
                        var del = (Delegate)invocation.Arguments[0]!;
                        var helper = typeof(EfCoreAuditRegressionTests)
                            .GetMethod(nameof(InvokeWithFreshContextAsync), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                            .MakeGenericMethod(returnType);
                        return helper.Invoke(null, [dbFactory, del])!;
                    }));
                scopeMock.Setup(s => s.Complete()).Returns(true);
                return scopeMock.Object;
            });

        return providerMock.Object;
    }

    private static async Task<T> InvokeWithFreshContextAsync<T>(
        Func<MerchelloDbContext> dbFactory,
        Func<MerchelloDbContext, Task<T>> action)
    {
        await using var db = dbFactory();
        return await action(db);
    }

    /// <summary>
    /// Wraps a <see cref="SqliteConnection"/> inside a non-SqliteConnection <see cref="DbConnection"/>
    /// subclass, matching Umbraco's <c>SqlitePreferDeferredTransactionsConnection</c> where EF Core
    /// cannot register custom <c>ef_compare</c> / <c>ef_mul</c> / <c>ef_sum</c> SQLite functions.
    /// </summary>
    private sealed class NonSqliteWrapperConnection(SqliteConnection inner) : DbConnection
    {
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ConnectionString
        {
            get => inner.ConnectionString;
            set => inner.ConnectionString = value;
        }

        public override string Database => inner.Database;
        public override string DataSource => inner.DataSource;
        public override string ServerVersion => inner.ServerVersion;
        public override ConnectionState State => inner.State;

        public override void ChangeDatabase(string databaseName) => inner.ChangeDatabase(databaseName);
        public override void Close() => inner.Close();
        public override void Open() => inner.Open();
        public override Task OpenAsync(CancellationToken cancellationToken) => inner.OpenAsync(cancellationToken);

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
            new WrappedDbTransaction(inner.BeginTransaction(isolationLevel), this);

        protected override DbCommand CreateDbCommand() => new WrappedDbCommand(inner.CreateCommand(), this);

        private sealed class WrappedDbTransaction(SqliteTransaction innerTx, NonSqliteWrapperConnection owner) : DbTransaction
        {
            public SqliteTransaction Inner => innerTx;
            public override IsolationLevel IsolationLevel => innerTx.IsolationLevel;
            protected override DbConnection DbConnection => owner;
            public override void Commit() => innerTx.Commit();
            public override void Rollback() => innerTx.Rollback();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    innerTx.Dispose();
                }

                base.Dispose(disposing);
            }
        }

        private sealed class WrappedDbCommand(SqliteCommand innerCommand, NonSqliteWrapperConnection owner) : DbCommand
        {
            [System.Diagnostics.CodeAnalysis.AllowNull]
            public override string CommandText
            {
                get => innerCommand.CommandText;
                set => innerCommand.CommandText = value;
            }

            public override int CommandTimeout
            {
                get => innerCommand.CommandTimeout;
                set => innerCommand.CommandTimeout = value;
            }

            public override CommandType CommandType
            {
                get => innerCommand.CommandType;
                set => innerCommand.CommandType = value;
            }

            public override bool DesignTimeVisible
            {
                get => innerCommand.DesignTimeVisible;
                set => innerCommand.DesignTimeVisible = value;
            }

            public override UpdateRowSource UpdatedRowSource
            {
                get => innerCommand.UpdatedRowSource;
                set => innerCommand.UpdatedRowSource = value;
            }

            protected override DbConnection? DbConnection
            {
                get => owner;
                set { }
            }

            protected override DbParameterCollection DbParameterCollection => innerCommand.Parameters;

            protected override DbTransaction? DbTransaction
            {
                get => _transaction;
                set
                {
                    _transaction = value;
                    innerCommand.Transaction = value is WrappedDbTransaction wrapped
                        ? wrapped.Inner
                        : value as SqliteTransaction;
                }
            }

            private DbTransaction? _transaction;

            public override void Cancel() => innerCommand.Cancel();
            public override int ExecuteNonQuery() => innerCommand.ExecuteNonQuery();
            public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken) => innerCommand.ExecuteNonQueryAsync(cancellationToken);
            public override object? ExecuteScalar() => innerCommand.ExecuteScalar();
            public override Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken) => innerCommand.ExecuteScalarAsync(cancellationToken);
            public override void Prepare() => innerCommand.Prepare();
            protected override DbParameter CreateDbParameter() => innerCommand.CreateParameter();
            protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => innerCommand.ExecuteReader(behavior);
            protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken) =>
                await innerCommand.ExecuteReaderAsync(behavior, cancellationToken);

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    innerCommand.Dispose();
                }

                base.Dispose(disposing);
            }
        }
    }
}
