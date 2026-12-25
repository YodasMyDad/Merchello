using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// Merge, export and erasure touch the orders of every store, so the services refuse a staff member who may only open some
/// stores, also when that staff member has one store selected.
/// </summary>
[Collection("Integration Tests")]
public class CrossStoreCustomerAccessTests
{
    private readonly ServiceTestFixture _fixture;

    public CrossStoreCustomerAccessTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(StaffMember.SomeStores, false)]
    [InlineData(StaffMember.AllStores, true)]
    [InlineData(StaffMember.Administrator, true)]
    [InlineData(StaffMember.None, true)] // A background job
    public async Task StaffMemberWithOneStoreSelected_NeedsAllStores(StaffMember staff, bool isAllowed)
    {
        var builder = _fixture.CreateDataBuilder();
        var source = builder.CreateCustomer("source@example.com");
        var target = builder.CreateCustomer("target@example.com");
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        using var scope = _fixture.CreateScope();
        var arguments = CreateArguments(staff);
        var merges = ActivatorUtilities.CreateInstance<CustomerMergeService>(scope.ServiceProvider, arguments);
        var privacy = ActivatorUtilities.CreateInstance<CustomerPrivacyService>(scope.ServiceProvider, arguments);

        (await merges.PreviewMergeAsync(source.Id, target.Id)).Success.ShouldBe(isAllowed);
        (await privacy.GetPrivacySummaryAsync(target.Id)).Success.ShouldBe(isAllowed);
        (await privacy.ExportCustomerDataAsync(new ExportCustomerDataParameters { CustomerId = target.Id })).Success.ShouldBe(isAllowed);
        (await merges.MergeAsync(new MergeCustomersParameters { SourceCustomerId = source.Id, TargetCustomerId = target.Id })).Success.ShouldBe(isAllowed);
        (await privacy.EraseCustomerAsync(new EraseCustomerParameters { CustomerId = target.Id, Reason = "Request" })).Success.ShouldBe(isAllowed);

        await using var db = _fixture.CreateDbContext();
        (await db.Customers.CountAsync(c => !c.IsAnonymized)).ShouldBe(isAllowed ? 0 : 2);
    }

    private static object[] CreateArguments(StaffMember staff)
    {
        List<MerchelloStore> stores = [new() { Id = Guid.NewGuid() }, new() { Id = Guid.NewGuid() }];
        var multiStore = new Mock<IMerchelloMultiStoreService>();
        multiStore.Setup(s => s.GetAllStoresAsync(false, It.IsAny<CancellationToken>())).ReturnsAsync(stores);
        var user = staff == StaffMember.None ? null : Mock.Of<IUser>();
        var security = new Mock<IBackOfficeSecurity>();
        security.Setup(s => s.CurrentUser).Returns(user);
        var accessor = new Mock<IBackOfficeSecurityAccessor>();
        accessor.Setup(a => a.BackOfficeSecurity).Returns(security.Object);
        var permissions = new Mock<IMerchelloPermissionEvaluator>();
        permissions.Setup(p => p.IsAdministrator(user)).Returns(staff == StaffMember.Administrator);
        permissions
            .Setup(p => p.FilterAccessibleStores(user, It.IsAny<IEnumerable<MerchelloStore>>()))
            .Returns(staff == StaffMember.AllStores ? stores : [stores[0]]);
        return [multiStore.Object, accessor.Object, permissions.Object];
    }

    public enum StaffMember
    {
        None,
        SomeStores,
        AllStores,
        Administrator
    }
}
