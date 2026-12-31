using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// A merge can put the orders of one customer into the account of the other one, in both directions. Staff are told.
/// </summary>
[Collection("Integration Tests")]
public class MergedAccountOrdersWarningTests
{
    private const string Warning = "appear in the account";
    private readonly ServiceTestFixture _fixture;

    public MergedAccountOrdersWarningTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Merge_WarnsWhenOrdersAppearInAnAccount(bool isKeptTheAccount)
    {
        var account = new Party("account@example.com", HasAccount: true, HasOrder: false);
        var guest = new Party("guest@example.com", HasAccount: false, HasOrder: true);

        var (preview, result, _) = isKeptTheAccount ? await MergeAsync(guest, account) : await MergeAsync(account, guest);

        preview.ShouldContain(w => w.Contains(Warning), "preview");
        result.ShouldContain(w => w.Contains(Warning), "result");
    }

    [Theory]
    [InlineData(MergeMemberKeyStrategy.TakeSource, true)]
    [InlineData(MergeMemberKeyStrategy.KeepTarget, false)]
    [InlineData(MergeMemberKeyStrategy.Clear, false)]
    public async Task TwoAccounts_WarnWhenTheOtherAccountGetsTheOrders(MergeMemberKeyStrategy strategy, bool isShownToTheOther)
    {
        var (preview, result, hasSourceAccount) = await MergeAsync(
            new Party("source@example.com", HasAccount: true, HasOrder: false),
            new Party("target@example.com", HasAccount: true, HasOrder: true),
            strategy);

        hasSourceAccount.ShouldBe(isShownToTheOther);
        preview.ShouldContain(w => w.Contains(Warning), "the preview does not know yet which account staff keep");
        result.Any(w => w.Contains(Warning)).ShouldBe(isShownToTheOther);
    }

    [Theory]
    [InlineData(false, true, true)] // The account keeps its own orders
    [InlineData(true, false, false)] // Nobody has orders
    [InlineData(false, false, true)] // Nobody has an account
    public async Task Merge_DoesNotWarn_WhenNoAccountGetsOtherOrders(bool hasSourceAccount, bool hasTargetAccount, bool hasTargetOrder)
    {
        var (preview, result, _) = await MergeAsync(
            new Party("source@example.com", hasSourceAccount, HasOrder: false),
            new Party("target@example.com", hasTargetAccount, hasTargetOrder));

        preview.ShouldNotContain(w => w.Contains(Warning));
        result.ShouldNotContain(w => w.Contains(Warning));
    }

    private async Task<(List<string> Preview, List<string> Result, bool HasSourceAccount)> MergeAsync(
        Party from,
        Party into,
        MergeMemberKeyStrategy? strategy = null)
    {
        var data = _fixture.CreateDataBuilder();
        var source = Create(data, from);
        var target = Create(data, into);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var merges = _fixture.GetService<ICustomerMergeService>();

        var preview = await merges.PreviewMergeAsync(source.Id, target.Id);
        var merged = await merges.MergeAsync(new MergeCustomersParameters
        {
            SourceCustomerId = source.Id,
            TargetCustomerId = target.Id,
            MemberKeyStrategy = strategy
        });

        merged.Success.ShouldBeTrue(string.Join("; ", merged.Messages.Select(m => m.Message)));
        await using var db = _fixture.CreateDbContext();
        var kept = await db.Customers.AsNoTracking().SingleAsync(c => c.Id == target.Id);
        return ([.. preview.ResultObject!.Warnings], [.. merged.ResultObject!.Warnings], kept.MemberKey != null && kept.MemberKey == source.MemberKey);
    }

    private static Customer Create(TestDataBuilder data, Party party)
    {
        var customer = data.CreateCustomer(party.Email);
        customer.MemberKey = party.HasAccount ? Guid.NewGuid() : null;
        if (party.HasOrder)
        {
            data.CreateInvoice(customer: customer);
        }

        return customer;
    }

    private sealed record Party(string Email, bool HasAccount, bool HasOrder);
}
