using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// Upgrades a database with tax rates from before they could have four decimals.
/// The steps are the same for every database.
/// </summary>
internal static class TaxRateUpgrade
{
    /// <summary>Among them the longest values that the narrow columns could hold.</summary>
    private static readonly decimal[] OldRates = [0m, 0.01m, 5.5m, 8.88m, 20m, 99.99m, 100m, 999.99m];

    public static async Task ShouldKeepEverythingAsync(Func<MerchelloDbContext> createDbContext)
    {
        List<(Guid TaxGroupId, Guid RateId, Guid LineId, decimal Rate)> rows = [];
        await using (var db = createDbContext())
        {
            var (before, _) = FindMigrations(db);
            await db.GetService<IMigrator>().MigrateAsync(before);

            var data = new TestDataBuilder(db, new CurrencyService(Options.Create(new MerchelloSettings())));
            var order = data.CreateOrder();
            foreach (var rate in OldRates)
            {
                rows.Add(AddRate(db, data, order, rate));
            }

            await db.SaveChangesAsync();
        }

        await using (var db = createDbContext())
        {
            await db.Database.MigrateAsync();
            await ShouldHaveAsync(db, rows);

            var data = new TestDataBuilder(db, new CurrencyService(Options.Create(new MerchelloSettings())));
            var order = data.CreateOrder();
            foreach (var rate in new[] { 8.875m, 0.0001m, 9.9975m, 999.9999m })
            {
                rows.Add(AddRate(db, data, order, rate));
            }

            await db.SaveChangesAsync();
        }

        await using (var db = createDbContext())
        {
            await ShouldHaveAsync(db, rows);
        }
    }

    /// <summary>The migration that widens the columns, and the one before it.</summary>
    public static (string Before, string Widening) FindMigrations(MerchelloDbContext db)
    {
        var migrations = db.Database.GetMigrations().ToList();
        var index = migrations.FindIndex(m => m.EndsWith("_WidenTaxRates", StringComparison.Ordinal));
        return (migrations[index - 1], migrations[index]);
    }

    private static (Guid, Guid, Guid, decimal) AddRate(MerchelloDbContext db, TestDataBuilder data, Order order, decimal rate)
    {
        var taxGroup = data.CreateTaxGroup($"Rate {rate}", rate);
        var regional = new TaxGroupRate { TaxGroupId = taxGroup.Id, CountryCode = "US", RegionCode = "NY", TaxPercentage = rate };
        db.TaxGroupRates.Add(regional);
        var line = data.CreateLineItem(order, name: $"Line {rate}", amount: 12.3456m, taxRate: rate);
        return (taxGroup.Id, regional.Id, line.Id, rate);
    }

    private static async Task ShouldHaveAsync(
        MerchelloDbContext db, List<(Guid TaxGroupId, Guid RateId, Guid LineId, decimal Rate)> rows)
    {
        foreach (var (taxGroupId, rateId, lineId, rate) in rows)
        {
            (await db.TaxGroups.AsNoTracking().SingleAsync(g => g.Id == taxGroupId)).TaxPercentage.ShouldBe(rate);
            (await db.TaxGroupRates.AsNoTracking().SingleAsync(r => r.Id == rateId)).TaxPercentage.ShouldBe(rate);
            var line = await db.LineItems.AsNoTracking().SingleAsync(l => l.Id == lineId);
            line.TaxRate.ShouldBe(rate);
            line.Amount.ShouldBe(12.3456m);
        }
    }
}
