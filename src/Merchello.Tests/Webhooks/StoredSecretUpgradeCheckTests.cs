using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.Webhooks;

/// <summary>
/// The query that a shop runs before it goes back to an older version.
/// </summary>
[Collection("Integration Tests")]
public class StoredSecretUpgradeCheckTests(ServiceTestFixture fixture, ITestOutputHelper output)
{
    [Fact]
    public async Task CheckQuery_FindsExactlyTheRowsTheOldVersionWouldSendWrong()
    {
        fixture.ResetDatabase();
        await using var db = fixture.CreateDbContext();
        OutboundDelivery Row(string topic, OutboundDeliveryStatus status, string? body, string? subject) => new()
        {
            DeliveryType = subject == null ? OutboundDeliveryType.Webhook : OutboundDeliveryType.Email, Topic = topic, EntityId = Guid.NewGuid(),
            Status = status, RequestBody = body, EmailSubject = subject
        };
        db.OutboundDeliveries.AddRange(
            Row("yes-1", OutboundDeliveryStatus.Pending, "dp::v1::abc", null),
            Row("yes-2", OutboundDeliveryStatus.Sending, "dp::v1::abc", null),
            Row("yes-3", OutboundDeliveryStatus.Retrying, null, "Your gift card [hidden]"),
            Row("no-1", OutboundDeliveryStatus.Succeeded, "dp::v1::abc", null),
            Row("no-2", OutboundDeliveryStatus.Pending, "{\"a\":1}", null),
            Row("no-3", OutboundDeliveryStatus.Pending, null, "hidden dine deal i"),
            Row("no-4", OutboundDeliveryStatus.Abandoned, null, "[hidden]"));
        await db.SaveChangesAsync();
        var found = await db.Database.SqlQueryRaw<string>(
            "SELECT Topic AS Value FROM merchelloOutboundDeliveries WHERE Status IN (0, 1, 4) AND (RequestBody LIKE 'dp::v1::%' OR EmailSubject <> REPLACE(EmailSubject, '[hidden]', ''))").ToListAsync();
        output.WriteLine($"{db.Database.ProviderName}: {string.Join(", ", found)}; {string.Join(",", Enum.GetValues<OutboundDeliveryStatus>().Select(s => $"{s}={(int)s}"))}");
        found.Order().ShouldBe(["yes-1", "yes-2", "yes-3"]);
    }
}
