using Merchello.Core.Data;
using Merchello.Core.Reviews.Factories;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// Upgrades a database with review invitations from before a reminder had a link of its own.
/// The steps are the same for every database.
/// </summary>
internal static class ReviewReminderUpgrade
{
    public static async Task ShouldKeepEverythingAsync(Func<MerchelloDbContext> createDbContext)
    {
        var tokenHash = ReviewFactory.ComputeTokenHash("link-in-the-first-email");
        var sentAtUtc = new DateTime(2026, 12, 1, 9, 30, 0, DateTimeKind.Utc);
        Guid invitationId;
        await using (var db = createDbContext())
        {
            await db.Database.MigrateAsync();
            var data = new TestDataBuilder(db, new CurrencyService(Options.Create(new MerchelloSettings())));
            var invoice = data.CreateInvoice("upgrade@example.com", 10m);
            var invitation = new ReviewInvitation
            {
                InvoiceId = invoice.Id,
                CustomerEmail = "upgrade@example.com",
                CustomerName = "Alex Buyer",
                TokenHash = tokenHash,
                ReminderTokenHash = "written by the new version",
                TokenExpiresUtc = sentAtUtc.AddDays(60),
                Status = ReviewInvitationStatus.Sent,
                ScheduledForUtc = sentAtUtc,
                SentAtUtc = sentAtUtc,
                AttemptCount = 2,
                ProductItemsJson = "[]"
            };
            db.Add(invitation);
            await db.SaveChangesAsync();
            invitationId = invitation.Id;
        }

        await using (var db = createDbContext())
        {
            // The rows are now as the version before left them: without the column
            var migrations = db.Database.GetMigrations().ToList();
            var added = migrations.FindIndex(m => m.EndsWith("_AddReviewReminderToken", StringComparison.Ordinal));
            await db.GetService<IMigrator>().MigrateAsync(migrations[added - 1]);
            await Should.ThrowAsync<Exception>(() => db.ReviewInvitations.AsNoTracking().ToListAsync());

            await db.Database.MigrateAsync();
        }

        await using (var db = createDbContext())
        {
            var invitation = await db.ReviewInvitations.SingleAsync(i => i.Id == invitationId);
            invitation.ReminderTokenHash.ShouldBeNull();
            invitation.TokenHash.ShouldBe(tokenHash);
            invitation.TokenExpiresUtc.ShouldBe(sentAtUtc.AddDays(60));
            invitation.SentAtUtc.ShouldBe(sentAtUtc);
            invitation.Status.ShouldBe(ReviewInvitationStatus.Sent);
            invitation.AttemptCount.ShouldBe(2);
            invitation.CustomerEmail.ShouldBe("upgrade@example.com");
            invitation.ProductItemsJson.ShouldBe("[]");
        }
    }
}
