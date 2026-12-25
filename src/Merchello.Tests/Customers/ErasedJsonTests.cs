using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Customers.Services;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// Erasing a customer takes their data out of stored JSON and leaves everything else as it was: the names in the JSON, and
/// IDs, aliases, statuses, dates and numbers that happen to look like a name.
/// </summary>
public class ErasedJsonTests
{
    [Theory]
    [InlineData("Jo Bloggs")]
    [InlineData("Ali")]
    [InlineData("Key")]
    [InlineData("Unknown")]
    [InlineData("Stripe")]
    public void OpenPayment_IsStillKnown(string fullName)
    {
        var invoice = new Invoice { Id = Guid.NewGuid() };
        PaymentAttempts.Save(invoice, new PaymentAttempt
        {
            Key = "k1",
            ProviderAlias = "stripe",
            GatewayInvoiceId = invoice.Id,
            State = PaymentAttemptState.Unknown,
            SentUtc = DateTime.UtcNow
        });
        var before = invoice.ExtendedData[PaymentAttempts.Key].ToString();

        invoice.ExtendedData = CustomerPrivacyService.ScrubPiiExtendedData(invoice.ExtendedData, ["x@example.com"], fullName);

        invoice.ExtendedData[PaymentAttempts.Key].ToString().ShouldBe(before);
        PaymentAttempts.HasUnclear(invoice).ShouldBeTrue();
    }

    [Theory]
    [InlineData("Jo Bloggs")]
    [InlineData("Ted")]
    [InlineData("Payment")]
    public void OpenCapture_IsStillKnown(string pickedUpBy)
    {
        var payment = new Payment { Id = Guid.NewGuid(), CaptureStatus = PaymentCaptureStatus.Authorized, Amount = 10m };
        var invoice = new Invoice { Id = Guid.NewGuid() };
        CaptureAttempts.Save(invoice, new CaptureAttempt
        {
            PaymentId = payment.Id,
            GatewayKey = "g1",
            Number = 1,
            Amount = 10m,
            State = PaymentAttemptState.Unknown,
            StartedUtc = DateTime.UtcNow,
            SentUtc = DateTime.UtcNow
        });

        invoice.ExtendedData = CustomerPrivacyService.ScrubPiiExtendedData(invoice.ExtendedData, ["x@example.com"], "Jo Bloggs", [pickedUpBy]);

        CaptureAttempts.FindOpen(invoice, payment).ShouldNotBeNull().GatewayKey.ShouldBe("g1");
    }

    /// <summary>As text in a dictionary, as an object in it, and as the text of a column.</summary>
    [Theory]
    [InlineData("{\"Ali\":\"for Ali\",\"ProviderAlias\":\"ali\",\"Status\":\"ALI\",\"EventIds\":[\"evt_ali_1\"],\"GatewayReference\":\"ali-77\",\"SentUtc\":\"2026-01-02T03:04:05Z\",\"Amount\":12.50}",
        "{\"Ali\":\"for [Redacted]\",\"ProviderAlias\":\"ali\",\"Status\":\"ALI\",\"EventIds\":[\"evt_ali_1\"],\"GatewayReference\":\"ali-77\",\"SentUtc\":\"2026-01-02T03:04:05Z\",\"Amount\":12.50}")]
    [InlineData("[{\"field\":\"FirstName\",\"oldValue\":\"Ali\",\"newValue\":\"Alicia from Australia\"}]",
        "[{\"field\":\"FirstName\",\"oldValue\":\"[Redacted]\",\"newValue\":\"Alicia from Australia\"}]")]
    [InlineData("{\"inner\":\"{\\\"ProviderAlias\\\":\\\"stripe\\\",\\\"note\\\":\\\"Ali called\\\"}\"}",
        "{\"inner\":\"{\\\"ProviderAlias\\\":\\\"stripe\\\",\\\"note\\\":\\\"[Redacted] called\\\"}\"}")]
    [InlineData("{\"mails\":{\"ali@example.com\":3,\"ALI@example.com\":4}}", "{\"mails\":{\"[Redacted]\":3,\"[Redacted] 2\":4}}")]
    [InlineData("{\"CustomerId\":\"ali@example.com\",\"note\":\"Доставка für Ali\"}", "{\"CustomerId\":\"[Redacted]\",\"note\":\"Доставка für [Redacted]\"}")]
    [InlineData("{\"phone\":\"555 1234\",\"ContactNumber\":\"5551234\",\"contact_number\":\"5551234\",\"DeliveryReference\":\"5551234\",\"whatsapp_id\":\"5551234\",\"tel\":5551234}",
        "{\"phone\":\"[Redacted]\",\"ContactNumber\":\"[Redacted]\",\"contact_number\":\"[Redacted]\",\"DeliveryReference\":\"[Redacted]\",\"whatsapp_id\":\"[Redacted]\",\"tel\":0}")]
    [InlineData("{\"OrderId\":\"evt_5551234\",\"Reference\":\"15551234\",\"Total\":55512345,\"Amount\":5551234.50}", "{\"OrderId\":\"evt_5551234\",\"Reference\":\"15551234\",\"Total\":55512345,\"Amount\":5551234.50}")]
    [InlineData("{\"b\" : [1.10, true, null]}", "{\"b\" : [1.10, true, null]}")]
    [InlineData("\"Ali\"", "\"[Redacted]\"")]
    public void OnlyTheValuesOfThePerson_Change(string json, string expected)
    {
        string[] others = ["5551234", "555 1234"];

        CustomerPrivacyService.RedactCustomerTokens(json, ["ali@example.com"], "Ali", others).ShouldBe(expected);

        var stored = JsonSerializer.Deserialize<Dictionary<string, object>>($"{{\"asText\":{JsonSerializer.Serialize(json)},\"asJson\":{json}}}")!;
        var erased = CustomerPrivacyService.ScrubPiiExtendedData(stored, ["ali@example.com"], "Ali", others);
        erased["asText"].ToString().ShouldBe(expected);
        JsonSerializer.Serialize(erased["asJson"]).ShouldBe(JsonSerializer.Serialize(JsonDocument.Parse(expected).RootElement));
    }

    [Theory]
    [InlineData("Ali paid. Ali's order, for ALI (ali)", "[Redacted] paid. [Redacted]'s order, for [Redacted] ([Redacted])")]
    [InlineData("Paid with Alipay in Australia, validated", "Paid with Alipay in Australia, validated")]
    [InlineData("name=Ali&country=Mali", "name=[Redacted]&country=Mali")]
    [InlineData("Not JSON {\"note\":\"line\\nAli\"", "Not JSON {\"note\":\"line\\n[Redacted]\"")]
    public void AShortName_IsRemovedAsAWordOnly(string text, string expected) =>
        CustomerPrivacyService.RedactCustomerTokens(text, [], "Ali").ShouldBe(expected);

    [Theory]
    [InlineData("Jo Bloggs", "Jo%20Bloggs and Jo&nbsp;Bloggs", "[Redacted] and [Redacted]")]
    [InlineData("Kovács János", "Kovács Jánosnak küldve", "[Redacted]nak küldve")]
    [InlineData("Al Li", "medical limits", "medical limits")]
    [InlineData("José", "{\"note\":\"Jos\\u00e9 rang\",\"other\":\"José\"}", "{\"note\":\"[Redacted] rang\",\"other\":\"[Redacted]\"}")]
    [InlineData("O'Brien", "{\"note\":\"O\\u0027Brien\"}", "{\"note\":\"[Redacted]\"}")]
    [InlineData("王小明", "收件人王小明先生", "收件人[Redacted]先生")]
    public void AName_IsFoundInEveryFormItIsStoredIn(string name, string text, string expected) =>
        CustomerPrivacyService.RedactCustomerTokens(text, [], name).ShouldBe(expected);

    [Fact]
    public void ValuesOfEveryType_KeepTheirType()
    {
        var id = Guid.NewGuid();
        var erased = CustomerPrivacyService.ScrubPiiExtendedData(
            new Dictionary<string, object> { ["n"] = 5, ["d"] = 1.5m, ["b"] = true, ["id"] = id, ["list"] = new List<string> { "Ali", "Bo" }, ["PendingPaymentProviderAlias"] = "ali" },
            [],
            "Ali");

        erased["n"].ShouldBe(5);
        erased["d"].ShouldBe(1.5m);
        erased["b"].ShouldBe(true);
        erased["id"].ShouldBe(id);
        JsonSerializer.Serialize(erased["list"]).ShouldBe("[\"[Redacted]\",\"Bo\"]");
        erased["PendingPaymentProviderAlias"].ShouldBe("ali");
    }

    [Fact]
    public void APhoneNumber_IsRemovedFromAnEntryOfItsOwn()
    {
        var erased = CustomerPrivacyService.ScrubPiiExtendedData(
            new Dictionary<string, object> { ["ContactNumber"] = "07700900123", ["ContactId"] = 7700900123L, ["OrderId"] = 77009001234L }, [], "Ali", ["07700900123"]);

        erased["ContactNumber"].ShouldBe("[Redacted]");
        erased["ContactId"].ShouldBe(0);
        erased["OrderId"].ShouldBe(77009001234L);
    }
}
