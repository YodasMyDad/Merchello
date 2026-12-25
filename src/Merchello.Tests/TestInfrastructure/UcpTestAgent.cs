using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Models;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// An agent that placed a UCP order and wants its order events.
/// </summary>
internal static class UcpTestAgent
{
    /// <summary>A public address, so that no name lookup is needed. The test HTTP client answers.</summary>
    public const string Url = "https://93.184.216.34/ucp/orders";

    /// <summary>Makes this the invoice of an order that the agent placed.</summary>
    public static void MakeUcp(Invoice invoice) => invoice.Source = new InvoiceSource
    {
        Type = Constants.InvoiceSources.Ucp,
        Metadata = new Dictionary<string, object> { [Constants.UcpMetadataKeys.WebhookUrl] = Url }
    };

    /// <summary>The order total in the body of an event, in the smallest currency unit.</summary>
    public static long TotalIn(string body)
    {
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("totals").EnumerateArray()
            .Single(t => t.GetProperty("type").GetString() == "total").GetProperty("amount").GetInt64();
    }
}
