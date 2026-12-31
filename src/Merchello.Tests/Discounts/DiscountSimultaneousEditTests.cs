using Merchello.Core.Accounting.Models;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Notifications.DiscountNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Discounts;

/// <summary>
/// Two people change one discount at the same time. Each change stays.
/// </summary>
[Collection("Integration Tests")]
public class DiscountSimultaneousEditTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Fact]
    public async Task Update_KeepsWhatAColleagueSavedInTheMeantime()
    {
        var id = await CreateDiscountAsync();
        var service = CreateServiceWithEditBeforeSave(db => db.Discounts
            .Where(d => d.Id == id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, DiscountStatus.Disabled)
                .SetProperty(d => d.Value, 5m)));

        var result = await service.UpdateAsync(id, new UpdateDiscountParameters { Name = "Winter sale", Priority = 7 });

        result.Success.ShouldBeTrue();
        await using var check = fixture.CreateDbContext();
        var saved = await check.Discounts.AsNoTracking().SingleAsync(d => d.Id == id);
        saved.Name.ShouldBe("Winter sale");
        saved.Priority.ShouldBe(7);
        saved.Status.ShouldBe(DiscountStatus.Disabled);
        saved.Value.ShouldBe(5m);
        // The caller gets the discount as it is now
        result.ResultObject!.Status.ShouldBe(DiscountStatus.Disabled);
        result.ResultObject.Value.ShouldBe(5m);
        result.ResultObject.Name.ShouldBe("Winter sale");
    }

    /// <summary>The colleague saves after the first check, just before the write.</summary>
    [Fact]
    public async Task Update_OfALoadedVersion_SavesNothing_WhenAColleagueSavesAtTheSameMoment()
    {
        var id = await CreateDiscountAsync();
        var loaded = await fixture.GetService<IDiscountService>().GetByIdAsync(id);
        var service = CreateServiceWithEditBeforeSave(db => db.Discounts
            .Where(d => d.Id == id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Value, 5m)
                .SetProperty(d => d.DateUpdated, DateTime.UtcNow.AddSeconds(1))));

        var result = await service.UpdateAsync(id, new UpdateDiscountParameters { Name = "Winter sale", Value = 10m, LoadedDateUpdated = loaded!.DateUpdated });

        result.Success.ShouldBeFalse();
        await using var check = fixture.CreateDbContext();
        var saved = await check.Discounts.AsNoTracking().SingleAsync(d => d.Id == id);
        saved.Name.ShouldBe("Sale");
        saved.Value.ShouldBe(5m);
    }

    [Fact]
    public async Task Update_OfADiscountAColleagueDeleted_SaysSo()
    {
        var id = await CreateDiscountAsync();
        var service = CreateServiceWithEditBeforeSave(db => db.Discounts.Where(d => d.Id == id).ExecuteDeleteAsync());

        var result = await service.UpdateAsync(id, new UpdateDiscountParameters { Name = "Winter sale" });

        result.Success.ShouldBeFalse();
        result.Messages.ShouldContain(m => m.Message == "Discount not found.");
    }

    private async Task<Guid> CreateDiscountAsync()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var created = await fixture.GetService<IDiscountService>().CreateAsync(new CreateDiscountParameters
        {
            Name = "Sale", Category = DiscountCategory.AmountOffOrder, Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.Percentage, Value = 10m, StartsAt = DateTime.UtcNow.AddDays(-1)
        });
        created.Success.ShouldBeTrue();
        return created.ResultObject!.Id;
    }

    private DiscountService CreateServiceWithEditBeforeSave(Func<Core.Data.MerchelloDbContext, Task<int>> edit)
    {
        var publisher = new Mock<IMerchelloNotificationPublisher>();
        publisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<DiscountSavingNotification>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await using var db = fixture.CreateDbContext();
                (await edit(db)).ShouldBe(1);
                return false;
            });
        return ActivatorUtilities.CreateInstance<DiscountService>(fixture.ServiceProvider, publisher.Object);
    }
}
