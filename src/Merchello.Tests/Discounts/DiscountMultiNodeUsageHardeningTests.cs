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

namespace Merchello.Tests.Discounts;

[Collection("Integration Tests")]
public class DiscountMultiNodeUsageHardeningTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IDiscountService _discountService;

    public DiscountMultiNodeUsageHardeningTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _discountService = fixture.GetService<IDiscountService>();
    }

    [Fact]
    public async Task TryRecordUsageAsync_EnforcesTotalAndPerCustomerLimits_AndRejectsDuplicateInvoiceUsage()
    {
        var created = await _discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "Limited Promo",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            Code = "LIMIT-2-PER-1",
            ValueType = DiscountValueType.FixedAmount,
            Value = 10m,
            StartsAt = DateTime.UtcNow.AddMinutes(-5),
            TotalUsageLimit = 2,
            PerCustomerUsageLimit = 1
        });
        created.Success.ShouldBeTrue();
        var discount = created.ResultObject!;

        var data = _fixture.CreateDataBuilder();
        var customerA = data.CreateCustomer("alice.limit@example.com");
        var customerB = data.CreateCustomer("bob.limit@example.com");
        var customerC = data.CreateCustomer("charlie.limit@example.com");

        var invoiceA1 = data.CreateInvoice(customer: customerA);
        var invoiceA2 = data.CreateInvoice(customer: customerA);
        var invoiceAGuest = data.CreateInvoice(customer: customerA);
        var invoiceB1 = data.CreateInvoice(customer: customerB);
        var invoiceC1 = data.CreateInvoice(customer: customerC);
        await data.SaveChangesAsync();

        // 1. Customer A first use succeeds
        var first = await _discountService.TryRecordUsageAsync(
            discount.Id, invoiceA1.Id, customerA.Id, 10m, totalUsageLimit: 2, perCustomerLimit: 1);
        first.ShouldBeTrue();

        // 2. Duplicate on same invoice rejected
        var duplicate = await _discountService.TryRecordUsageAsync(
            discount.Id, invoiceA1.Id, customerA.Id, 10m, totalUsageLimit: 2, perCustomerLimit: 1);
        duplicate.ShouldBeFalse();

        // 3. Customer A second invoice rejected by per-customer limit
        var secondForA = await _discountService.TryRecordUsageAsync(
            discount.Id, invoiceA2.Id, customerA.Id, 10m, totalUsageLimit: 2, perCustomerLimit: 1);
        secondForA.ShouldBeFalse();

        // 4. Null customerId with same billing email still rejected by per-customer email check
        var guestSameEmail = await _discountService.TryRecordUsageAsync(
            discount.Id, invoiceAGuest.Id, customerId: null, 10m, totalUsageLimit: 2, perCustomerLimit: 1);
        guestSameEmail.ShouldBeFalse();

        // 5. Customer B succeeds (total count = 2)
        var firstForB = await _discountService.TryRecordUsageAsync(
            discount.Id, invoiceB1.Id, customerB.Id, 10m, totalUsageLimit: 2, perCustomerLimit: 1);
        firstForB.ShouldBeTrue();

        // 6. Customer C rejected by total usage limit = 2
        var firstForC = await _discountService.TryRecordUsageAsync(
            discount.Id, invoiceC1.Id, customerC.Id, 10m, totalUsageLimit: 2, perCustomerLimit: 1);
        firstForC.ShouldBeFalse();

        await using var verifyDb = _fixture.CreateDbContext();
        var persistedCount = await verifyDb.DiscountUsages
            .AsNoTracking()
            .CountAsync(u => u.DiscountId == discount.Id);
        persistedCount.ShouldBe(2);
    }

    [Fact]
    public async Task VerifyUsageWithinLimitsOrRollbackInContextAsync_SimulatedMultiNodeRaceOnTotalLimit_RollsBackExcessRowOnly()
    {
        var created = await _discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "Single Use Multi-Node",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            Code = "SINGLE-NODE-RACE",
            ValueType = DiscountValueType.FixedAmount,
            Value = 15m,
            StartsAt = DateTime.UtcNow.AddMinutes(-5),
            TotalUsageLimit = 1
        });
        created.Success.ShouldBeTrue();
        var discount = created.ResultObject!;

        var data = _fixture.CreateDataBuilder();
        var customer1 = data.CreateCustomer("node1@example.com");
        var customer2 = data.CreateCustomer("node2@example.com");
        var invoice1 = data.CreateInvoice(customer: customer1);
        var invoice2 = data.CreateInvoice(customer: customer2);
        await data.SaveChangesAsync();

        // Simulate two web nodes committing concurrent DiscountUsage rows for a TotalUsageLimit = 1 discount
        var t0 = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);
        var winnerUsage = new DiscountUsage
        {
            Id = Guid.NewGuid(),
            DiscountId = discount.Id,
            InvoiceId = invoice1.Id,
            CustomerId = customer1.Id,
            Amount = 15m,
            DateCreated = t0
        };
        var loserUsage = new DiscountUsage
        {
            Id = Guid.NewGuid(),
            DiscountId = discount.Id,
            InvoiceId = invoice2.Id,
            CustomerId = customer2.Id,
            Amount = 15m,
            DateCreated = t0.AddMilliseconds(5)
        };

        await using (var seedDb = _fixture.CreateDbContext())
        {
            seedDb.DiscountUsages.AddRange(winnerUsage, loserUsage);
            await seedDb.SaveChangesAsync();
        }

        // Deterministic rank check: earlier row wins, later row rolls back ONLY its own row
        await using (var checkDb1 = _fixture.CreateDbContext())
        {
            var winnerAllowed = await DiscountService.VerifyUsageWithinLimitsOrRollbackInContextAsync(
                checkDb1,
                discount.Id,
                invoice1.Id,
                winnerUsage.Id,
                customer1.Id,
                normalizedEmail: null,
                totalUsageLimit: 1,
                perCustomerLimit: null,
                NullLogger.Instance,
                CancellationToken.None);
            winnerAllowed.ShouldBeTrue();
        }

        await using (var checkDb2 = _fixture.CreateDbContext())
        {
            var loserAllowed = await DiscountService.VerifyUsageWithinLimitsOrRollbackInContextAsync(
                checkDb2,
                discount.Id,
                invoice2.Id,
                loserUsage.Id,
                customer2.Id,
                normalizedEmail: null,
                totalUsageLimit: 1,
                perCustomerLimit: null,
                NullLogger.Instance,
                CancellationToken.None);
            loserAllowed.ShouldBeFalse();
        }

        await using var verifyDb = _fixture.CreateDbContext();
        var remaining = await verifyDb.DiscountUsages
            .AsNoTracking()
            .Where(u => u.DiscountId == discount.Id)
            .Select(u => u.Id)
            .ToListAsync();

        remaining.ShouldBe([winnerUsage.Id]);
    }

    [Fact]
    public async Task VerifyUsageWithinLimitsOrRollbackInContextAsync_SimulatedMultiNodeRaceOnPerCustomerLimit_RollsBackExcessCustomerAndEmailRowsOnly()
    {
        var created = await _discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "Per Customer Multi-Node",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            Code = "PER-CUST-RACE",
            ValueType = DiscountValueType.FixedAmount,
            Value = 10m,
            StartsAt = DateTime.UtcNow.AddMinutes(-5),
            TotalUsageLimit = 10,
            PerCustomerUsageLimit = 1
        });
        created.Success.ShouldBeTrue();
        var discount = created.ResultObject!;

        var data = _fixture.CreateDataBuilder();
        var customerA = data.CreateCustomer("repeat.buyer@example.com");
        var customerB = data.CreateCustomer("other.buyer@example.com");
        var invoiceA1 = data.CreateInvoice(customer: customerA);
        var invoiceA2 = data.CreateInvoice(customer: customerA);
        var invoiceAGuest = data.CreateInvoice(customer: customerA);
        var invoiceB1 = data.CreateInvoice(customer: customerB);
        await data.SaveChangesAsync();

        var t0 = new DateTime(2026, 12, 9, 12, 5, 0, DateTimeKind.Utc);
        var otherCustomerUsage = new DiscountUsage
        {
            Id = Guid.NewGuid(),
            DiscountId = discount.Id,
            InvoiceId = invoiceB1.Id,
            CustomerId = customerB.Id,
            Amount = 10m,
            DateCreated = t0.AddSeconds(-10)
        };
        var customerWinner = new DiscountUsage
        {
            Id = Guid.NewGuid(),
            DiscountId = discount.Id,
            InvoiceId = invoiceA1.Id,
            CustomerId = customerA.Id,
            Amount = 10m,
            DateCreated = t0
        };
        var customerIdLoser = new DiscountUsage
        {
            Id = Guid.NewGuid(),
            DiscountId = discount.Id,
            InvoiceId = invoiceA2.Id,
            CustomerId = customerA.Id,
            Amount = 10m,
            DateCreated = t0.AddMilliseconds(5)
        };
        var guestEmailLoser = new DiscountUsage
        {
            Id = Guid.NewGuid(),
            DiscountId = discount.Id,
            InvoiceId = invoiceAGuest.Id,
            CustomerId = null,
            Amount = 10m,
            DateCreated = t0.AddMilliseconds(10)
        };

        await using (var seedDb = _fixture.CreateDbContext())
        {
            seedDb.DiscountUsages.AddRange(otherCustomerUsage, customerWinner, customerIdLoser, guestEmailLoser);
            await seedDb.SaveChangesAsync();
        }

        // Winner for Customer A stays
        await using (var checkDb = _fixture.CreateDbContext())
        {
            (await DiscountService.VerifyUsageWithinLimitsOrRollbackInContextAsync(
                checkDb,
                discount.Id,
                invoiceA1.Id,
                customerWinner.Id,
                customerA.Id,
                normalizedEmail: "repeat.buyer@example.com",
                totalUsageLimit: 10,
                perCustomerLimit: 1,
                NullLogger.Instance,
                CancellationToken.None)).ShouldBeTrue();
        }

        // Concurrent second usage by Customer A ID rolls back ONLY customerIdLoser
        await using (var checkDb = _fixture.CreateDbContext())
        {
            (await DiscountService.VerifyUsageWithinLimitsOrRollbackInContextAsync(
                checkDb,
                discount.Id,
                invoiceA2.Id,
                customerIdLoser.Id,
                customerA.Id,
                normalizedEmail: "repeat.buyer@example.com",
                totalUsageLimit: 10,
                perCustomerLimit: 1,
                NullLogger.Instance,
                CancellationToken.None)).ShouldBeFalse();
        }

        // Concurrent guest usage matching same billing email rolls back ONLY guestEmailLoser
        await using (var checkDb = _fixture.CreateDbContext())
        {
            (await DiscountService.VerifyUsageWithinLimitsOrRollbackInContextAsync(
                checkDb,
                discount.Id,
                invoiceAGuest.Id,
                guestEmailLoser.Id,
                effectiveCustomerId: null,
                normalizedEmail: "repeat.buyer@example.com",
                totalUsageLimit: 10,
                perCustomerLimit: 1,
                NullLogger.Instance,
                CancellationToken.None)).ShouldBeFalse();
        }

        await using var verifyDb = _fixture.CreateDbContext();
        var remainingIds = await verifyDb.DiscountUsages
            .AsNoTracking()
            .Where(u => u.DiscountId == discount.Id)
            .Select(u => u.Id)
            .ToListAsync();

        remainingIds.Count.ShouldBe(2);
        remainingIds.ShouldContain(otherCustomerUsage.Id);
        remainingIds.ShouldContain(customerWinner.Id);
    }

    [Fact]
    public async Task TryStageUsageInDbContextAsync_AcquiresParentDiscountRowLock_EnforcesLimits_AndRejectsMissingDiscount()
    {
        var created = await _discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "Stage Lock Promo",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            Code = "STAGE-LOCK-1",
            ValueType = DiscountValueType.FixedAmount,
            Value = 5m,
            StartsAt = DateTime.UtcNow.AddMinutes(-5),
            TotalUsageLimit = 1
        });
        created.Success.ShouldBeTrue();
        var discount = created.ResultObject!;

        var pastTimestamp = DateTime.UtcNow.AddHours(-2);
        await using (var prepDb = _fixture.CreateDbContext())
        {
            await prepDb.Discounts
                .Where(d => d.Id == discount.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.DateUpdated, pastTimestamp));
        }

        var data = _fixture.CreateDataBuilder();
        var customer1 = data.CreateCustomer("stage1@example.com");
        var customer2 = data.CreateCustomer("stage2@example.com");
        var invoice1 = data.CreateInvoice(customer: customer1);
        var invoice2 = data.CreateInvoice(customer: customer2);
        await data.SaveChangesAsync();

        await using (var stageDb1 = _fixture.CreateDbContext())
        {
            var staged1 = await DiscountService.TryStageUsageInDbContextAsync(
                stageDb1,
                discount.Id,
                invoice1.Id,
                customer1.Id,
                customer1.Email,
                amount: 5m,
                totalUsageLimit: 1,
                perCustomerLimit: null,
                excludedInvoiceIds: null,
                NullLogger.Instance,
                CancellationToken.None);
            staged1.ShouldBeTrue();
            await stageDb1.SaveChangesAsync();
        }

        // The usage locks the parent Discount row without changing it: the date tells an open form that somebody edited
        // the discount, and an order is no edit. TryStageUsageInDbContextAsync_HoldsTheParentDiscountRow proves the lock.
        await using (var checkDiscountDb = _fixture.CreateDbContext())
        {
            var refreshed = await checkDiscountDb.Discounts
                .AsNoTracking()
                .FirstAsync(d => d.Id == discount.Id);
            refreshed.DateUpdated.ShouldBe(pastTimestamp);
        }

        // Second invoice rejected by TotalUsageLimit = 1
        await using (var stageDb2 = _fixture.CreateDbContext())
        {
            var staged2 = await DiscountService.TryStageUsageInDbContextAsync(
                stageDb2,
                discount.Id,
                invoice2.Id,
                customer2.Id,
                customer2.Email,
                amount: 5m,
                totalUsageLimit: 1,
                perCustomerLimit: null,
                excludedInvoiceIds: null,
                NullLogger.Instance,
                CancellationToken.None);
            staged2.ShouldBeFalse();
        }

        // Missing discount row returns false cleanly
        await using (var missingDb = _fixture.CreateDbContext())
        {
            var stagedMissing = await DiscountService.TryStageUsageInDbContextAsync(
                missingDb,
                Guid.NewGuid(),
                invoice2.Id,
                customer2.Id,
                customer2.Email,
                amount: 5m,
                totalUsageLimit: 1,
                perCustomerLimit: null,
                excludedInvoiceIds: null,
                NullLogger.Instance,
                CancellationToken.None);
            stagedMissing.ShouldBeFalse();
        }
    }

    [Fact]
    public async Task TryStageUsageInDbContextAsync_HoldsTheParentDiscountRow()
    {
        await using var stageDb = _fixture.CreateDbContext();
        if (!stageDb.Database.IsSqlServer())
        {
            // SQLite has one writer for the whole database
            return;
        }

        _fixture.ResetDatabase();
        _fixture.ResetMocks();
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
