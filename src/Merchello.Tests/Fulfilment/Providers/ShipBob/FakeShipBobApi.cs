using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.ShipBob;
using Microsoft.Extensions.Logging.Abstractions;

namespace Merchello.Tests.Fulfilment.Providers.ShipBob;

/// <summary>
/// Stands in for the ShipBob API, so that no test can reach the real one. Orders are answered the way
/// https://developer.shipbob.com/2026-01/api/orders/get-order describes; everything unknown is a 404.
/// </summary>
internal sealed class FakeShipBobApi : HttpMessageHandler, IHttpClientFactory
{
    private const string BasePath = "/2026-01";

    private readonly Dictionary<int, JsonObject> _orders = [];
    private readonly List<(HttpMethod Method, string Path, Func<HttpResponseMessage> Respond)> _responses = [];

    /// <summary>
    /// Every call as "METHOD /path?query", oldest first.
    /// </summary>
    public List<string> Calls { get; } = [];

    public List<string> Bodies { get; } = [];

    /// <summary>
    /// When set, every call fails with this status code.
    /// </summary>
    public HttpStatusCode? Outage { get; set; }

    public HttpClient CreateClient(string name) =>
        new(this, disposeHandler: false) { BaseAddress = new Uri("https://api.shipbob.test") };

    public async Task<ShipBobFulfilmentProvider> CreateProviderAsync(string? webhookSecret = null)
    {
        var provider = new ShipBobFulfilmentProvider(NullLogger<ShipBobFulfilmentProvider>.Instance, this);
        await provider.ConfigureAsync(new FulfilmentProviderConfiguration
        {
            Id = Guid.NewGuid(),
            ProviderKey = "shipbob",
            SettingsJson = new ShipBobSettings
            {
                PersonalAccessToken = "pat_test",
                ChannelId = 1,
                WebhookSecret = webhookSecret
            }.ToJson()
        });
        return provider;
    }

    /// <summary>
    /// Adds an order, or replaces it with a newer state.
    /// </summary>
    public void SetOrder(int id, Guid merchelloOrderId, string status, (string Sku, int Quantity)[] ordered, params object[] parcels) =>
        SetOrder(id, merchelloOrderId.ToString(), status, ordered, parcels);

    public void SetOrder(int id, string referenceId, string status, (string Sku, int Quantity)[] ordered, params object[] parcels) =>
        _orders[id] = JsonSerializer.SerializeToNode(new
        {
            id,
            reference_id = referenceId,
            status,
            products = ordered.Select((p, i) => new { id = 500 + i, sku = p.Sku, reference_id = p.Sku, quantity = p.Quantity }),
            shipments = parcels
        })!.AsObject();

    /// <summary>
    /// One parcel. ShipBob gives the quantity per inventory item, not per product.
    /// </summary>
    public static object Parcel(
        int id,
        string status,
        (string Sku, int Quantity)[] items,
        int? statusDetail = null,
        string? detailName = null,
        string? trackingNumber = null) => new
        {
            id,
            status,
            status_details = statusDetail == null
                ? []
                : new[] { new { id = statusDetail.Value, name = detailName ?? "", description = detailName } },
            tracking = trackingNumber == null
                ? null
                : new
                {
                    carrier = "UPS",
                    tracking_number = trackingNumber,
                    tracking_url = $"https://tracking.example.com/{trackingNumber}"
                },
            last_update_at = "2026-06-01T10:00:00Z",
            products = items.Select(item => new
            {
                sku = item.Sku,
                reference_id = item.Sku,
                inventory_items = new[] { new { id = GetInventoryId(item.Sku), quantity = item.Quantity } }
            })
        };

    /// <summary>
    /// Answers a call with fixed JSON. The path includes the query and leaves out the version.
    /// </summary>
    public void Respond(HttpMethod method, string path, object? json, HttpStatusCode status = HttpStatusCode.OK) =>
        _responses.Add((method, BasePath + path, () => Json(json, status)));

    /// <summary>The call is received, but no answer comes back.</summary>
    public void LoseAnswer(HttpMethod method, string path, Exception exception) =>
        _responses.Add((method, BasePath + path, () => throw exception));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.PathAndQuery;
        Calls.Add($"{request.Method} {path}");
        Bodies.Add(request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));

        if (Outage is { } outage)
        {
            return Json(new { message = "Service unavailable" }, outage);
        }

        var response = _responses.FirstOrDefault(r => r.Method == request.Method && r.Path == path).Respond;
        if (response != null)
        {
            return response();
        }

        if (request.Method != HttpMethod.Get)
        {
            return Json(null, HttpStatusCode.NotFound);
        }

        if (path.StartsWith($"{BasePath}/order/", StringComparison.Ordinal) &&
            int.TryParse(path[$"{BasePath}/order/".Length..], out var orderId) &&
            _orders.TryGetValue(orderId, out var order))
        {
            return Json(order);
        }

        if (path.StartsWith($"{BasePath}/order?", StringComparison.Ordinal))
        {
            return Json(FindOrders(request.RequestUri.Query));
        }

        if (path.StartsWith($"{BasePath}/shipment/", StringComparison.Ordinal) &&
            int.TryParse(path[$"{BasePath}/shipment/".Length..], out var parcelId))
        {
            foreach (var (id, candidate) in _orders)
            {
                if (candidate["shipments"]!.AsArray().FirstOrDefault(s => (int)s!["id"]! == parcelId) is { } parcel)
                {
                    var copy = parcel.DeepClone().AsObject();
                    copy["order_id"] = id;
                    return Json(copy);
                }
            }
        }

        return Json(null, HttpStatusCode.NotFound);
    }

    private static int GetInventoryId(string sku) => sku.Aggregate(17, (id, c) => (id * 31 + c) & 0xFFFFFF);

    private JsonArray FindOrders(string query)
    {
        var filters = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(query);
        var ids = filters.TryGetValue("IDs", out var idText) ? idText.ToString().Split(',') : [];
        var references = filters.TryGetValue("ReferenceIds", out var refText) ? refText.ToString().Split(',') : [];

        return new JsonArray(_orders
            .Where(o => ids.Contains(o.Key.ToString()) || references.Contains((string)o.Value["reference_id"]!))
            .Select(o => o.Value.DeepClone())
            .ToArray());
    }

    private static HttpResponseMessage Json(object? json, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(json == null ? "" : JsonSerializer.Serialize(json), Encoding.UTF8, "application/json")
    };
}
