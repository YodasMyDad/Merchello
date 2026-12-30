using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Services;

/// <summary>
/// Staff type the day on which a payment arrived. The Backoffice sends an earlier day as noon in UTC, which can still lie
/// ahead for a shop far to the east.
/// </summary>
[Collection("Integration Tests")]
public class ManualPaymentDateTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DateReceived_IsNeverInTheFuture(bool isBatch)
    {
        var tomorrow = DateTime.UtcNow.AddDays(1);

        (await PayAsync(tomorrow, isBatch)).ShouldBe(DateTime.UtcNow, TimeSpan.FromMinutes(1));
        (await PayAsync(tomorrow.Date, isBatch)).ShouldBe(DateTime.UtcNow, TimeSpan.FromMinutes(1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EarlierMoment_IsKept(bool isBatch)
    {
        var noon = DateTime.UtcNow.Date.AddDays(-3).AddHours(12);

        (await PayAsync(noon, isBatch)).ShouldBe(noon);
    }

    private async Task<DateTime> PayAsync(DateTime received, bool isBatch)
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var data = fixture.CreateDataBuilder();
        var invoice = data.CreateInvoice(total: 100m);
        await data.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        var payments = fixture.GetService<IPaymentService>();

        var success = isBatch
            ? (await payments.BatchMarkAsPaidAsync(new BatchMarkAsPaidParameters { InvoiceIds = [invoice.Id], PaymentMethod = "Bank", DateReceived = received })).Success
            : (await payments.RecordManualPaymentAsync(new RecordManualPaymentParameters { InvoiceId = invoice.Id, Amount = 100m, PaymentMethod = "Bank", DateReceived = received })).Success;

        success.ShouldBeTrue();
        await using var db = fixture.CreateDbContext();
        return (await db.Payments.AsNoTracking().SingleAsync()).DateCreated;
    }
}
