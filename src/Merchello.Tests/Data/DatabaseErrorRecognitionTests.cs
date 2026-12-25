using System.Reflection;
using Merchello.Core.Accounting.Services;
using Merchello.Core.BackInStock.Services;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Customers.Services;
using Merchello.Core.Discounts.Services;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Products.Services;
using Merchello.Core.Returns.Services;
using Merchello.Core.Reviews.Services;
using Merchello.Core.Settings.Services;
using Merchello.Core.Shared.Services;
using Merchello.Core.Subscriptions.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Data;

/// <summary>
/// Services and jobs recognise a database error by its text or number, which differs per database. Each check gets the
/// real error of the database under test. CI runs this class on SQLite and on SQL Server.
/// </summary>
[Collection("Integration Tests")]
public class DatabaseErrorRecognitionTests(ServiceTestFixture fixture)
{
    [Fact]
    public async Task Every_check_for_a_missing_table_recognises_it()
    {
        await using var db = fixture.CreateDbContext();
        var missingTable = await Should.ThrowAsync<Exception>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM merchelloNoSuchTable"));
        var missingColumn = await Should.ThrowAsync<Exception>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM merchelloBaskets WHERE NoSuchColumn = 1"));
        var checks = typeof(StartupStepGuard).Assembly.GetTypes()
            .SelectMany(x => x.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Where(x => x.Name.StartsWith("IsDatabaseNotReady", StringComparison.Ordinal) || x.Name.StartsWith("IsMissingTable", StringComparison.Ordinal))
            .ToList();

        checks.ShouldContain(x => x.DeclaringType == typeof(StartupStepGuard));
        checks.Count.ShouldBeGreaterThan(20);
        checks.Where(x => !Recognises(x, missingTable)).Select(x => x.DeclaringType!.Name).ShouldBeEmpty();
        checks.Where(x => Recognises(x, missingColumn)).Select(x => x.DeclaringType!.Name).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(typeof(InvoiceService), "IsInvoiceNumberUniqueViolation", "IX_merchelloInvoices_InvoiceNumber_Global")]
    [InlineData(typeof(SubscriptionService), "IsInvoiceNumberUniqueViolation", "IX_merchelloInvoices_InvoiceNumber_Global")]
    [InlineData(typeof(SubscriptionService), "IsUniqueConstraintViolation", "IX_merchelloSubscriptionInvoices_SubscriptionId_ProviderInvoiceId")]
    [InlineData(typeof(BackInStockService), "IsUniqueConstraintViolation", "IX_merchelloBackInStockSubscriptions_Product_Email_Global")]
    [InlineData(typeof(AbandonedCheckoutService), "IsUniqueConstraintViolation", "IX_merchelloAbandonedCheckouts_BasketId")]
    [InlineData(typeof(CustomerService), "IsUniqueConstraintViolation", "IX_merchelloCustomers_Email")]
    [InlineData(typeof(CustomerService), "IsMemberKeyUniqueViolation", "IX_merchelloCustomers_MemberKey")]
    [InlineData(typeof(CustomerSegmentService), "IsUniqueConstraintViolation", "IX_merchelloCustomerSegmentMembers_SegmentId_CustomerId")]
    [InlineData(typeof(DiscountService), "IsUniqueConstraintViolation", "IX_merchelloDiscounts_Code_Global")]
    [InlineData(typeof(FulfilmentService), "IsProviderShipmentUniqueConstraintViolation", "IX_merchelloShipments_OrderId_ProviderShipmentId")]
    [InlineData(typeof(FulfilmentService), "IsDuplicateWebhookInsertException", "IX_merchelloFulfilmentWebhookLogs_ProviderConfigurationId_MessageId")]
    [InlineData(typeof(ProductCatalogOpsService), "IsProductTagUniqueConstraintViolation", "IX_merchelloProductTags_NormalizedName")]
    [InlineData(typeof(ProductCollectionService), "IsSlugUniqueConstraintViolation", "IX_merchelloProductCollections_Slug")]
    [InlineData(typeof(ReturnService), "IsRmaNumberUniqueViolation", "IX_merchelloReturns_RmaNumber_Global")]
    [InlineData(typeof(ReviewService), "IsCustomerReviewUniqueConstraintViolation", "IX_merchelloProductReviews_ProductRootId_CustomerId_Global")]
    [InlineData(typeof(MerchelloStoreSettingsService), "IsUniqueConstraintViolation", "IX_merchelloStores_StoreKey")]
    public async Task Duplicate_value_is_recognised(Type service, string check, string index)
    {
        await using var db = fixture.CreateDbContext();
        var unique = db.Model.GetRelationalModel().Tables.SelectMany(x => x.Indexes).Single(x => x.Name == index && x.IsUnique);

        // Only the duplicate may fail, not a missing parent row. The rollback also puts the foreign keys back. SQLite needs
        // nothing: it finds the duplicate first.
        await using var transaction = await db.Database.BeginTransactionAsync();
        if (db.Database.IsSqlServer())
        {
#pragma warning disable EF1002 // The table name comes from EF metadata
            await db.Database.ExecuteSqlRawAsync($"ALTER TABLE {unique.Table.Name} NOCHECK CONSTRAINT ALL");
#pragma warning restore EF1002
        }

        var error = await InsertAsync(db, unique.Table, rows: 2, sameValue: unique.Columns);

        Recognises(GetCheck(service, check), error).ShouldBeTrue(error.InnerException!.Message);
    }

    [Theory]
    [InlineData(typeof(CustomerService))]
    [InlineData(typeof(CustomerSegmentService))]
    public async Task Missing_parent_row_is_recognised(Type service)
    {
        await using var db = fixture.CreateDbContext();
        var members = db.Model.GetRelationalModel().Tables.Single(x => x.Name == "merchelloCustomerSegmentMembers");

        var error = await InsertAsync(db, members, rows: 1, sameValue: []);

        Recognises(GetCheck(service, "IsForeignKeyViolation"), error).ShouldBeTrue(error.InnerException!.Message);
        Recognises(GetCheck(service, "IsUniqueConstraintViolation"), error).ShouldBeFalse(error.InnerException!.Message);
    }

    /// <summary>Inserts rows that have a value in every required column, and returns the error as EF Core reports it.</summary>
    private static async Task<DbUpdateException> InsertAsync(DbContext db, ITable table, int rows, IReadOnlyList<IColumn> sameValue)
    {
        var columns = table.Columns.Where(x => !x.IsNullable || sameValue.Contains(x)).ToList();
        List<object> values = [];
        var tuples = Enumerable.Range(1, rows).Select(row => "(" + string.Join(", ", columns.Select(column =>
        {
            values.Add(CreateValue(column.ProviderClrType, sameValue.Contains(column) ? 0 : row));
            return $"{{{values.Count - 1}}}";
        })) + ")").ToList();
        var sql = $"INSERT INTO {table.Name} ({string.Join(", ", columns.Select(x => $"\"{x.Name}\""))}) VALUES {string.Join(", ", tuples)}";

        var error = await Should.ThrowAsync<Exception>(() => db.Database.ExecuteSqlRawAsync(sql, values));
        return new DbUpdateException("An error occurred while saving the entity changes. See the inner exception for details.", error);
    }

    private static object CreateValue(Type type, int seed) => type switch
    {
        _ when type == typeof(string) => seed.ToString(),
        _ when type == typeof(Guid) => new Guid(seed + 1, 0, 0, new byte[8]),
        _ when type == typeof(DateTime) => DateTime.UnixEpoch,
        _ when type == typeof(DateTimeOffset) => DateTimeOffset.UnixEpoch,
        _ when type == typeof(byte[]) => new[] { (byte)seed },
        _ => Activator.CreateInstance(type)!
    };

    private static MethodInfo GetCheck(Type service, string name) =>
        service.GetMethod(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).ShouldNotBeNull();

    private static bool Recognises(MethodInfo check, Exception error) => (bool)check.Invoke(null, [error])!;
}
