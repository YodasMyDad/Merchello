using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// Removing a customer takes their address out of segment rules, and nobody else enters or leaves the segment.
/// </summary>
[Collection("Integration Tests")]
public class CustomerSegmentErasureTests
{
    private const string Email = "jo_e+vip@example.com";
    private const string LongerEmail = "maryjo_e+vip@example.com";
    private const string LookAlikeEmail = "joXe+vip@example.com";
    private const string UnrelatedEmail = "sam@example.org";

    private readonly ServiceTestFixture _fixture;

    public CustomerSegmentErasureTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(SegmentCriteriaOperator.Equals, false)]
    [InlineData(SegmentCriteriaOperator.NotEquals, false)]
    [InlineData(SegmentCriteriaOperator.Contains, false)]
    [InlineData(SegmentCriteriaOperator.NotContains, false)]
    [InlineData(SegmentCriteriaOperator.StartsWith, false)]
    [InlineData(SegmentCriteriaOperator.EndsWith, false)]
    [InlineData(SegmentCriteriaOperator.Equals, true)]
    [InlineData(SegmentCriteriaOperator.NotContains, true)]
    public async Task AddressLeavesTheRule_AndNobodyElseEntersOrLeaves(SegmentCriteriaOperator op, bool isHardDelete)
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(Email);
        builder.CreateCustomer(LongerEmail);
        builder.CreateCustomer(LookAlikeEmail);
        builder.CreateCustomer(UnrelatedEmail);
        var segment = builder.CreateAutomatedSegment(
            $"Only {Email}",
            [new SegmentCriteria { Field = "Email", Operator = op, Value = Email.ToUpperInvariant() }],
            description: $"Asked by {Email}");
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var before = await MembersAsync(segment.Id);

        await RemoveAsync(customer.Id, isHardDelete);

        await using var db = _fixture.CreateDbContext();
        var stored = await db.CustomerSegments.SingleAsync();
        // The address of the other customer still contains it, and that is theirs.
        (stored.CriteriaJson!.ToLowerInvariant().Replace("\\u002b", "+").Replace(LongerEmail, string.Empty)).ShouldNotContain(Email);
        stored.Name.ShouldBe("Only [Redacted]");
        stored.Description.ShouldBe("Asked by [Redacted]");
        (await MembersAsync(segment.Id)).ShouldBe(before.Where(id => id != customer.Id));
    }

    [Fact]
    public async Task OtherRulesAreKept_AndASharedAddressStays()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(Email);
        var invoice = builder.CreateInvoice(Email, 10m, customer);
        invoice.BillingAddress.Email = UnrelatedEmail; // paid by another customer
        builder.CreateCustomer(UnrelatedEmail);
        var mixed = builder.CreateAutomatedSegment("Mixed",
        [
            new SegmentCriteria { Field = "Email", Operator = SegmentCriteriaOperator.NotEquals, Value = Email },
            new SegmentCriteria { Field = "OrderCount", Operator = SegmentCriteriaOperator.LessThan, Value = 7 }
        ]);
        var shared = builder.CreateAutomatedSegment(
            "Shared", [new SegmentCriteria { Field = "Email", Operator = SegmentCriteriaOperator.Equals, Value = UnrelatedEmail }]);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var sharedBefore = await MembersAsync(shared.Id);
        sharedBefore.Count.ShouldBe(1);

        await RemoveAsync(customer.Id, isHardDelete: false);

        await using var db = _fixture.CreateDbContext();
        var rules = (await db.CustomerSegments.SingleAsync(s => s.Id == mixed.Id)).CriteriaJson!;
        rules.ShouldContain("OrderCount");
        rules.ShouldContain("7");
        rules.ShouldContain("@deleted.invalid");
        (await MembersAsync(shared.Id)).ShouldBe(sharedBefore);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddressInAnotherRule_IsReplaced_AndStaffAreToldThatTheSegmentMayHaveChanged(bool isHardDelete)
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(Email);
        var referred = builder.CreateCustomer(UnrelatedEmail);
        referred.TagsJson = $"[\"referred by {Email.Replace("+", "\\u002B")}\"]";
        var segment = builder.CreateAutomatedSegment(
            "Referred", [new SegmentCriteria { Field = "Tag", Operator = SegmentCriteriaOperator.Contains, Value = $"referred by {Email}" }]);
        var untouched = builder.CreateAutomatedSegment(
            "Someone else", [new SegmentCriteria { Field = "Tag", Operator = SegmentCriteriaOperator.Contains, Value = LongerEmail }]);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var warnings = await RemoveAsync(customer.Id, isHardDelete);

        warnings.ShouldHaveSingleItem().ShouldBe(
            "The Tag rule of customer segment 'Referred' held the customer's address and could not be replaced exactly. Check who is in the segment.");
        await using var db = _fixture.CreateDbContext();
        (await db.CustomerSegments.SingleAsync(s => s.Id == segment.Id)).CriteriaJson!.ShouldNotContain("jo_e");
        (await db.CustomerSegments.SingleAsync(s => s.Id == untouched.Id)).CriteriaJson!.ShouldContain("maryjo_e");
    }

    private async Task<List<Guid>> MembersAsync(Guid segmentId) =>
        [.. (await _fixture.GetService<ICustomerSegmentService>().GetAllMatchingCustomerIdsAsync(segmentId)).Order()];

    private async Task<List<string>> RemoveAsync(Guid customerId, bool isHardDelete)
    {
        if (isHardDelete)
        {
            var deleted = await _fixture.GetService<ICustomerService>().DeleteAsync(customerId);
            deleted.Success.ShouldBeTrue();
            return [.. deleted.Messages.Where(m => m.ResultMessageType == ResultMessageType.Warning).Select(m => m.Message!)];
        }

        var erased = await _fixture.GetService<ICustomerPrivacyService>().EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customerId,
            Reason = "GDPR",
            AllowEraseWithOpenOrders = true
        });
        erased.Success.ShouldBeTrue(string.Join("; ", erased.Messages.Select(m => m.Message)));
        return [.. erased.ResultObject!.Warnings];
    }
}
