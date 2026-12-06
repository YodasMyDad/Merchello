using System.Text.Json.Nodes;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Settings.Models;

namespace Merchello.Core.Protocols.UCP.Services.Interfaces;

/// <summary>
/// Single authoritative mapper projecting Merchello <see cref="Invoice"/> entities into UCP v2026-08-25
/// <c>order.json</c> documents for both <c>GET /api/v1/orders/{id}</c> and order lifecycle webhooks.
/// </summary>
public interface IUcpOrderMapper
{
    JsonObject MapInvoiceToUcpOrder(
        Invoice invoice,
        string protocolVersion,
        string publicBaseUrl,
        MerchelloStoreRuntimeSettings? runtimeSettings = null);
}
