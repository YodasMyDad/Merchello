using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.SqlServer;

/// <summary>
/// The list queries behind the Backoffice and the storefront, run by SQL Server. Every sort and filter is executed,
/// because a query that EF Core cannot translate, or that SQL Server rejects, only fails when it runs.
/// </summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class SqlServerQueryTests(SqlServerFixture fixture)
{
    [SqlServerFact]
    public async Task Invoices_PageInOrder_ForEverySort()
    {
        var services = fixture.ResetServices();
        var data = services.CreateDataBuilder();
        decimal[] totals = [100m, 99.99m, 1000m, 9.5m, 20m];
        foreach (var total in totals)
        {
            data.CreateInvoice(total: total);
        }

        await data.SaveChangesAsync();
        var service = services.GetService<IInvoiceService>();

        foreach (var orderBy in Enum.GetValues<InvoiceOrderBy>())
        {
            var paged = new List<Guid>();
            for (var page = 1; page <= 3; page++)
            {
                var result = await service.QueryInvoices(new InvoiceQueryParameters { OrderBy = orderBy, CurrentPage = page, AmountPerPage = 2 });
                result.TotalItems.ShouldBe(totals.Length, orderBy.ToString());
                paged.AddRange(result.Items.Select(x => x.Id));
            }

            paged.Distinct().Count().ShouldBe(totals.Length, $"{orderBy} repeated or lost an invoice between pages");
        }

        // As text, 9.5 and 99.99 would sort after 1000.
        var byTotal = await service.QueryInvoices(new InvoiceQueryParameters { OrderBy = InvoiceOrderBy.TotalDesc });
        byTotal.Items.Select(x => x.Total).ShouldBe(totals.OrderDescending());
    }

    [SqlServerFact]
    public async Task Invoices_AreFilteredByPaymentCustomerSearchAndDate()
    {
        var services = fixture.ResetServices();
        var data = services.CreateDataBuilder();
        var customer = data.CreateCustomer("under_score@example.com");
        var paid = data.CreateInvoice(total: 50m, customer: customer);
        data.CreatePayment(paid);
        var unpaid = data.CreateInvoice(customerEmail: "underXscore@example.com", total: 60m);
        await data.SaveChangesAsync();
        var service = services.GetService<IInvoiceService>();

        (await QueryAsync(new() { PaymentStatusFilter = InvoicePaymentStatusFilter.Paid })).ShouldBe([paid.Id]);
        (await QueryAsync(new() { PaymentStatusFilter = InvoicePaymentStatusFilter.Unpaid })).ShouldBe([unpaid.Id]);
        (await QueryAsync(new() { CustomerId = customer.Id })).ShouldBe([paid.Id]);
        (await QueryAsync(new() { Search = paid.InvoiceNumber })).ShouldBe([paid.Id]);
        // The underscore is a LIKE wildcard, so it must be escaped.
        (await QueryAsync(new() { Search = "under_score" })).ShouldBe([paid.Id]);
        (await QueryAsync(new() { DateFrom = DateTime.UtcNow.AddDays(1) })).ShouldBeEmpty();
        (await QueryAsync(new() { DateFrom = DateTime.UtcNow.AddDays(-1), DateTo = DateTime.UtcNow.AddDays(1) })).Count.ShouldBe(2);
        foreach (var fulfillment in Enum.GetValues<InvoiceFulfillmentStatusFilter>())
        {
            await QueryAsync(new() { FulfillmentStatusFilter = fulfillment, CancellationStatusFilter = InvoiceCancellationStatusFilter.Active, CurrencyCode = "GBP", Tag = "vip" });
        }

        async Task<List<Guid>> QueryAsync(InvoiceQueryParameters parameters)
            => [.. (await service.QueryInvoices(parameters)).Items.Select(x => x.Id)];
    }

    [SqlServerFact]
    public async Task Products_PageInOrder_ForEverySort()
    {
        var services = fixture.ResetServices();
        var data = services.CreateDataBuilder();
        decimal[] prices = [10m, 9.99m, 100m, 1000.01m, 2.5m];
        var root = data.CreateProductRoot();
        foreach (var price in prices)
        {
            data.CreateProduct($"Product {price}", data.CreateProductRoot($"Root {price}", root.TaxGroup, root.ProductType), price);
        }

        await data.SaveChangesAsync();
        var service = services.GetService<IProductService>();

        foreach (var orderBy in Enum.GetValues<ProductOrderBy>())
        {
            var paged = new List<Guid>();
            for (var page = 1; page <= 3; page++)
            {
                var result = await service.QueryProducts(new ProductQueryParameters { OrderBy = orderBy, CurrentPage = page, AmountPerPage = 2 });
                result.TotalItems.ShouldBe(prices.Length, orderBy.ToString());
                paged.AddRange(result.Items.Select(x => x.Id));
            }

            paged.Distinct().Count().ShouldBe(prices.Length, $"{orderBy} repeated or lost a product between pages");
        }

        var byPrice = await service.QueryProducts(new ProductQueryParameters { OrderBy = ProductOrderBy.PriceAsc });
        byPrice.Items.Select(x => x.Price).ShouldBe(prices.Order());
        byPrice = await service.QueryProducts(new ProductQueryParameters { OrderBy = ProductOrderBy.PriceDesc });
        byPrice.Items.Select(x => x.Price).ShouldBe(prices.OrderDescending());
    }

    [SqlServerFact]
    public async Task Products_AreFilteredByPriceStockAndSearch()
    {
        var services = fixture.ResetServices();
        var data = services.CreateDataBuilder();
        var warehouse = data.CreateWarehouse();
        var root = data.CreateProductRoot("Mugs");
        var cheap = AddProduct("Cheap 100% cotton", 9.99m, stock: 50);
        var middle = AddProduct("Middle", 10m, stock: 2);
        var dear = AddProduct("Dear", 100m, stock: 0);
        await data.SaveChangesAsync();
        var service = services.GetService<IProductService>();

        // Limits are inclusive. As text, 100 would fall between 10 and 99.
        (await QueryAsync(new() { MinPrice = 10m, MaxPrice = 99m })).ShouldBe([middle.Id]);
        (await QueryAsync(new() { MaxPrice = 9.99m })).ShouldBe([cheap.Id]);
        (await QueryAsync(new() { MinPrice = 10.01m })).ShouldBe([dear.Id]);
        (await QueryAsync(new() { StockStatusFilter = ProductStockStatusFilter.InStock })).ShouldContain(cheap.Id);
        (await QueryAsync(new() { StockStatusFilter = ProductStockStatusFilter.LowStock })).ShouldBe([middle.Id]);
        (await QueryAsync(new() { StockStatusFilter = ProductStockStatusFilter.OutOfStock })).ShouldBe([dear.Id]);
        (await QueryAsync(new() { Search = "Mugs", WarehouseId = warehouse.Id })).Count.ShouldBe(3);

        var summary = await service.QueryProductsSummary(new ProductQueryParameters { MinPrice = 10m, MaxPrice = 99m });
        summary.TotalItems.ShouldBe(1);

        Product AddProduct(string name, decimal price, int stock)
        {
            var productRoot = data.CreateProductRoot($"Mugs {name}", root.TaxGroup, root.ProductType);
            data.AddWarehouseToProductRoot(productRoot, warehouse);
            var product = data.CreateProduct(name, productRoot, price);
            data.CreateProductWarehouse(product, warehouse, stock: stock, trackStock: true);
            return product;
        }

        async Task<List<Guid>> QueryAsync(ProductQueryParameters parameters)
            => [.. (await service.QueryProducts(parameters)).Items.Select(x => x.Id)];
    }

    [SqlServerFact]
    public async Task Customers_PageInOrder_ForEverySort_AndAreFiltered()
    {
        var services = fixture.ResetServices();
        var data = services.CreateDataBuilder();
        decimal[] spend = [5m, 1000m, 90m];
        foreach (var total in spend)
        {
            var customer = data.CreateCustomer($"spend{total:0}@example.com", lastName: $"Spend{total:0}");
            data.CreatePayment(data.CreateInvoice(total: total, customer: customer));
        }

        await data.SaveChangesAsync();
        var service = services.GetService<ICustomerService>();

        foreach (var sortBy in new[] { "dateCreated", "name", "email", "orders", "totalSpend", "lastOrderDate" })
        {
            foreach (var sortDir in new[] { "asc", "desc" })
            {
                var paged = new List<Guid>();
                for (var page = 1; page <= 2; page++)
                {
                    var result = await service.GetPagedAsync(new CustomerQueryParameters { SortBy = sortBy, SortDir = sortDir, Page = page, PageSize = 2 });
                    result.TotalItems.ShouldBe(spend.Length, sortBy);
                    paged.AddRange(result.Items.Select(x => x.Id));
                }

                paged.Distinct().Count().ShouldBe(spend.Length, $"{sortBy} {sortDir} repeated or lost a customer between pages");
            }
        }

        var bySpend = await service.GetPagedAsync(new CustomerQueryParameters { SortBy = "totalSpend", SortDir = "desc" });
        bySpend.Items.Select(x => x.LastName).ShouldBe(["Spend1000", "Spend90", "Spend5"]);
        (await service.GetPagedAsync(new CustomerQueryParameters { Search = "spend90" })).TotalItems.ShouldBe(1);
        (await service.GetPagedAsync(new CustomerQueryParameters { IsFlagged = false, TaxExempt = false, HasAccountTerms = false, HasMemberAccount = false }))
            .TotalItems.ShouldBe(spend.Length);
    }
}
