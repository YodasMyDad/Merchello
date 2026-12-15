using System.Net;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Nano;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

/// <summary>
/// Unit tests for <see cref="NanoPaymentProvider"/>. Node responses are mocked (no network calls).
/// </summary>
public class NanoPaymentProviderTests
{
    private const string StoreAccount = "nano_3t6k35gi95xu6tergt6p69ck76ogmitsa8mnijtpxm9fkcm736xtoncuohr3";
    private const string OtherAccount = "nano_1111111111111111111111111111111111111111111111111111hifc8npp";
    private const string SenderAccount = "nano_1natrium1o3z5519ifou7xii8crpxpk8y65qmkih8e8bpsjri651oza8imdd";
    private const string BlockHash = "991CF190094C00F0B68E2E5F75F6BEE95A2E0BD93CEAA4A6734DB9F19B728948";

    private static readonly Guid InvoiceId = Guid.Parse("5b0f7c1e-2d3a-4c5b-8e9f-0a1b2c3d4e5f");
    private static readonly BigInteger RawPerXno = BigInteger.Pow(10, 30);

    private readonly Mock<ILogger<NanoPaymentProvider>> _loggerMock = new();

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, string, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        public List<string> RequestBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            RequestBodies.Add(body);
            return responder(request, body);
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static string BlockInfoJson(
        string amountRaw,
        string destination = StoreAccount,
        string subtype = "send",
        string confirmed = "true") =>
        $$"""
        {
          "block_account": "{{SenderAccount}}",
          "amount": "{{amountRaw}}",
          "balance": "0",
          "height": "42",
          "local_timestamp": "1734220800",
          "confirmed": "{{confirmed}}",
          "contents": {
            "type": "state",
            "account": "{{SenderAccount}}",
            "link_as_account": "{{destination}}"
          },
          "subtype": "{{subtype}}"
        }
        """;

    private async Task<(NanoPaymentProvider Provider, StubHttpMessageHandler Handler)> CreateProviderAsync(
        Func<HttpRequestMessage, string, HttpResponseMessage>? responder = null,
        string account = StoreAccount,
        string nodeUrl = "https://node.example.com/rpc",
        string price = "0.80",
        string currency = "EUR",
        bool allowPrivate = false)
    {
        var handler = new StubHttpMessageHandler(responder ?? ((_, _) => Json("{\"error\":\"unexpected\"}")));
        var provider = new NanoPaymentProvider(_loggerMock.Object, new HttpClient(handler));
        var values = new Dictionary<string, string>
        {
            ["account"] = account,
            ["nodeUrl"] = nodeUrl,
            ["xnoPrice"] = price,
            ["priceCurrency"] = currency,
            ["allowPrivateNode"] = allowPrivate ? "true" : "false"
        };
        await provider.ConfigureAsync(new PaymentProviderConfiguration(values, isTestMode: false));
        return (provider, handler);
    }

    private static ProcessPaymentRequest ProcessRequest(string? blockHash = BlockHash, decimal amount = 10.00m, string currency = "EUR") => new()
    {
        InvoiceId = InvoiceId,
        ProviderAlias = "nano",
        MethodAlias = "nano",
        Amount = amount,
        CurrencyCode = currency,
        FormData = blockHash is null ? [] : new Dictionary<string, string> { [NanoPaymentProvider.BlockHashField] = blockHash }
    };

    private static PaymentRequest SessionRequest(decimal amount = 10.00m, string currency = "EUR") => new()
    {
        InvoiceId = InvoiceId,
        MethodAlias = "nano",
        Amount = amount,
        Currency = currency,
        ReturnUrl = "https://shop.example.com/return",
        CancelUrl = "https://shop.example.com/cancel"
    };

    private static BigInteger Expected(decimal amount = 10.00m, decimal price = 0.80m) =>
        NanoPaymentProvider.ComputeExpectedRaw(InvoiceId, amount, price);

    // =====================================================
    // Metadata
    // =====================================================

    [Fact]
    public void Metadata_DescribesDirectFormProviderWithoutRefunds()
    {
        var provider = new NanoPaymentProvider(_loggerMock.Object);

        provider.Metadata.Alias.ShouldBe("nano");
        provider.Metadata.SupportsRefunds.ShouldBeFalse();
        provider.Metadata.RequiresWebhook.ShouldBeFalse();
        var method = provider.GetAvailablePaymentMethods().ShouldHaveSingleItem();
        method.IntegrationType.ShouldBe(PaymentIntegrationType.DirectForm);
    }

    // =====================================================
    // Amounts
    // =====================================================

    [Fact]
    public void ComputeExpectedRaw_IsExactRawConversionPlusInvoiceTag()
    {
        // 10.00 EUR at 0.80 EUR/XNO = 12.5 XNO exactly
        var tag = NanoPaymentProvider.InvoiceTag(InvoiceId);
        var expected = Expected();

        (expected - (new BigInteger(tag) * BigInteger.Pow(10, 18)))
            .ShouldBe(BigInteger.Parse("12500000000000000000000000000000"));
    }

    [Fact]
    public void ComputeExpectedRaw_RoundsUpToWholeMicroXno()
    {
        // 1.00 at 3.00 per XNO = 0.333333... XNO, rounded up to 0.333334 XNO
        var raw = NanoPaymentProvider.ComputeExpectedRaw(InvoiceId, 1.00m, 3.00m);
        var micro = BigInteger.Divide(raw, BigInteger.Pow(10, 24));

        micro.ShouldBe(new BigInteger(333_334));
    }

    [Fact]
    public void InvoiceTag_IsStablePerInvoiceAndBelowOneMicroXno()
    {
        var other = Guid.Parse("00000000-0000-0000-0000-000000000001");

        NanoPaymentProvider.InvoiceTag(InvoiceId).ShouldBe(NanoPaymentProvider.InvoiceTag(InvoiceId));
        NanoPaymentProvider.InvoiceTag(InvoiceId).ShouldNotBe(NanoPaymentProvider.InvoiceTag(other));

        for (var i = 0; i < 200; i++)
        {
            var tag = NanoPaymentProvider.InvoiceTag(Guid.NewGuid());
            tag.ShouldBeInRange(1, 999_999);
            (new BigInteger(tag) * BigInteger.Pow(10, 18)).ShouldBeLessThan(BigInteger.Pow(10, 24));
        }
    }

    [Theory]
    [InlineData("1000000000000000000000000000000", "1")]
    [InlineData("1", "0.000000000000000000000000000001")]
    [InlineData("12500000000000000000000000000000", "12.5")]
    [InlineData("0", "0")]
    public void FormatRawAsXno_IsExact(string raw, string xno)
    {
        NanoPaymentProvider.FormatRawAsXno(BigInteger.Parse(raw)).ShouldBe(xno);
    }

    // =====================================================
    // Accounts and node URL
    // =====================================================

    [Theory]
    [InlineData(StoreAccount, StoreAccount)]
    [InlineData("xrb_3t6k35gi95xu6tergt6p69ck76ogmitsa8mnijtpxm9fkcm736xtoncuohr3", StoreAccount)]
    [InlineData("  NANO_3T6K35GI95XU6TERGT6P69CK76OGMITSA8MNIJTPXM9FKCM736XTONCUOHR3 ", StoreAccount)]
    [InlineData("nano_3t6k35gi95xu6tergt6p69ck76ogmitsa8mnijtpxm9fkcm736xtoncuohr", null)]
    [InlineData("nano_2t6k35gi95xu6tergt6p69ck76ogmitsa8mnijtpxm9fkcm736xtoncuohr3", null)]
    [InlineData("nano_3t6k35gi95xu6tergt6p69ck76ogmitsa8mnijtpxm9fkcm736xtoncuohl3", null)]
    [InlineData("ban_3t6k35gi95xu6tergt6p69ck76ogmitsa8mnijtpxm9fkcm736xtoncuohr3", null)]
    [InlineData("", null)]
    public void NormalizeAccount_AcceptsOnlyNanoAddresses(string input, string? expected)
    {
        NanoPaymentProvider.NormalizeAccount(input).ShouldBe(expected);
    }

    [Theory]
    [InlineData("https://node.example.com/rpc", false, true)]
    [InlineData("http://node.example.com/rpc", false, false)]
    [InlineData("https://127.0.0.1:7076", false, false)]
    [InlineData("https://localhost:7076", false, false)]
    [InlineData("https://10.0.0.5/rpc", false, false)]
    [InlineData("https://169.254.169.254/latest", false, false)]
    [InlineData("http://127.0.0.1:7076", true, true)]
    [InlineData("ftp://node.example.com", true, false)]
    public void IsAllowedNodeUrl_RefusesPrivateHostsUnlessOperatorOptsIn(string url, bool allowPrivate, bool allowed)
    {
        NanoPaymentProvider.IsAllowedNodeUrl(url, allowPrivate, out _).ShouldBe(allowed);
    }

    // =====================================================
    // Payment session
    // =====================================================

    [Fact]
    public async Task CreatePaymentSession_ShowsExactAmountAndAccount()
    {
        var (provider, _) = await CreateProviderAsync();

        var result = await provider.CreatePaymentSessionAsync(SessionRequest());

        result.Success.ShouldBeTrue();
        result.IntegrationType.ShouldBe(PaymentIntegrationType.DirectForm);
        var field = result.FormFields.ShouldNotBeNull().ShouldHaveSingleItem();
        field.Key.ShouldBe(NanoPaymentProvider.BlockHashField);
        field.Description.ShouldNotBeNull();
        field.Description.ShouldContain(NanoPaymentProvider.FormatRawAsXno(Expected()));
        field.Description.ShouldContain(StoreAccount);
    }

    [Fact]
    public async Task CreatePaymentSession_RefusesOtherInvoiceCurrency()
    {
        var (provider, _) = await CreateProviderAsync();

        var result = await provider.CreatePaymentSessionAsync(SessionRequest(currency: "USD"));

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull().ShouldContain("EUR");
    }

    [Fact]
    public async Task CreatePaymentSession_FailsWhenNodeUrlIsPrivateWithoutOptIn()
    {
        var (provider, _) = await CreateProviderAsync(nodeUrl: "http://127.0.0.1:7076");

        var result = await provider.CreatePaymentSessionAsync(SessionRequest());

        result.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task CreatePaymentSession_FailsWhenAccountIsInvalid()
    {
        var (provider, _) = await CreateProviderAsync(account: "not-an-account");

        var result = await provider.CreatePaymentSessionAsync(SessionRequest());

        result.Success.ShouldBeFalse();
    }

    // =====================================================
    // Payment verification
    // =====================================================

    [Fact]
    public async Task ProcessPayment_ExactConfirmedSend_CompletesWithBlockHashAsTransactionId()
    {
        var expected = Expected().ToString();
        var (provider, handler) = await CreateProviderAsync((_, _) => Json(BlockInfoJson(expected)));

        var result = await provider.ProcessPaymentAsync(ProcessRequest(BlockHash.ToLowerInvariant()));

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.Status.ShouldBe(PaymentResultStatus.Completed);
        result.TransactionId.ShouldBe(BlockHash);
        result.Amount.ShouldBe(10.00m);
        result.ProviderData.ShouldNotBeNull()["amountRaw"].ShouldBe(expected);

        using var sent = JsonDocument.Parse(handler.RequestBodies.ShouldHaveSingleItem());
        sent.RootElement.GetProperty("action").GetString().ShouldBe("block_info");
        sent.RootElement.GetProperty("hash").GetString().ShouldBe(BlockHash);
    }

    [Fact]
    public async Task ProcessPayment_UnderpaymentByOneRaw_IsRefused()
    {
        var paid = (Expected() - 1).ToString();
        var (provider, _) = await CreateProviderAsync((_, _) => Json(BlockInfoJson(paid)));

        var result = await provider.ProcessPaymentAsync(ProcessRequest());

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull().ShouldStartWith("Underpayment");
    }

    [Fact]
    public async Task ProcessPayment_Overpayment_IsRefusedAndStated()
    {
        var paid = (Expected() + RawPerXno).ToString();
        var (provider, _) = await CreateProviderAsync((_, _) => Json(BlockInfoJson(paid)));

        var result = await provider.ProcessPaymentAsync(ProcessRequest());

        result.Success.ShouldBeFalse();
        var message = result.ErrorMessage.ShouldNotBeNull();
        message.ShouldStartWith("Overpayment");
        message.ShouldContain(BlockHash);
        message.ShouldContain(NanoPaymentProvider.FormatRawAsXno(Expected() + RawPerXno));
    }

    [Fact]
    public async Task ProcessPayment_AmountForAnotherInvoice_IsRefused()
    {
        // Same balance, different invoice: the per-invoice tag differs, so the block does not match.
        var otherInvoice = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var paid = NanoPaymentProvider.ComputeExpectedRaw(otherInvoice, 10.00m, 0.80m).ToString();
        var (provider, _) = await CreateProviderAsync((_, _) => Json(BlockInfoJson(paid)));

        var result = await provider.ProcessPaymentAsync(ProcessRequest());

        result.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task ProcessPayment_UnconfirmedBlock_IsRefused()
    {
        var (provider, _) = await CreateProviderAsync((_, _) => Json(BlockInfoJson(Expected().ToString(), confirmed: "false")));

        var result = await provider.ProcessPaymentAsync(ProcessRequest());

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull().ShouldContain("not confirmed");
    }

    [Theory]
    [InlineData("receive")]
    [InlineData("change")]
    [InlineData("epoch")]
    public async Task ProcessPayment_NonSendBlock_IsRefused(string subtype)
    {
        var (provider, _) = await CreateProviderAsync((_, _) => Json(BlockInfoJson(Expected().ToString(), subtype: subtype)));

        var result = await provider.ProcessPaymentAsync(ProcessRequest());

        result.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task ProcessPayment_SendToAnotherAccount_IsRefused()
    {
        var (provider, _) = await CreateProviderAsync((_, _) => Json(BlockInfoJson(Expected().ToString(), destination: OtherAccount)));

        var result = await provider.ProcessPaymentAsync(ProcessRequest());

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull().ShouldContain("account");
    }

    [Fact]
    public async Task ProcessPayment_UnknownBlock_IsRefused()
    {
        var (provider, _) = await CreateProviderAsync((_, _) => Json("{\"error\":\"Block not found\"}"));

        var result = await provider.ProcessPaymentAsync(ProcessRequest());

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull().ShouldContain("not found");
    }

    [Fact]
    public async Task ProcessPayment_NodeHttpError_FailsClosed()
    {
        var (provider, _) = await CreateProviderAsync((_, _) => Json("{}", HttpStatusCode.InternalServerError));

        var result = await provider.ProcessPaymentAsync(ProcessRequest());

        result.Success.ShouldBeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1234")]
    [InlineData("ZZ1CF190094C00F0B68E2E5F75F6BEE95A2E0BD93CEAA4A6734DB9F19B728948")]
    public async Task ProcessPayment_InvalidBlockHash_IsRefusedWithoutNodeCall(string? blockHash)
    {
        var (provider, handler) = await CreateProviderAsync();

        var result = await provider.ProcessPaymentAsync(ProcessRequest(blockHash));

        result.Success.ShouldBeFalse();
        handler.RequestBodies.ShouldBeEmpty();
    }

    [Fact]
    public async Task ProcessPayment_OtherInvoiceCurrency_IsRefusedWithoutNodeCall()
    {
        var (provider, handler) = await CreateProviderAsync();

        var result = await provider.ProcessPaymentAsync(ProcessRequest(currency: "USD"));

        result.Success.ShouldBeFalse();
        handler.RequestBodies.ShouldBeEmpty();
    }

    [Fact]
    public async Task RefundPayment_IsNotSupported()
    {
        var (provider, _) = await CreateProviderAsync();

        var result = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = BlockHash,
            Amount = 1m,
            OriginalAmount = 10m
        });

        result.Success.ShouldBeFalse();
    }
}
