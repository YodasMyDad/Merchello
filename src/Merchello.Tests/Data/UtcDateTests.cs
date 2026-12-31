using System.Reflection;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Payments.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Protocols.UCP.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Tax.Providers.BuiltIn;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Locality.Models;
using Merchello.Core.Webhooks.Handlers;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Data;

/// <summary>
/// The database keeps a date without saying that it is UTC. If a date is read without that mark, an API answer or a webhook has
/// no "Z", the browser takes it for local time, and code that converts it to UTC moves it by the offset of the server.
/// </summary>
[Collection("Integration Tests")]
public class UtcDateTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    /// <summary>In the first hour of a month, and one hour ahead of UTC in the United Kingdom.</summary>
    private static readonly DateTime FirstOfJuly = new(2026, 7, 1, 0, 30, 0, DateTimeKind.Utc);

    [Fact]
    public void EveryDateOfTheModel_IsReadAsUtc()
    {
        using var db = fixture.CreateDbContext();

        var dates = db.Model.GetEntityTypes()
            .SelectMany(type => type.GetProperties())
            .Where(property => (Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType) == typeof(DateTime))
            .ToList();

        dates.Count.ShouldBeGreaterThan(200);
        dates
            .Where(date => date.GetValueConverter()?.ConvertFromProvider(new DateTime(2026, 7, 1)) is not DateTime { Kind: DateTimeKind.Utc })
            .Select(date => $"{date.DeclaringType.DisplayName()}.{date.Name}")
            .ShouldBeEmpty();
    }

    [Fact]
    public async Task OrderReadFromTheDatabase_HasUtcDates()
    {
        var invoice = await SaveOrderAsync();
        var order = invoice.Orders!.Single();

        object[] records = [invoice, order, order.Shipments!.Single(), invoice.Payments!.Single()];
        foreach (var record in records)
        {
            var dates = record.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(property => property.GetMethod?.GetParameters().Length == 0)
                .Select(property => (property.Name, Value: property.GetValue(record) as DateTime?))
                .Where(property => property.Value.HasValue)
                .ToList();
            dates.ShouldNotBeEmpty();
            dates.Where(date => date.Value!.Value.Kind != DateTimeKind.Utc).Select(date => $"{record.GetType().Name}.{date.Name}").ShouldBeEmpty();
        }

        invoice.DateCreated.ShouldBe(FirstOfJuly);
        JsonSerializer.Serialize(invoice.DateCreated).ShouldBe("\"2026-07-01T00:30:00Z\"");
    }

    [Fact]
    public async Task Webhook_SaysThatItsDatesAreUtc()
    {
        var bodies = new List<string>();
        var webhooks = new Mock<IWebhookService>();
        webhooks
            .Setup(service => service.QueueDeliveryAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback((string _, object payload, Guid? _, string? _, CancellationToken _) => bodies.Add(JsonSerializer.Serialize(payload, JsonSerializerOptions.Web)))
            .ReturnsAsync(Guid.NewGuid());
        var handler = new WebhookNotificationHandler(webhooks.Object, Options.Create(new WebhookSettings()), NullLogger<WebhookNotificationHandler>.Instance);

        await handler.HandleAsync(new InvoiceSavedNotification(await SaveOrderAsync()), CancellationToken.None);

        bodies.ShouldHaveSingleItem().ShouldContain("\"dateCreated\":\"2026-07-01T00:30:00Z\"");
    }

    [Fact]
    public async Task OrderEventsOfAnAgent_HaveTheTimeOfTheShipment()
    {
        var mapper = new UcpOrderMapper(fixture.GetService<ICurrencyService>());

        var order = mapper.MapInvoiceToUcpOrder(await SaveOrderAsync(), "2026-01-11", "https://shop.example");

        order.ToJsonString().ShouldContain("\"occurred_at\":\"2026-07-01T00:30:00.0000000Z\"");
    }

    /// <summary>A sale in the first hour of July belongs in the tax return of July.</summary>
    [Fact]
    public async Task TaxJar_GetsTheDayOfTheSale()
    {
        var invoice = await SaveOrderAsync();
        var bodies = new List<string>();
        using var client = new HttpClient(new StubHandler(bodies));
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(factory => factory.CreateClient("TaxJar")).Returns(client);
        var provider = new TaxJarTaxProvider(fixture.GetService<ICurrencyService>(), clients.Object, logger: null, storeSettingsService: null, exchangeRateCache: null);
        await provider.ConfigureAsync(new TaxProviderConfiguration(new Dictionary<string, string>
        {
            ["apiToken"] = "tj_sandbox_token_123",
            ["environment"] = "sandbox",
            ["fromCountry"] = "US",
            ["fromState"] = "CA",
            ["fromZip"] = "94111",
            ["recordTransactions"] = "true"
        }));

        var result = await provider.CommitTransactionAsync(new TaxTransactionCommitRequest
        {
            InvoiceId = invoice.Id,
            InvoiceNumber = invoice.InvoiceNumber,
            TransactionId = invoice.InvoiceNumber,
            TransactionDateUtc = invoice.DateCreated,
            CurrencyCode = "USD",
            SubTotal = 100m,
            TotalTax = 8m,
            ShippingAddress = new Address { CountryCode = "US", CountyState = new CountyState { RegionCode = "CA" }, PostalCode = "90001", TownCity = "Los Angeles" },
            LineItems = []
        });

        result.Success.ShouldBeTrue(result.ErrorMessage);
        bodies.ShouldContain(body => body.Contains("\"transaction_date\":\"2026-07-01\""), string.Join("\n", bodies));
    }

    /// <summary>JSON with an offset such as +01:00 becomes a local time of the server.</summary>
    [Fact]
    public async Task LocalTime_IsSavedAsUtc()
    {
        var data = Reset();
        var invoice = data.CreateInvoice();
        invoice.DateCreated = FirstOfJuly.ToLocalTime();
        await data.SaveChangesAsync();
        await using var db = fixture.CreateDbContext();

        (await db.Invoices.AsNoTracking().SingleAsync()).DateCreated.ShouldBe(FirstOfJuly);
        (await db.Invoices.CountAsync(i => i.DateCreated == FirstOfJuly.ToLocalTime())).ShouldBe(1);
    }

    [Fact]
    public void NewProduct_IsCreatedInUtc()
    {
        var product = new Product();

        foreach (var date in new[] { product.DateCreated, product.DateUpdated })
        {
            date.Kind.ShouldBe(DateTimeKind.Utc);
            date.ShouldBe(DateTime.UtcNow, TimeSpan.FromMinutes(1));
        }
    }

    /// <summary>An order that was placed, paid, sent and delivered at that time.</summary>
    private async Task<Invoice> SaveOrderAsync()
    {
        var data = Reset();
        var invoice = data.CreateInvoiceWithOrders();
        invoice.DateCreated = invoice.DateUpdated = FirstOfJuly;
        invoice.DueDate = FirstOfJuly.AddDays(14);
        data.CreatePayment(invoice).DateCreated = FirstOfJuly;
        var shipment = data.CreateShipment(invoice.Orders!.Single());
        shipment.DateCreated = FirstOfJuly;
        shipment.ShippedDate = shipment.ActualDeliveryDate = FirstOfJuly;
        await data.SaveChangesAsync();
        await using var db = fixture.CreateDbContext();
        return await db.Invoices
            .AsNoTracking()
            .Include(i => i.Payments)
            .Include(i => i.Orders)!.ThenInclude(o => o.Shipments)
            .Include(i => i.Orders)!.ThenInclude(o => o.LineItems)
            .SingleAsync(i => i.Id == invoice.Id);
    }

    private TestDataBuilder Reset()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        return fixture.CreateDataBuilder();
    }

    private sealed class StubHandler(List<string> bodies) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            bodies.Add(request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(System.Net.HttpStatusCode.Created)
            {
                Content = new StringContent("""{ "order": { "transaction_id": "INV-1" } }""", System.Text.Encoding.UTF8, "application/json")
            };
        }
    }
}
