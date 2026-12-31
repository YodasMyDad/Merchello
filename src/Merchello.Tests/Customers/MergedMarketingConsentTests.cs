using Merchello.Core.Checkout.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// Merging two records of one person: whoever opted out after opting in stays opted out, and a change of the preference is
/// written down.
/// </summary>
[Collection("Integration Tests")]
public class MergedMarketingConsentTests
{
    private static readonly DateTime Earlier = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Later = new(2026, 9, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly ServiceTestFixture _fixture;

    public MergedMarketingConsentTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(true, false)] // The kept record opted out last
    [InlineData(false, false)] // The merged record opted out last
    [InlineData(true, true)] // Nobody knows when the other record opted in
    [InlineData(false, true)]
    public async Task LaterOptOut_Counts(bool isTargetOptedOut, bool isOptInUndated)
    {
        var (source, target) = await SeedAsync(
            isTargetOptedOut ? OptIn(isOptInUndated ? null : Earlier) : OptOut(Later),
            isTargetOptedOut ? OptOut(Later) : OptIn(isOptInUndated ? null : Earlier));

        var merged = await MergeAsync(source, target);

        merged.AcceptsMarketing.ShouldBeFalse();
        merged.AcceptsMarketingUpdatedAtUtc.ShouldBe(Later);
        merged.MarketingConsentSource.ShouldBe("account");
        merged.MarketingOptInLevel.ShouldBe(MarketingOptInLevel.Unknown);
        await using var db = _fixture.CreateDbContext();
        (await db.AbandonedCheckouts.ToListAsync()).ShouldAllBe(c => c.IsUnsubscribed && !c.AcceptsMarketing);
        (await db.AuditTrailEntries.CountAsync(e => e.Source == "MarketingConsent" && e.EntityId == target.Id))
            .ShouldBe(isTargetOptedOut ? 0 : 1, "only a change of the preference is written down");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LaterOptIn_StillCounts(bool wasTargetAsked)
    {
        var (source, target) = await SeedAsync(OptIn(Later), wasTargetAsked ? OptOut(Earlier) : _ => { });

        var merged = await MergeAsync(source, target);

        merged.AcceptsMarketing.ShouldBeTrue();
        merged.AcceptsMarketingUpdatedAtUtc.ShouldBe(Later);
        await using var db = _fixture.CreateDbContext();
        (await db.AbandonedCheckouts.ToListAsync()).ShouldAllBe(c => !c.IsUnsubscribed);
        var entry = await db.AuditTrailEntries.SingleAsync(e => e.Source == "MarketingConsent");
        entry.EntityId.ShouldBe(target.Id);
        entry.UserName.ShouldBe("admin");
        entry.ExtendedData["previousAcceptsMarketing"].ToString().ShouldBe("False", StringCompareShould.IgnoreCase);
        entry.ExtendedData["newAcceptsMarketing"].ToString().ShouldBe("True", StringCompareShould.IgnoreCase);
    }

    private static Action<Customer> OptIn(DateTime? date) => customer =>
    {
        customer.AcceptsMarketing = true;
        customer.AcceptsMarketingUpdatedAtUtc = date;
        customer.MarketingConsentSource = "checkout";
        customer.MarketingOptInLevel = MarketingOptInLevel.SingleOptIn;
    };

    private static Action<Customer> OptOut(DateTime date) => customer =>
    {
        customer.AcceptsMarketing = false;
        customer.AcceptsMarketingUpdatedAtUtc = date;
        customer.MarketingConsentSource = "account";
        customer.MarketingOptInLevel = MarketingOptInLevel.Unknown;
    };

    private async Task<(Customer Source, Customer Target)> SeedAsync(Action<Customer> setSource, Action<Customer> setTarget)
    {
        var builder = _fixture.CreateDataBuilder();
        var source = builder.CreateCustomer("source@example.com");
        var target = builder.CreateCustomer("target@example.com");
        setSource(source);
        setTarget(target);
        foreach (var customer in new[] { source, target })
        {
            _fixture.DbContext.AbandonedCheckouts.Add(new AbandonedCheckout
            {
                Email = customer.Email,
                CustomerId = customer.Id,
                Status = AbandonedCheckoutStatus.Active,
                AcceptsMarketing = true,
                DateCreated = Earlier,
                LastActivityUtc = Earlier
            });
        }

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return (source, target);
    }

    private async Task<Customer> MergeAsync(Customer source, Customer target)
    {
        var merged = await _fixture.GetService<ICustomerMergeService>().MergeAsync(
            new MergeCustomersParameters { SourceCustomerId = source.Id, TargetCustomerId = target.Id, ActorUserName = "admin" });
        merged.Success.ShouldBeTrue(string.Join("; ", merged.Messages.Select(m => m.Message)));
        await using var db = _fixture.CreateDbContext();
        return await db.Customers.AsNoTracking().SingleAsync(c => c.Id == target.Id);
    }
}
