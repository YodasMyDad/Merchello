using Merchello.Composers;
using Merchello.Core.Authorization;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Services.OperationStatus;
using Xunit;

namespace Merchello.Tests.Upgrade;

/// <summary>
/// Post-audit regression for BO-3: a user group whose backfill update fails must be retried on its own on later
/// startups; the full "grant every verb to any zero-verb Merchello group" sweep must only ever run once.
/// </summary>
public class PostAuditPermissionBackfillTests
{
    private const string PendingKey = "Merchello.GranularPermissionsSeeded.v1.Pending";

    private readonly Dictionary<string, string?> _keyValues = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, Mock<IUserGroup>> _groups = [];
    private readonly HashSet<Guid> _failingGroupKeys = [];
    private readonly Mock<IUserGroupService> _userGroupService = new();

    public PostAuditPermissionBackfillTests()
    {
        _userGroupService
            .Setup(s => s.GetAllAsync(It.IsAny<int>(), It.IsAny<int>()))
            .ReturnsAsync((int skip, int take) => new PagedModel<IUserGroup>(
                _groups.Count,
                _groups.Values.Select(g => g.Object).Skip(skip).Take(take).ToList()));
        _userGroupService
            .Setup(s => s.GetAsync(It.IsAny<Guid>()))
            .ReturnsAsync((Guid key) => _groups.TryGetValue(key, out var group) ? group.Object : null);
        _userGroupService
            .Setup(s => s.UpdateAsync(It.IsAny<IUserGroup>(), It.IsAny<Guid>()))
            .ReturnsAsync((IUserGroup group, Guid _) => _failingGroupKeys.Contains(group.Key)
                ? Attempt<IUserGroup, UserGroupOperationStatus>.Fail(UserGroupOperationStatus.DuplicateAlias, group)
                : Attempt<IUserGroup, UserGroupOperationStatus>.Succeed(UserGroupOperationStatus.Success, group));
    }

    [Fact]
    public async Task BO3_FailedGroupIsRetriedAlone_AndTheFullSweepNeverRunsAgain()
    {
        var staff = AddGroup("staff");
        var broken = AddGroup("broken");
        _failingGroupKeys.Add(broken.Object.Key);
        var handler = CreateHandler();

        // Run 1: the one-time sweep. "staff" is backfilled, "broken" fails to save and is remembered.
        await RunAsync(handler);

        VerifyUpdates(staff, Times.Once());
        VerifyUpdates(broken, Times.Once());

        // Between startups: the failed save never reached the database, an administrator deliberately strips
        // every Merchello verb from "staff", and a brand-new zero-verb group with Merchello section access appears.
        ResetToZeroVerbs(broken);
        ResetToZeroVerbs(staff);
        var created = AddGroup("created-after-upgrade");

        // Run 2: only the remembered group is retried (and fails again).
        await RunAsync(handler);

        VerifyUpdates(created, Times.Never());
        created.Object.Permissions.Any(MerchelloPermissions.IsMerchelloPermission).ShouldBeFalse();
        VerifyUpdates(staff, Times.Once());
        staff.Object.Permissions.Any(MerchelloPermissions.IsMerchelloPermission).ShouldBeFalse();
        VerifyUpdates(broken, Times.Exactly(2));
        PendingGroupKeys().ShouldBe([broken.Object.Key]);

        // Run 3: the retry succeeds -> the pending key is cleared and the backfill is complete.
        ResetToZeroVerbs(broken);
        _failingGroupKeys.Clear();
        await RunAsync(handler);

        VerifyUpdates(broken, Times.Exactly(3));
        broken.Object.Permissions.Count(MerchelloPermissions.IsMerchelloPermission).ShouldBe(MerchelloPermissions.All.Count);
        VerifyUpdates(created, Times.Never());
        VerifyUpdates(staff, Times.Once());
        PendingGroupKeys().ShouldBeEmpty();
        _keyValues.GetValueOrDefault(EnsureMerchelloPermissionsHandler.KeyValueKey).ShouldBe("true");

        // Run 4: nothing left to do, even though zero-verb Merchello groups exist.
        _userGroupService.Invocations.Clear();
        await RunAsync(handler);

        _userGroupService.Invocations.ShouldBeEmpty();
    }

    [Fact]
    public async Task BO3_PendingGroupResolvedOrDeletedInTheMeantime_IsDroppedWithoutBeingOverwritten()
    {
        var configuredByAdmin = AddGroup("configured-by-admin");
        var deleted = AddGroup("deleted");
        _failingGroupKeys.Add(configuredByAdmin.Object.Key);
        _failingGroupKeys.Add(deleted.Object.Key);
        var handler = CreateHandler();

        await RunAsync(handler);
        PendingGroupKeys().ShouldBe([configuredByAdmin.Object.Key, deleted.Object.Key], ignoreOrder: true);

        // An administrator has since given the first group exactly one verb, and removed the second group.
        ResetToZeroVerbs(configuredByAdmin);
        configuredByAdmin.Object.Permissions.Add(MerchelloPermissions.Orders.Read);
        _groups.Remove(deleted.Object.Key);
        _failingGroupKeys.Clear();

        await RunAsync(handler);

        VerifyUpdates(configuredByAdmin, Times.Once());
        configuredByAdmin.Object.Permissions.Where(MerchelloPermissions.IsMerchelloPermission)
            .ShouldBe([MerchelloPermissions.Orders.Read]);
        PendingGroupKeys().ShouldBeEmpty();
        _keyValues.GetValueOrDefault(EnsureMerchelloPermissionsHandler.KeyValueKey).ShouldBe("true");
    }

    [Fact]
    public async Task BO3_ManyFailedGroups_AreAllRemembered_AndOnlyThoseAreRetried()
    {
        // umbracoKeyValue.value is an unbounded (NVARCHAR(MAX)/TEXT) column, so every failed group key is kept.
        var backfilled = AddGroup("backfilled");
        var failing = Enumerable.Range(1, 12).Select(i => AddGroup($"broken-{i}")).ToList();
        foreach (var group in failing)
        {
            _failingGroupKeys.Add(group.Object.Key);
        }

        var handler = CreateHandler();

        await RunAsync(handler);

        PendingGroupKeys().ShouldBe(failing.Select(g => g.Object.Key), ignoreOrder: true);
        _keyValues.GetValueOrDefault(EnsureMerchelloPermissionsHandler.KeyValueKey).ShouldBe("true");

        foreach (var group in failing)
        {
            ResetToZeroVerbs(group);
        }

        ResetToZeroVerbs(backfilled);
        var created = AddGroup("created-after-upgrade");
        _failingGroupKeys.Clear();
        _userGroupService.Invocations.Clear();

        await RunAsync(handler);

        VerifyUpdates(created, Times.Never());
        VerifyUpdates(backfilled, Times.Never());
        foreach (var group in failing)
        {
            VerifyUpdates(group, Times.Once());
        }

        PendingGroupKeys().ShouldBeEmpty();
    }

    private Mock<IUserGroup> AddGroup(string alias)
    {
        var key = Guid.NewGuid();
        var group = new Mock<IUserGroup>();
        group.SetupGet(g => g.Key).Returns(key);
        group.SetupGet(g => g.Alias).Returns(alias);
        group.SetupGet(g => g.AllowedSections).Returns([Merchello.Core.Constants.Sections.Merchello]);
        group.SetupGet(g => g.Permissions).Returns(new HashSet<string>(["A"], StringComparer.OrdinalIgnoreCase));
        _groups[key] = group;
        return group;
    }

    /// <summary>Simulates the group as persisted: no Merchello verb at all (a failed save or a deliberate strip).</summary>
    private static void ResetToZeroVerbs(Mock<IUserGroup> group)
    {
        group.Object.Permissions.Clear();
        group.Object.Permissions.Add("A");
    }

    private void VerifyUpdates(Mock<IUserGroup> group, Times times) =>
        _userGroupService.Verify(s => s.UpdateAsync(group.Object, It.IsAny<Guid>()), times);

    private List<Guid> PendingGroupKeys() =>
        (_keyValues.GetValueOrDefault(PendingKey) ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Guid.Parse)
            .ToList();

    private EnsureMerchelloPermissionsHandler CreateHandler()
    {
        var keyValueService = new Mock<IKeyValueService>();
        keyValueService
            .Setup(k => k.GetValue(It.IsAny<string>()))
            .Returns((string key) => _keyValues.GetValueOrDefault(key));
        keyValueService
            .Setup(k => k.SetValue(It.IsAny<string>(), It.IsAny<string>()))
            .Callback((string key, string value) => _keyValues[key] = value);

        var runtimeState = new Mock<IRuntimeState>();
        runtimeState.SetupGet(r => r.Level).Returns(RuntimeLevel.Run);

        return new EnsureMerchelloPermissionsHandler(
            _userGroupService.Object,
            keyValueService.Object,
            runtimeState.Object,
            NullLogger<EnsureMerchelloPermissionsHandler>.Instance);
    }

    private static Task RunAsync(EnsureMerchelloPermissionsHandler handler) =>
        handler.HandleAsync(new UmbracoApplicationStartedNotification(false), CancellationToken.None);
}
