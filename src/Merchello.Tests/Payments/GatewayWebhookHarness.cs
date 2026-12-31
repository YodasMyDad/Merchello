using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Controllers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;

namespace Merchello.Tests.Payments;

/// <summary>
/// Sends a gateway's webhook through the real provider, controller and payment service. The gateway's API is a function.
/// The guard against repeated events lets every one through, because its memory can be lost: what is stored must be right
/// without it.
/// </summary>
internal sealed class GatewayWebhookHarness
{
    private readonly ServiceTestFixture _fixture;

    public GatewayWebhookHarness(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        Published = new RecordingNotificationPublisher(fixture.GetService<IMerchelloNotificationPublisher>());
        Payments = ActivatorUtilities.CreateInstance<PaymentService>(fixture.ServiceProvider, Published);
        Security.Setup(s => s.TryMarkAsProcessingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var http = new Mock<IHttpClientFactory>();
        http.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(new GatewayHandler(this)));
        Http = http.Object;
    }

    public PaymentService Payments { get; }

    public RecordingNotificationPublisher Published { get; }

    public Mock<IWebhookSecurityService> Security { get; } = new();

    public IHttpClientFactory Http { get; }

    /// <summary>Where the shop saves the cards of its customers.</summary>
    public ISavedPaymentMethodService? SavedMethods { get; set; }

    /// <summary>What the gateway's API answers.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage> Gateway { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.NotFound);

    /// <summary>The calls to the gateway's API: method and path.</summary>
    public List<string> Calls { get; } = [];

    public static ICurrencyService Currency { get; } =
        new CurrencyService(Options.Create(new MerchelloSettings { StoreCurrencyCode = "GBP" }));

    public static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body as string ?? JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    public static string HmacHex(string secret, string text) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(text)));

    /// <summary>Makes the provider the one that webhooks and staff actions use.</summary>
    public async Task<T> UseAsync<T>(T provider, Dictionary<string, string> settings, bool isTestMode = true)
        where T : IPaymentProvider
    {
        await provider.ConfigureAsync(new PaymentProviderConfiguration(settings, isTestMode));
        Use(provider, isTestMode);
        return provider;
    }

    public void Use(IPaymentProvider provider, bool isTestMode = true)
    {
        var alias = provider.Metadata.Alias;
        _fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync(alias, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                provider,
                new PaymentProviderSetting { ProviderAlias = alias, DisplayName = alias, IsEnabled = true, IsTestMode = isTestMode }));
    }

    public async Task<Invoice> CreateInvoiceAsync(decimal total = 100m, string currency = "GBP")
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: total);
        invoice.CurrencyCode = currency;
        invoice.StoreCurrencyCode = currency;
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return invoice;
    }

    public async Task<Payment> RecordAsync(
        Invoice invoice,
        string alias,
        string transactionId,
        PaymentCaptureStatus status = PaymentCaptureStatus.Captured,
        decimal? amount = null)
    {
        var result = await Payments.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = alias,
            TransactionId = transactionId,
            Amount = amount ?? invoice.Total,
            CurrencyCode = invoice.CurrencyCode,
            CaptureStatus = status
        });
        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        _fixture.DbContext.ChangeTracker.Clear();
        return result.ResultObject!;
    }

    /// <returns>The HTTP status the gateway gets.</returns>
    public async Task<int> PostAsync(string alias, string payload, Dictionary<string, string>? headers = null, string? url = null)
    {
        var uri = new Uri(url ?? $"https://shop.example/umbraco/merchello/webhooks/payments/{alias}");
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.20");
        context.Request.Method = "POST";
        context.Request.Host = new HostString(uri.Host);
        context.Request.Path = uri.AbsolutePath;
        context.Request.QueryString = new QueryString(uri.Query);
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(payload));
        foreach (var (name, value) in headers ?? [])
        {
            context.Request.Headers[name] = value;
        }

        var controller = new PaymentWebhookController(
            _fixture.PaymentProviderManagerMock.Object,
            Payments,
            _fixture.GetService<IInvoiceService>(),
            Security.Object,
            NullLogger<PaymentWebhookController>.Instance,
            savedPaymentMethodService: SavedMethods)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
        var response = await controller.HandleWebhook(alias, CancellationToken.None);
        _fixture.DbContext.ChangeTracker.Clear();
        return response switch
        {
            ObjectResult result => result.StatusCode ?? 200,
            StatusCodeResult result => result.StatusCode,
            _ => 0
        };
    }

    public async Task<Invoice> LoadAsync(Invoice invoice)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().Include(i => i.Payments).SingleAsync(i => i.Id == invoice.Id);
    }

    /// <summary>The payments of the invoice as "reference status amount", in the order of their references.</summary>
    public async Task<string> DescribeAsync(Invoice invoice) => string.Join(
        ", ",
        (await LoadAsync(invoice)).Payments!
            .OrderBy(p => p.TransactionId, StringComparer.Ordinal)
            .Select(p => FormattableString.Invariant($"{p.TransactionId} {(p.PaymentType == PaymentType.Payment ? p.CaptureStatus : p.PaymentType)} {p.Amount:0.##}")));

    private sealed class GatewayHandler(GatewayWebhookHarness harness) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            harness.Calls.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            return Task.FromResult(harness.Gateway(request));
        }
    }
}
