using Merchello.Core.Data;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// Wave 3 regression tests for MEM-07: chunked ExecuteDeleteAsync pruning in
/// ProtocolSessionStore and UcpIdempotencyStore across >500 expired rows.
/// </summary>
[Collection("Integration Tests")]
public class Wave3ProtocolPruningTests
{
    private readonly ServiceTestFixture _fixture;
    private readonly IProtocolSessionStore _sessionStore;
    private readonly IUcpIdempotencyStore _idempotencyStore;
    private readonly IEFCoreScopeProvider<MerchelloDbContext> _scopeProvider;

    public Wave3ProtocolPruningTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _sessionStore = fixture.GetService<IProtocolSessionStore>();
        _idempotencyStore = fixture.GetService<IUcpIdempotencyStore>();
        _scopeProvider = fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
    }

    [Fact]
    public async Task ProtocolSessionStore_PruneExpiredAsync_DeletesMoreThan500ExpiredAndKeepsActiveAndGraceRows()
    {
        const int expiredCount = 520;
        var now = DateTimeOffset.UtcNow;
        List<Guid> retainedIds = [];

        using (var seedScope = _scopeProvider.CreateScope())
        {
            await seedScope.ExecuteWithContextAsync<bool>(async db =>
            {
                for (var i = 0; i < expiredCount; i++)
                {
                    db.ProtocolSessions.Add(new ProtocolSession
                    {
                        Id = Guid.NewGuid(),
                        Protocol = ProtocolAliases.Ucp,
                        SessionType = "checkout",
                        AgentId = $"https://agent.example.com/{i}",
                        Status = ProtocolSessionStatuses.Incomplete,
                        StateJson = """{"payload":"large-state"}""",
                        CreatedAtUtc = now.AddDays(-10),
                        UpdatedAtUtc = now.AddDays(-10),
                        ExpiresAtUtc = now.AddDays(-8).AddMinutes(-i)
                    });
                }

                // 3 active sessions + 2 recently expired sessions still inside the 7-day grace window
                DateTimeOffset[] retainedExpiries =
                [
                    now.AddHours(6),
                    now.AddHours(1),
                    now.AddMinutes(30),
                    now.AddDays(-1),
                    now.AddDays(-6)
                ];

                foreach (var expiry in retainedExpiries)
                {
                    var id = Guid.NewGuid();
                    retainedIds.Add(id);
                    db.ProtocolSessions.Add(new ProtocolSession
                    {
                        Id = id,
                        Protocol = ProtocolAliases.Ucp,
                        SessionType = "checkout",
                        AgentId = "https://agent.example.com/active",
                        Status = ProtocolSessionStatuses.Incomplete,
                        StateJson = """{"payload":"keep"}""",
                        CreatedAtUtc = now.AddDays(-6),
                        UpdatedAtUtc = now,
                        ExpiresAtUtc = expiry
                    });
                }

                await db.SaveChangesAsync();
                return true;
            });
            seedScope.Complete();
        }

        // Act
        var deleted = await _sessionStore.PruneExpiredAsync();

        // Assert
        deleted.ShouldBe(expiredCount);

        using var verifyScope = _scopeProvider.CreateScope();
        var remainingIds = await verifyScope.ExecuteWithContextAsync(async db =>
            await db.ProtocolSessions.AsNoTracking().Select(s => s.Id).ToListAsync());
        verifyScope.Complete();

        remainingIds.Count.ShouldBe(retainedIds.Count);
        remainingIds.ShouldBe(retainedIds, ignoreOrder: true);
    }

    [Fact]
    public async Task UcpIdempotencyStore_PruneExpiredAsync_DeletesMoreThan500ExpiredAndKeepsActiveRows()
    {
        const int expiredCount = 520;
        var now = DateTimeOffset.UtcNow;
        List<Guid> activeIds = [];

        using (var seedScope = _scopeProvider.CreateScope())
        {
            await seedScope.ExecuteWithContextAsync<bool>(async db =>
            {
                for (var i = 0; i < expiredCount; i++)
                {
                    db.ProtocolIdempotencyRecords.Add(new ProtocolIdempotencyRecord
                    {
                        Id = Guid.NewGuid(),
                        CompositeKeyHash = $"expired-hash-{i:D6}-{Guid.NewGuid():N}",
                        Protocol = ProtocolAliases.Ucp,
                        AgentId = "https://agent.example.com/profile",
                        HttpMethod = "POST",
                        RequestPath = "/api/v1/checkout-sessions",
                        IdempotencyKey = $"expired-key-{i}",
                        RequestBodyHash = "abc123",
                        State = "completed",
                        StatusCode = 201,
                        ResponseContentType = "application/json",
                        ResponseBody = """{"id":"old"}""",
                        CreatedAtUtc = now.AddDays(-3),
                        ExpiresAtUtc = now.AddMinutes(-5 - i)
                    });
                }

                for (var i = 0; i < 5; i++)
                {
                    var id = Guid.NewGuid();
                    activeIds.Add(id);
                    db.ProtocolIdempotencyRecords.Add(new ProtocolIdempotencyRecord
                    {
                        Id = id,
                        CompositeKeyHash = $"active-hash-{i:D6}-{Guid.NewGuid():N}",
                        Protocol = ProtocolAliases.Ucp,
                        AgentId = "https://agent.example.com/profile",
                        HttpMethod = "POST",
                        RequestPath = "/api/v1/checkout-sessions",
                        IdempotencyKey = $"active-key-{i}",
                        RequestBodyHash = "xyz789",
                        State = "completed",
                        StatusCode = 201,
                        ResponseContentType = "application/json",
                        ResponseBody = """{"id":"active"}""",
                        CreatedAtUtc = now.AddHours(-1),
                        ExpiresAtUtc = now.AddHours(24 + i)
                    });
                }

                await db.SaveChangesAsync();
                return true;
            });
            seedScope.Complete();
        }

        // Act
        var deleted = await _idempotencyStore.PruneExpiredAsync();

        // Assert
        deleted.ShouldBe(expiredCount);

        using var verifyScope = _scopeProvider.CreateScope();
        var remainingIds = await verifyScope.ExecuteWithContextAsync(async db =>
            await db.ProtocolIdempotencyRecords.AsNoTracking().Select(r => r.Id).ToListAsync());
        verifyScope.Complete();

        remainingIds.Count.ShouldBe(activeIds.Count);
        remainingIds.ShouldBe(activeIds, ignoreOrder: true);
    }
}
