using System.Text.Json;
using Merchello.Core.ApiKeys.Handlers;
using Merchello.Core.ApiKeys.Models;
using Merchello.Core.Authorization;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Xunit;

namespace Merchello.Tests.ApiKeys;

/// <summary>
/// API keys that could change gift cards before the gift card permissions existed can still do that after the upgrade.
/// </summary>
[Collection("Integration Tests")]
public class ApiKeyGiftCardPermissionBackfillTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly Dictionary<string, string> _keyValues = [];

    public ApiKeyGiftCardPermissionBackfillTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task KeysWithDiscountsWrite_GetBothPermissionsOnce()
    {
        await AddKeyAsync("erp", MerchelloPermissions.Orders.Read, MerchelloPermissions.Discounts.Write);
        await AddKeyAsync("reports", MerchelloPermissions.Discounts.Read);

        await StartSiteAsync();

        (await GetPermissionsAsync("erp")).ShouldBe(
        [
            MerchelloPermissions.Orders.Read,
            MerchelloPermissions.Discounts.Write,
            MerchelloPermissions.GiftCards.Manage,
            MerchelloPermissions.GiftCards.ViewCodes
        ]);
        (await GetPermissionsAsync("reports")).ShouldBe([MerchelloPermissions.Discounts.Read]);

        // An administrator takes them away, and creates a key without them.
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.CommerceApiKeys.SingleAsync(k => k.Name == "erp")).PermissionsJson =
                JsonSerializer.Serialize(new[] { MerchelloPermissions.Discounts.Write });
            await db.SaveChangesAsync();
        }

        await AddKeyAsync("new", MerchelloPermissions.Discounts.Write);
        await StartSiteAsync();

        (await GetPermissionsAsync("erp")).ShouldBe([MerchelloPermissions.Discounts.Write]);
        (await GetPermissionsAsync("new")).ShouldBe([MerchelloPermissions.Discounts.Write]);
    }

    private async Task StartSiteAsync()
    {
        var keyValues = new Mock<IKeyValueService>();
        keyValues.Setup(k => k.GetValue(It.IsAny<string>())).Returns((string key) => _keyValues.GetValueOrDefault(key));
        keyValues.Setup(k => k.SetValue(It.IsAny<string>(), It.IsAny<string>())).Callback((string key, string value) => _keyValues[key] = value);
        var handler = ActivatorUtilities.CreateInstance<EnsureApiKeyGiftCardPermissionsHandler>(
            _fixture.GetService<IServiceProvider>(),
            keyValues.Object,
            Mock.Of<IRuntimeState>(r => r.Level == RuntimeLevel.Run));

        await handler.HandleAsync(new UmbracoApplicationStartingNotification(RuntimeLevel.Run, false), CancellationToken.None);
        _keyValues.ShouldContainKey(EnsureApiKeyGiftCardPermissionsHandler.BackfillStateKey);
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task AddKeyAsync(string name, params string[] permissions)
    {
        await using var db = _fixture.CreateDbContext();
        db.CommerceApiKeys.Add(new CommerceApiKey
        {
            Name = name,
            KeyPrefix = $"mk_live_{name}",
            KeySalt = "salt",
            KeyHash = name,
            PermissionsJson = JsonSerializer.Serialize(permissions)
        });
        await db.SaveChangesAsync();
    }

    private async Task<List<string>> GetPermissionsAsync(string name)
    {
        await using var db = _fixture.CreateDbContext();
        return JsonSerializer.Deserialize<List<string>>(await db.CommerceApiKeys.Where(k => k.Name == name).Select(k => k.PermissionsJson).SingleAsync())!;
    }
}
