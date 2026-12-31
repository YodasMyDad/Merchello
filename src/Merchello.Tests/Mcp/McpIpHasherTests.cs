using Merchello.Core.ApiKeys.Factories;
using Merchello.Core.ApiKeys.Models;
using Merchello.Core.ApiKeys.Security;
using Merchello.Core.ApiKeys.Services;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Mcp;

[Collection("Integration Tests")]
public class McpIpHasherTests : IClassFixture<ServiceTestFixture>
{
    private const string Address = "203.0.113.7";

    private readonly ServiceTestFixture _fixture;
    private readonly Dictionary<string, string> _keyValues = [];
    private readonly EphemeralDataProtectionProvider _dataProtection = new();

    public McpIpHasherTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public void TheSameAddress_GivesTheSameValue_AfterARestart()
    {
        var first = Hasher().Hash(Address);

        Hasher().Hash($" {Address} ").ShouldBe(first);
        Hasher().Hash("203.0.113.8").ShouldNotBe(first);
        first.ShouldStartWith(McpIpHasher.Prefix);
        first!.Length.ShouldBeLessThanOrEqualTo(45, "AuditTrailEntry.IpAddress has 45 characters");
    }

    [Fact]
    public void TheStoredKey_IsEncrypted_AndTheValueCannotBeMadeWithoutIt()
    {
        var value = Hasher().Hash(Address);
        var stored = _keyValues.ShouldHaveSingleItem().Value;

        _dataProtection.CreateProtector("Merchello.Mcp.IpHashKey.v1").Unprotect(stored).ShouldNotBe(stored);
        // A copy of the database on another site: the same row, other data protection keys
        new McpIpHasher(KeyValues(new Dictionary<string, string>(_keyValues)), new EphemeralDataProtectionProvider())
            .Hash(Address).ShouldNotBe(value);
    }

    [Fact]
    public void AKeyThatCanNoLongerBeRead_IsKept_AndANewOneIsAdded()
    {
        const string lost = "written with lost data protection keys";
        var lostName = McpIpHasher.KeyNamePrefix + "0";
        _keyValues[lostName] = lost;

        var value = Hasher().Hash(Address);

        value.ShouldStartWith(McpIpHasher.Prefix);
        Hasher().Hash(Address).ShouldBe(value);
        _keyValues[lostName].ShouldBe(lost, "another server may still read it");
        _keyValues.Count.ShouldBe(2);
    }

    [Fact]
    public void ServersWithoutSharedDataProtectionKeys_KeepTheirOwnKey()
    {
        var otherDataProtection = new EphemeralDataProtectionProvider();
        var first = Hasher().Hash(Address);
        var second = Hasher(otherDataProtection).Hash(Address);

        // Both restart, twice
        for (var i = 0; i < 2; i++)
        {
            Hasher().Hash(Address).ShouldBe(first);
            Hasher(otherDataProtection).Hash(Address).ShouldBe(second);
        }

        second.ShouldNotBe(first);
        _keyValues.Count.ShouldBe(2);
    }

    [Fact]
    public void ServersThatStartTogether_AndShareTheirDataProtectionKeys_UseTheSameKey()
    {
        // The second server stores its key after the first one looked and before the first one wrote
        var second = new McpIpHasher(KeyValues(_keyValues), _dataProtection) { ReadAgainAfter = TimeSpan.Zero };
        var first = new McpIpHasher(KeyValues(_keyValues, beforeFirstWrite: () => second.Hash(Address)), _dataProtection)
        {
            ReadAgainAfter = TimeSpan.Zero
        };

        first.Hash(Address);

        _keyValues.Count.ShouldBe(2);
        first.Hash(Address).ShouldBe(second.Hash(Address));
        Hasher().Hash(Address).ShouldBe(first.Hash(Address));
    }

    [Fact]
    public void AServerThatLosesItsKeysAtEveryStart_DoesNotFillTheTable()
    {
        for (var i = 0; i < McpIpHasher.MaxStoredKeys + 5; i++)
        {
            Hasher(new EphemeralDataProtectionProvider()).Hash(Address).ShouldStartWith(McpIpHasher.Prefix);
        }

        _keyValues.Count.ShouldBe(McpIpHasher.MaxStoredKeys);
    }

    [Fact]
    public void WithoutADatabase_AddressesAreStillHashedWithAKey()
    {
        var hasher = new McpIpHasher();

        hasher.Hash(Address).ShouldBe(hasher.Hash(Address));
        hasher.Hash(Address).ShouldNotBe(new McpIpHasher().Hash(Address));
        hasher.Hash(" ").ShouldBeNull();
    }

    [Fact]
    public async Task ValuesOfTheReleasedVersion_BecomeKeyedValuesOfTheSameAddress()
    {
        var released = McpCryptoHelper.ComputeSha256Hex(Address);
        await using (var db = _fixture.CreateDbContext())
        {
            db.McpApiKeys.Add(new McpApiKey { Name = "key", KeyPrefix = "p", KeyHash = "h", LastUsedIpHash = released });
            db.McpOAuthClients.Add(new McpOAuthClient { ClientId = "client", ClientName = "Client", RegisteredIpHash = released });
            db.McpOAuthGrants.Add(new McpOAuthGrant
            {
                ClientId = "client",
                ClientName = "Client",
                AccessTokenPrefix = "a",
                AccessTokenHash = "b",
                RefreshTokenHash = "c",
                AccessTokenExpiresAtUtc = DateTime.UtcNow,
                RefreshTokenExpiresAtUtc = DateTime.UtcNow,
                LastUsedIpHash = "unknown text"
            });
            db.AuditTrailEntries.AddRange(
                new AuditTrailEntry { EntityType = "McpApiKey", Source = McpAuditService.AuditSource, IpAddress = $"h:{released[..32]}", ActionDescription = "kept" },
                new AuditTrailEntry { EntityType = "Order", Source = "backoffice", IpAddress = "h:other source" });
            await db.SaveChangesAsync();
        }

        var hasher = Hasher();
        var service = new McpMaintenanceService(_fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(), hasher);

        (await service.ReplaceUnkeyedIpHashesAsync()).ShouldBeGreaterThan(0);
        (await service.ReplaceUnkeyedIpHashesAsync()).ShouldBe(0);

        await using var after = _fixture.CreateDbContext();
        var expected = hasher.Hash(Address);
        (await after.McpApiKeys.SingleAsync()).LastUsedIpHash.ShouldBe(expected);
        (await after.McpOAuthClients.SingleAsync()).RegisteredIpHash.ShouldBe(expected);
        (await after.McpOAuthGrants.SingleAsync()).LastUsedIpHash.ShouldBeNull();
        var entry = await after.AuditTrailEntries.SingleAsync(a => a.Source == McpAuditService.AuditSource);
        entry.IpAddress.ShouldBe(expected);
        entry.ActionDescription.ShouldBe("kept");
        (await after.AuditTrailEntries.SingleAsync(a => a.Source == "backoffice")).IpAddress.ShouldBe("h:other source");
    }

    [Fact]
    public async Task AHashWrittenByAnOldServerLater_IsReplacedInTheNextRunOfTheJob()
    {
        var hasher = Hasher();
        var service = new McpMaintenanceService(_fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(), hasher);
        var services = new ServiceCollection().AddSingleton<IMcpMaintenanceService>(service).BuildServiceProvider();
        var job = new McpMaintenanceJob(
            services.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<ISeedDataInstallationState>(),
            Mock.Of<IRuntimeState>(),
            NullLogger<McpMaintenanceJob>.Instance);
        await using (var db = _fixture.CreateDbContext())
        {
            db.McpApiKeys.Add(new McpApiKey { Name = "key", KeyPrefix = "p", KeyHash = "h" });
            await db.SaveChangesAsync();
        }

        await job.RunCycleAsync(CancellationToken.None);
        await using (var oldServer = _fixture.CreateDbContext())
        {
            (await oldServer.McpApiKeys.SingleAsync()).LastUsedIpHash = McpCryptoHelper.ComputeSha256Hex(Address);
            await oldServer.SaveChangesAsync();
        }

        await job.RunCycleAsync(CancellationToken.None);

        await using var after = _fixture.CreateDbContext();
        (await after.McpApiKeys.SingleAsync()).LastUsedIpHash.ShouldBe(hasher.Hash(Address));
    }

    [Fact]
    public async Task CommerceApiKeys_KeepAKeyedHash_AndOldValuesAreConverted()
    {
        var hasher = Hasher();
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var (rawKey, prefix, salt, hash) = CommerceApiKeyCryptoHelper.GenerateKey();
        var key = new CommerceApiKey { Name = "used", KeyPrefix = prefix, KeySalt = salt, KeyHash = hash };
        var oldKey = new CommerceApiKey { Name = "old", KeyPrefix = "old", KeySalt = salt, KeyHash = "h" };
        oldKey.LastUsedIpHash = McpCryptoHelper.ComputeSha256Hex(Address);
        await using (var db = _fixture.CreateDbContext())
        {
            db.CommerceApiKeys.AddRange(key, oldKey);
            await db.SaveChangesAsync();
        }

        var apiKeys = new CommerceApiKeyService(
            scopeProvider,
            new CommerceApiKeyFactory(),
            new AuditTrailEntryFactory(),
            Mock.Of<IMerchelloPermissionEvaluator>(),
            NullLogger<CommerceApiKeyService>.Instance,
            ipHasher: hasher);

        (await apiKeys.AuthenticateAsync(rawKey, Address)).ShouldNotBeNull();
        await new McpMaintenanceService(scopeProvider, hasher).ReplaceUnkeyedIpHashesAsync();

        await using var after = _fixture.CreateDbContext();
        (await after.CommerceApiKeys.Select(k => k.LastUsedIpHash).ToListAsync()).ShouldBe([hasher.Hash(Address), hasher.Hash(Address)]);
    }

    private McpIpHasher Hasher(IDataProtectionProvider? dataProtection = null) => new(KeyValues(_keyValues), dataProtection ?? _dataProtection);

    private static IKeyValueService KeyValues(Dictionary<string, string> values, Action? beforeFirstWrite = null)
    {
        var service = new Mock<IKeyValueService>();
        service.Setup(s => s.FindByKeyPrefix(It.IsAny<string>()))
            .Returns((string prefix) => values.Where(v => v.Key.StartsWith(prefix, StringComparison.Ordinal)).ToDictionary(v => v.Key, v => (string?)v.Value));
        service.Setup(s => s.SetValue(It.IsAny<string>(), It.IsAny<string>())).Callback((string key, string value) =>
        {
            Interlocked.Exchange(ref beforeFirstWrite, null)?.Invoke();
            values[key] = value;
        });
        return service.Object;
    }
}
