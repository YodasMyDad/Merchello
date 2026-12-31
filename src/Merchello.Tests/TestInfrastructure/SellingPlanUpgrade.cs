using Merchello.Core.Data;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Subscriptions.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// Upgrades a database that has selling plans and subscriptions from before plans had an option for renewal delivery.
/// The steps are the same for every database.
/// </summary>
internal static class SellingPlanUpgrade
{
    public static async Task ShouldKeepEverythingAsync(Func<MerchelloDbContext> createDbContext)
    {
        Guid planId, subscriptionId;
        await using (var db = createDbContext())
        {
            await db.Database.MigrateAsync();
            var data = new TestDataBuilder(db, new CurrencyService(Options.Create(new MerchelloSettings())));
            var product = data.CreateProduct("Coffee", data.CreateProductRoot("Coffee"), 10m);
            var customer = data.CreateCustomer("upgrade@example.com");
            var group = new SellingPlanGroup { Id = Guid.NewGuid(), Name = "Plans" };
            var plan = new SellingPlan { Id = Guid.NewGuid(), SellingPlanGroupId = group.Id, Name = "Every month", FreeRenewalShipping = true };
            var subscription = new Subscription
            {
                CustomerId = customer.Id,
                ProductId = product.Id,
                SellingPlanId = plan.Id,
                PlanName = "Coffee",
                PaymentProviderAlias = "stripe",
                ProviderSubscriptionId = "sub_1",
                Amount = 10m,
                Quantity = 2,
                CurrencyCode = "GBP",
                ExtendedData = new Dictionary<string, object> { ["Kept"] = "yes" }
            };
            db.AddRange(group, plan, subscription);
            await db.SaveChangesAsync();
            (planId, subscriptionId) = (plan.Id, subscription.Id);
        }

        await using (var db = createDbContext())
        {
            // The rows are now as the version before left them: without the column
            var migrations = db.Database.GetMigrations().ToList();
            var added = migrations.FindIndex(m => m.EndsWith("_AddSellingPlanFreeRenewalShipping", StringComparison.Ordinal));
            await db.GetService<IMigrator>().MigrateAsync(migrations[added - 1]);
            await Should.ThrowAsync<Exception>(() => db.SellingPlans.AsNoTracking().ToListAsync());

            await db.Database.MigrateAsync();
        }

        await using (var db = createDbContext())
        {
            (await db.SellingPlans.SingleAsync(p => p.Id == planId)).FreeRenewalShipping.ShouldBeFalse();
            var subscription = await db.Subscriptions.SingleAsync(s => s.Id == subscriptionId);
            subscription.SellingPlanId.ShouldBe(planId);
            subscription.Amount.ShouldBe(10m);
            subscription.Quantity.ShouldBe(2);
            subscription.ExtendedData["Kept"].ToString().ShouldBe("yes");
        }
    }
}
