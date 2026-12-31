using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Subscriptions;

/// <summary>
/// A plan renews at an interval that exists. One that was saved with another number before can still be edited.
/// </summary>
[Collection("Integration Tests")]
public class SellingPlanIntervalTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ISellingPlanService _plans;

    public SellingPlanIntervalTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _plans = fixture.GetService<ISellingPlanService>();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(31)]
    [InlineData(-1)]
    public async Task ANewPlan_WithAnUnknownInterval_IsRefused(int interval)
    {
        var created = await _plans.CreateGroupAsync(new CreateSellingPlanGroupDto
        {
            Name = "Coffee",
            SellingPlans = [new CreateSellingPlanDto { Name = "Plan", BillingInterval = (BillingInterval)interval }]
        });

        created.Success.ShouldBeFalse();
        await using var db = _fixture.CreateDbContext();
        (await db.SellingPlanGroups.CountAsync()).ShouldBe(0);
    }

    [Theory]
    [InlineData(BillingInterval.Daily)]
    [InlineData(BillingInterval.Weekly)]
    [InlineData(BillingInterval.Monthly)]
    [InlineData(BillingInterval.Yearly)]
    public async Task AKnownInterval_IsSaved_AndNeverReplacedByAnUnknownOne(BillingInterval interval)
    {
        var group = await CreateAsync(interval);

        (await UpdateAsync(group, group.SellingPlans[0].Id, (BillingInterval)31)).ShouldBeFalse();
        (await UpdateAsync(group, planId: null, (BillingInterval)31)).ShouldBeFalse();
        (await UpdateAsync(group, group.SellingPlans[0].Id, interval)).ShouldBeTrue();

        (await ReadIntervalAsync()).ShouldBe(interval);
    }

    [Fact]
    public async Task APlanSavedWithAnUnknownInterval_CanStillBeEdited()
    {
        var group = await CreateAsync(BillingInterval.Monthly);
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.SellingPlans.SingleAsync()).BillingInterval = (BillingInterval)31;
            await db.SaveChangesAsync();
        }

        _fixture.DbContext.ChangeTracker.Clear();
        (await UpdateAsync(group, group.SellingPlans[0].Id, (BillingInterval)31)).ShouldBeTrue();
        (await UpdateAsync(group, group.SellingPlans[0].Id, (BillingInterval)32)).ShouldBeFalse();
        (await ReadIntervalAsync()).ShouldBe((BillingInterval)31);
        (await UpdateAsync(group, group.SellingPlans[0].Id, BillingInterval.Weekly)).ShouldBeTrue();
        (await ReadIntervalAsync()).ShouldBe(BillingInterval.Weekly);
    }

    private async Task<SellingPlanGroupDto> CreateAsync(BillingInterval interval)
    {
        var created = await _plans.CreateGroupAsync(new CreateSellingPlanGroupDto
        {
            Name = "Coffee",
            SellingPlans = [new CreateSellingPlanDto { Name = "Plan", BillingInterval = interval }]
        });
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(m => m.Message)));
        return created.ResultObject!;
    }

    private async Task<bool> UpdateAsync(SellingPlanGroupDto group, Guid? planId, BillingInterval interval)
    {
        var updated = await _plans.UpdateGroupAsync(group.Id, new UpdateSellingPlanGroupDto
        {
            Name = "Coffee, renamed",
            SellingPlans = [new UpdateSellingPlanDto { Id = planId, Name = "Plan", BillingInterval = interval }]
        });
        _fixture.DbContext.ChangeTracker.Clear();
        return updated.Success;
    }

    private async Task<BillingInterval> ReadIntervalAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return (await db.SellingPlans.SingleAsync()).BillingInterval;
    }
}
