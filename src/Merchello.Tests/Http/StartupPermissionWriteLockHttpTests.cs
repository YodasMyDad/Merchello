using System.Diagnostics;
using Merchello.Composers;
using Merchello.Core.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Scoping;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using Xunit;
using MerchelloConstants = Merchello.Core.Constants;
using UmbracoConstants = Umbraco.Cms.Core.Constants;

namespace Merchello.Tests.Http;

/// <summary>
/// During a first start uSync writes to the database at the moment that Merchello gives permissions to user groups.
/// Umbraco reads before it writes there, and on SQLite the write then waited 30 seconds and failed.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class StartupPermissionWriteLockHttpTests(MerchelloHttpFixture fixture)
{
    private readonly IUserGroupService _userGroupService = fixture.Services.GetRequiredService<IUserGroupService>();
    private readonly ICoreScopeProvider _coreScopeProvider = fixture.Services.GetRequiredService<ICoreScopeProvider>();
    private readonly IKeyValueService _keyValueService = fixture.Services.GetRequiredService<IKeyValueService>();
    private readonly string _otherWriterKey = $"Merchello.Tests.{Guid.NewGuid():N}";
    private readonly IRuntimeState _runtimeState = fixture.Services.GetRequiredService<IRuntimeState>();
    private Task? _otherWriter;

    [Fact]
    public async Task PermissionBackfill_WhileAnotherWriterCommits_DoesNotStall()
    {
        var group = await CreateGroupAsync(MerchelloPermissions.Discounts.Write);
        var keyValues = new Dictionary<string, string?>
        {
            [EnsureMerchelloPermissionsHandler.KeyValueKey] = "true",
            [EnsureMerchelloPermissionsHandler.KeyValueKeyV2] = "true",
            [EnsureMerchelloPermissionsHandler.KeyValueKeyV3] = "true",
            [EnsureMerchelloPermissionsHandler.PendingKeyValueKeyV3] = group.Key.ToString()
        };

        await RunAsync(new EnsureMerchelloPermissionsHandler(
            CreateUserGroupServiceWithOtherWriter(group),
            CreateKeyValueService(keyValues),
            _runtimeState,
            NullLogger<EnsureMerchelloPermissionsHandler>.Instance,
            null,
            _coreScopeProvider));

        (await _userGroupService.GetAsync(group.Key))!.Permissions.ShouldContain(MerchelloPermissions.GiftCards.Manage);
        keyValues[EnsureMerchelloPermissionsHandler.PendingKeyValueKeyV3].ShouldBeEmpty();
    }

    [Fact]
    public async Task AdministratorAccess_WhileAnotherWriterCommits_DoesNotStall()
    {
        var group = await CreateGroupAsync();

        await RunAsync(new EnsureAdminSectionAccessHandler(
            CreateUserGroupServiceWithOtherWriter(group),
            CreateKeyValueService([]),
            _runtimeState,
            NullLogger<EnsureAdminSectionAccessHandler>.Instance,
            null,
            _coreScopeProvider));

        var saved = (await _userGroupService.GetAsync(group.Key))!;
        saved.Permissions.ShouldBe(MerchelloPermissions.All, ignoreOrder: true);
        saved.AllowedSections.ShouldContain(MerchelloConstants.Sections.Merchello);
    }

    private async Task RunAsync(INotificationAsyncHandler<UmbracoApplicationStartingNotification> handler)
    {
        var watch = Stopwatch.StartNew();
        await handler.HandleAsync(new UmbracoApplicationStartingNotification(RuntimeLevel.Run, false), CancellationToken.None);
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(20));

        // The other writer had to wait, and could then write.
        await _otherWriter.ShouldNotBeNull().WaitAsync(TimeSpan.FromSeconds(20));
        _keyValueService.GetValue(_otherWriterKey).ShouldBe("written");
    }

    /// <summary>Umbraco's own service, with another connection that writes between the first read and the write.</summary>
    private IUserGroupService CreateUserGroupServiceWithOtherWriter(IUserGroup group)
    {
        var service = new Mock<IUserGroupService>();
        service.Setup(x => x.GetAsync(group.Key)).Returns(() => _userGroupService.GetAsync(group.Key));
        service.Setup(x => x.GetAsync(UmbracoConstants.Security.AdminGroupAlias)).Returns(() => _userGroupService.GetAsync(group.Key));
        service.Setup(x => x.UpdateAsync(It.IsAny<IUserGroup>(), It.IsAny<Guid>())).Returns(async (IUserGroup changed, Guid userKey) =>
        {
            using var scope = _coreScopeProvider.CreateCoreScope();
            _keyValueService.GetValue(_otherWriterKey);
            using (ExecutionContext.SuppressFlow())
            {
                _otherWriter = Task.Run(() => _keyValueService.SetValue(_otherWriterKey, "written"));
            }

            await Task.WhenAny(_otherWriter, Task.Delay(TimeSpan.FromSeconds(1)));
            var result = await _userGroupService.UpdateAsync(changed, userKey);
            scope.Complete();
            return result;
        });
        return service.Object;
    }

    private static IKeyValueService CreateKeyValueService(Dictionary<string, string?> values)
    {
        var service = new Mock<IKeyValueService>();
        service.Setup(x => x.GetValue(It.IsAny<string>())).Returns((string key) => values.GetValueOrDefault(key));
        service.Setup(x => x.SetValue(It.IsAny<string>(), It.IsAny<string>())).Callback((string key, string value) => values[key] = value);
        return service.Object;
    }

    private async Task<IUserGroup> CreateGroupAsync(params string[] permissions)
    {
        var alias = $"group{Guid.NewGuid():N}";
        var group = new UserGroup(fixture.Services.GetRequiredService<IShortStringHelper>())
        {
            Name = alias,
            Alias = alias,
            Permissions = permissions.ToHashSet()
        };
        var created = await _userGroupService.CreateAsync(group, UmbracoConstants.Security.SuperUserKey);
        created.Success.ShouldBeTrue(created.Status.ToString());
        return group;
    }
}
