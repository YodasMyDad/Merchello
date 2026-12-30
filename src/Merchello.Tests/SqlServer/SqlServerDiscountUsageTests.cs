using Merchello.Core.Accounting.Models;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Merchello.Tests.SqlServer;

/// <summary>The usage of a discount code is counted by several servers at once.</summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class SqlServerDiscountUsageTests(SqlServerFixture server)
{
    private readonly ServiceTestFixture _fixture = server.ResetServices();

    /// <summary>SQLite has one writer for the whole database, so there is nothing to hold.</summary>
    [SqlServerFact]
    public async Task TryStageUsageInDbContextAsync_HoldsTheParentDiscountRow()
    {
        await using var stageDb = _fixture.CreateDbContext();
        var discount = (await _fixture.GetService<IDiscountService>().CreateAsync(new CreateDiscountParameters
        {
            Name = "Held", Category = DiscountCategory.AmountOffOrder, Method = DiscountMethod.Code, Code = "HELD-1",
            ValueType = DiscountValueType.FixedAmount, Value = 5m, StartsAt = DateTime.UtcNow.AddMinutes(-5), TotalUsageLimit = 1
        })).ResultObject!;
        var data = _fixture.CreateDataBuilder();
        var customer = data.CreateCustomer("held@example.com");
        var invoice = data.CreateInvoice(customer: customer);
        await data.SaveChangesAsync();
        await using var otherDb = _fixture.CreateDbContext();
        Task<int> LockNowAsync() => otherDb.Database.ExecuteSqlAsync(
            $"SET LOCK_TIMEOUT 0; UPDATE merchelloDiscounts SET Name = Name WHERE Id = {discount.Id}");

        await using (var transaction = await stageDb.Database.BeginTransactionAsync())
        {
            (await DiscountService.TryStageUsageInDbContextAsync(
                stageDb, discount.Id, invoice.Id, customer.Id, customer.Email, amount: 5m, totalUsageLimit: 1, perCustomerLimit: null,
                excludedInvoiceIds: null, NullLogger.Instance, CancellationToken.None)).ShouldBeTrue();

            // 1222: lock request time out
            (await Should.ThrowAsync<Microsoft.Data.SqlClient.SqlException>(LockNowAsync)).Number.ShouldBe(1222);
            await transaction.RollbackAsync();
        }

        (await LockNowAsync()).ShouldBe(1);
    }
}
