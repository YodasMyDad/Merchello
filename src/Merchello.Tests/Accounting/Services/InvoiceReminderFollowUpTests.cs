using System.Collections.Concurrent;
using System.Globalization;
using Merchello.Core.Accounting;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Customers.Models;
using Merchello.Core.Data;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Accounting.Services;

/// <summary>
/// The second and later reminders for an overdue invoice. Until 2.14.2, 3.14.2 and 4.14.1 none was ever sent, so after an upgrade a shop
/// can have many that are late.
/// </summary>
[Collection("Integration Tests")]
public class InvoiceReminderFollowUpTests : IClassFixture<ServiceTestFixture>
{
    private const string CountKey = "InvoiceReminder:OverdueCount";
    private const string LastSentKey = "InvoiceReminder:LastOverdueSent";

    private readonly ServiceTestFixture _fixture;
    private readonly TestDataBuilder _builder;
    private readonly ConcurrentQueue<string> _warnings = [];
    private readonly List<(string Invoice, int Number)> _sent = [];

    public InvoiceReminderFollowUpTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _builder = _fixture.CreateDataBuilder();
    }

    /// <summary>The text is what 2.14.2, and 1.x with a number as count, left in the database.</summary>
    [Theory]
    [InlineData("\"1\"", 8, 2)]
    [InlineData("\"1\"", 6, null)] // the interval is 7 days
    [InlineData("\"2\"", 8, 3)]
    [InlineData("\"3\"", 8, null)] // the maximum
    [InlineData("1", 8, 2)]
    [InlineData("\"1\"", 400, 2)]
    public async Task InvoiceWithAReminderFromAnEarlierVersion_GetsTheNextOneAfterTheInterval(string count, int sentDaysAgo, int? expected)
    {
        var invoice = Overdue("ONE", dueDaysAgo: 420);
        await _builder.SaveChangesAsync();
        var sentAt = DateTime.UtcNow.AddDays(-sentDaysAgo).ToString("O", CultureInfo.InvariantCulture);
        var json = $$"""{"{{CountKey}}":{{count}},"{{LastSentKey}}":"{{sentAt}}"}""";
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Database.ExecuteSqlAsync($"UPDATE merchelloInvoices SET ExtendedData = {json} WHERE Id = {invoice.Id}")).ShouldBe(1);
        }

        var result = await RunAsync();

        _warnings.ShouldBeEmpty();
        result.OverdueRemindersSent.ShouldBe(expected == null ? 0 : 1);
        _sent.Select(s => (int?)s.Number).ShouldBe(expected == null ? [] : [expected]);
        (await RunAsync()).OverdueRemindersSent.ShouldBe(0, "the interval starts again");
    }

    [Fact]
    public async Task OverdueInvoice_GetsEveryReminderOfItsCourse_AndNoMore()
    {
        Overdue("ONE", dueDaysAgo: 1);
        await _builder.SaveChangesAsync();

        for (var day = 0; day < 40; day++)
        {
            await RunAsync();
            await LetADayPassAsync();
        }

        _warnings.ShouldBeEmpty();
        _sent.Select(s => s.Number).ShouldBe([1, 2, 3]);
    }

    [Fact]
    public async Task InvoiceThatIsDueSoon_IsAnnouncedOnce_WithoutErrors()
    {
        var invoice = Overdue("SOON", dueDaysAgo: -3);
        invoice.ExtendedData["InvoiceReminder:LastSent"] = DateTime.UtcNow.AddDays(-2).ToString("O", CultureInfo.InvariantCulture);
        await _builder.SaveChangesAsync();

        (await RunAsync()).DueSoonRemindersSent.ShouldBe(0);

        _warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task ManyLateReminders_AreSpreadOverTheDays_OldestInvoiceFirst_AndHoldNothingElseUp()
    {
        for (var i = 0; i < 70; i++)
        {
            Overdue($"LATE-{i:00}", dueDaysAgo: 300 - i, sentDaysAgo: 200);
        }

        Overdue("ON-TIME", dueDaysAgo: 9, sentDaysAgo: 8);
        Overdue("FIRST", dueDaysAgo: 1);
        await _builder.SaveChangesAsync();

        await RunAsync();
        _warnings.ShouldBeEmpty();
        _sent.Select(s => s.Invoice).ShouldBe(
            ["ON-TIME", "FIRST", .. Enumerable.Range(0, 50).Select(i => $"LATE-{i:00}")]);

        _sent.Clear();
        await LetADayPassAsync();
        await RunAsync();
        _sent.Select(s => s.Invoice).ShouldBe(Enumerable.Range(50, 20).Select(i => $"LATE-{i:00}"));
        _sent.ShouldAllBe(s => s.Number == 2);
    }

    [Fact]
    public async Task CustomerWithSeveralLateInvoices_GetsOneReminderADay()
    {
        var customer = _builder.CreateCustomer("debtor@example.com");
        for (var i = 0; i < 3; i++)
        {
            Overdue($"LATE-{i}", dueDaysAgo: 100 - i, sentDaysAgo: 90, customer: customer);
        }

        Overdue("ON-TIME", dueDaysAgo: 9, sentDaysAgo: 8, customer: customer);
        await _builder.SaveChangesAsync();

        foreach (var expected in new[] { "ON-TIME", "LATE-0", "LATE-1", "LATE-2" })
        {
            await RunAsync();
            await RunAsync(); // after a restart
            _sent.Select(s => s.Invoice).ShouldBe([expected]);
            _sent.Clear();
            await LetADayPassAsync();
        }

        _warnings.ShouldBeEmpty();
    }

    /// <summary>A shop can check every hour. The late ones must not go faster because of that.</summary>
    [Fact]
    public async Task HourlyCheck_SendsAFewLateRemindersEachTime()
    {
        for (var i = 0; i < 10; i++)
        {
            Overdue($"LATE-{i}", dueDaysAgo: 300 - i, sentDaysAgo: 200);
        }

        await _builder.SaveChangesAsync();

        (await RunAsync(checkIntervalHours: 1)).OverdueRemindersSent.ShouldBe(3);
    }

    private Invoice Overdue(string number, int dueDaysAgo, int? sentDaysAgo = null, Customer? customer = null)
    {
        var invoice = _builder.CreateInvoice(customer: customer);
        invoice.InvoiceNumber = number;
        invoice.DueDate = DateTime.UtcNow.AddDays(-dueDaysAgo);
        if (sentDaysAgo != null)
        {
            invoice.ExtendedData[CountKey] = "1";
            invoice.ExtendedData[LastSentKey] = DateTime.UtcNow.AddDays(-sentDaysAgo.Value).ToString("O", CultureInfo.InvariantCulture);
        }

        return invoice;
    }

    private async Task<InvoiceReminderResult> RunAsync(int checkIntervalHours = 24)
    {
        var publisher = new Mock<IMerchelloNotificationPublisher>();
        publisher
            .Setup(p => p.PublishAsync(It.IsAny<InvoiceOverdueNotification>(), It.IsAny<CancellationToken>()))
            .Callback((InvoiceOverdueNotification n, CancellationToken _) =>
                _sent.Add((n.Invoice.InvoiceNumber, n.ReminderNumber)))
            .Returns(Task.CompletedTask);
        return await new InvoiceReminderService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IPaymentService>(),
            publisher.Object,
            new RecordingWarningLogger<InvoiceReminderService>(_warnings)).ProcessRemindersAsync(new InvoiceReminderSettings { CheckIntervalHours = checkIntervalHours });
    }

    private async Task LetADayPassAsync()
    {
        await using var db = _fixture.CreateDbContext();
        foreach (var invoice in await db.Invoices.ToListAsync())
        {
            invoice.DueDate = invoice.DueDate!.Value.AddDays(-1);
            if (invoice.ExtendedData.TryGetValue(LastSentKey, out var value))
            {
                var sentAt = DateTime.Parse(value.UnwrapJsonElement()!.ToString()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                invoice.ExtendedData[LastSentKey] = sentAt.AddDays(-1).ToString("O", CultureInfo.InvariantCulture);
            }
        }

        await db.SaveChangesAsync();
    }
}
