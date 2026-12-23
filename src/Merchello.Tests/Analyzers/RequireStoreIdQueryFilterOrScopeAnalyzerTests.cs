using Merchello.ArchitectureAnalyzers.Analyzers;
using Merchello.Tests.Analyzers.Infrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Analyzers;

public sealed class RequireStoreIdQueryFilterOrScopeAnalyzerTests
{
    [Theory]
    [InlineData("public Task<List<Invoice>> GetRecentAsync() => db.Invoices.OrderBy(x => x.DateCreated).ToListAsync();")]
    [InlineData("private Task<List<Invoice>> LoadAsync() => db.Invoices.Where(x => !x.IsDeleted).ToListAsync();")]
    [InlineData("internal Task<Invoice?> FindNewestAsync() => db.Invoices.OrderByDescending(x => x.DateCreated).FirstOrDefaultAsync();")]
    [InlineData("public Task<int> CountUnpaidAsync() => db.Invoices.CountAsync(x => !x.IsCancelled);")]
    [InlineData("public Task<decimal> GetTurnoverAsync() => db.Invoices.SumAsync(x => x.Total);")]
    [InlineData("public Task<bool> HasSoldAnythingAsync() => db.Invoices.AnyAsync();")]
    [InlineData("public Task<List<Order>> GetOpenOrdersAsync() => db.Orders.ToListAsync();")]
    [InlineData("public Task<List<Payment>> GetFailedAsync() => db.Payments.Where(x => !x.PaymentSuccess).ToListAsync();")]
    [InlineData("public Task<List<LineItem>> GetTopLinesAsync() => db.Set<LineItem>().Take(10).ToListAsync();")]
    [InlineData("""[CrossStoreQuery("")] public Task<List<Invoice>> GetRecentAsync() => db.Invoices.ToListAsync();""")]
    [InlineData("""[CrossStoreQuery("  ")] public Task<List<Invoice>> GetRecentAsync() => db.Invoices.ToListAsync();""")]
    [InlineData("public async Task<List<Invoice>> ExportAsync() { var query = db.Invoices.AsNoTracking(); return await query.ToListAsync(); }")]
    // Not a key the caller holds: null, a constant, another column, an ordering, or a key that is optional.
    [InlineData("public Task<List<Invoice>> FindGuestInvoicesAsync() => db.Invoices.Where(x => x.CustomerId == null).ToListAsync();")]
    [InlineData("public Task<List<Invoice>> FindUnassignedAsync() => db.Invoices.Where(x => x.CustomerId == Guid.Empty).ToListAsync();")]
    [InlineData("public Task<List<Payment>> FindRootPaymentsAsync() => db.Payments.Where(x => x.ParentPaymentId == null).ToListAsync();")]
    [InlineData("public Task<int> CountGuestsAsync() => db.Invoices.CountAsync(x => x.CustomerId == null);")]
    [InlineData("public Task<List<Order>> FindSelfAsync() => db.Orders.Where(x => x.Id == x.InvoiceId).ToListAsync();")]
    [InlineData("public Task<List<Invoice>> GetPinnedFirstAsync(Guid id) => db.Invoices.OrderByDescending(x => x.Id == id).ToListAsync();")]
    [InlineData("public Task<List<Invoice>> FindAsync(Guid? customerId) => db.Invoices.Where(x => customerId == null || x.CustomerId == customerId).ToListAsync();")]
    [InlineData("public Task<List<Invoice>> FindAsync(Guid? customerId) { var query = db.Invoices.AsQueryable(); if (customerId.HasValue) { query = query.Where(x => x.CustomerId == customerId); } return query.ToListAsync(); }")]
    // A search in the text of a key column: a short term matches every row.
    [InlineData("public Task<List<Invoice>> FindAsync(string term) => db.Invoices.Where(x => x.BillingAddress.Email!.Contains(term)).ToListAsync();")]
    [InlineData("public Task<List<Invoice>> FindAsync(string term) => db.Invoices.Where(x => x.BillingAddress.Email!.ToLower().Contains(term)).ToListAsync();")]
    [InlineData("public Task<List<Invoice>> FindAsync(string term) => db.Invoices.Where(x => x.BillingAddress.Email!.StartsWith(term)).ToListAsync();")]
    [InlineData("public Task<List<Invoice>> FindAsync(string term) => db.Invoices.Where(x => EF.Functions.Like(x.BillingAddress.Email!, term)).ToListAsync();")]
    [InlineData("public Task<List<Invoice>> FindAsync(string text) => db.Invoices.Where(x => text.Contains(x.BillingAddress.Email!)).ToListAsync();")]
    // The restricted branch of a store check, and rows inside a result object.
    [InlineData("public async Task<List<Invoice>> GetAsync(StoreScopeFilter scope) { if (scope.IsUnrestrictedAllStores == false) { return await db.Invoices.ToListAsync(); } return []; }")]
    [InlineData("public async Task<List<Invoice>> GetAsync(StoreScopeFilter scope, bool all) { if (all || scope.IsUnrestrictedAllStores) { return await db.Invoices.ToListAsync(); } return []; }")]
    [InlineData("public async Task<CrudResult<List<Invoice>>> ExportAsync() => new() { ResultObject = await db.Invoices.ToListAsync() };")]
    // The name promises a list, so a key is not enough.
    [InlineData("public Task<List<Invoice>> QueryInvoicesAsync(Guid customerId) => db.Invoices.Where(x => x.CustomerId == customerId).ToListAsync();")]
    [InlineData("public Task<List<Payment>> GetAllPaymentsAsync(Guid id) => db.Payments.Where(x => x.InvoiceId == id).ToListAsync();")]
    public async Task Query_that_hands_rows_of_every_store_to_its_caller_is_reported(string method)
    {
        (await AnalyzeAsync(method)).ShouldHaveSingleItem().ShouldContain("SampleService");
    }

    [Theory]
    [InlineData("public Task<List<Invoice>> GetRecentAsync() => db.Invoices.ApplyStoreScope(storeContext, x => x.StoreId).ToListAsync();")]
    [InlineData("public Task<List<Invoice>> GetForAsync(Guid storeId) => db.Invoices.Where(x => x.StoreId == storeId).ToListAsync();")]
    [InlineData("public Task<Invoice?> FindAsync(Guid id) => db.Invoices.FirstOrDefaultAsync(x => x.Id == id);")]
    [InlineData("public Task<List<Payment>> GetPaymentsAsync(List<Guid> ids) => db.Payments.Where(x => ids.Contains(x.InvoiceId)).ToListAsync();")]
    [InlineData("public Task<bool> ExistsAsync(string number) => db.Invoices.AnyAsync(x => x.InvoiceNumber == number);")]
    [InlineData("public async Task<int> CleanUpAsync() { var old = await db.Invoices.Where(x => x.IsDeleted).ToListAsync(); return old.Count; }")]
    [InlineData("public async Task CloseAsync() { foreach (var x in await db.Invoices.ToListAsync()) { x.IsCancelled = true; } }")]
    [InlineData("public Task<List<ProductCollection>> GetSharedAsync() => db.ProductCollections.ToListAsync();")]
    [InlineData("public async Task<List<Invoice>> GetAsync(StoreScopeFilter scope) { if (scope.IsUnrestrictedAllStores) { return await db.Invoices.ToListAsync(); } return []; }")]
    [InlineData("public async Task<List<Invoice>> GetAsync(StoreScopeFilter? scope) { if (scope == null || scope.Value.IsUnrestrictedAllStores) { return await db.Invoices.ToListAsync(); } return []; }")]
    [InlineData("public Task<List<AbandonedCheckout>> FindAsync(Guid id, string email) => db.AbandonedCheckouts.Where(x => x.CustomerId == id || (x.CustomerId == null && x.Email != null && x.Email.ToLower() == email)).ToListAsync();")]
    [InlineData("public async Task<CrudResult<bool>> CloseAllAsync() { foreach (var x in await db.Invoices.ToListAsync()) { x.IsCancelled = true; } return new() { ResultObject = true }; }")]
    [InlineData("""[CrossStoreQuery("A job handles every store.")] public Task<List<Invoice>> GetRecentAsync() => db.Invoices.ToListAsync();""")]
    public async Task Narrowed_shared_and_maintenance_queries_are_allowed(string method)
    {
        (await AnalyzeAsync(method)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Invoices")]
    [InlineData("Orders")]
    [InlineData("Payments")]
    [InlineData("Shipments")]
    [InlineData("LineItems")]
    [InlineData("ReturnLineItems")]
    [InlineData("GiftCardTransactions")]
    [InlineData("SubscriptionInvoices")]
    [InlineData("DiscountUsages")]
    [InlineData("OutboundDeliveries")]
    [InlineData("DownloadLinks")]
    [InlineData("AbandonedCheckouts")]
    [InlineData("Discounts")]
    [InlineData("UpsellRules")]
    [InlineData("Markets")]
    [InlineData("PriceLists")]
    [InlineData("EmailConfigurations")]
    [InlineData("WebhookSubscriptions")]
    [InlineData("DraftOrders")]
    [InlineData("GiftCards")]
    [InlineData("Subscriptions")]
    [InlineData("ProductFeeds")]
    [InlineData("McpActionProposals")]
    [InlineData("DataSyncSessions")]
    [InlineData("DataSyncRuns")]
    [InlineData("ProductSyncRuns")]
    [InlineData("ProtocolSessions")]
    public async Task Entities_of_a_store_are_recognised_from_the_model(string table)
    {
        (await AnalyzeAsync($"public async Task<object> GetAsync() => await db.{table}.ToListAsync();"))
            .ShouldHaveSingleItem().ShouldContain($"'{table}'");
    }

    private static Task<IReadOnlyList<string>> AnalyzeAsync(string method) =>
        ProductCodeAnalyzer.GetMessagesAsync(new RequireStoreIdQueryFilterOrScopeAnalyzer(), $$"""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading.Tasks;
            using Merchello.Core.Accounting.Models;
            using Merchello.Core.Checkout.Models;
            using Merchello.Core.Data;
            using Merchello.Core.Payments.Models;
            using Merchello.Core.Products.Models;
            using Merchello.Core.Settings.Extensions;
            using Merchello.Core.Settings.Models;
            using Merchello.Core.Settings.Services.Interfaces;
            using Merchello.Core.Shared.Models;
            using Microsoft.EntityFrameworkCore;

            namespace Sample;

            [AttributeUsage(AttributeTargets.Method)]
            public sealed class CrossStoreQueryAttribute(string reason) : Attribute { public string Reason => reason; }

            public sealed class SampleService(MerchelloDbContext db, IStoreContext storeContext)
            {
                public Guid CurrentStoreId => storeContext.CurrentStoreId;

                {{method}}
            }
            """);
}
