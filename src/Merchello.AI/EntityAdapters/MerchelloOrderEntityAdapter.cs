using System.Text;
using System.Text.Json;
using Merchello.AI.Security;
using Umbraco.AI.Core.EntityAdapter;
using MerchelloCoreConstants = Merchello.Core.Constants;

namespace Merchello.AI.EntityAdapters;

/// <summary>
/// Backend Umbraco.AI entity adapter for Merchello orders/invoices (<c>merchello-orders</c>).
/// </summary>
public sealed class MerchelloOrderEntityAdapter : AIEntityAdapterBase
{
    public override string EntityType => MerchelloCoreConstants.EntityTypes.Orders;

    public override string Name => "Merchello Order";

    public override string Icon => "icon-receipt-dollar";

    public override string FormatForLlm(AISerializedEntity entity)
    {
        var sb = new StringBuilder();
        sb.AppendLine(MerchelloEntityFormatHelper.FormatEntityCore(entity, "Merchello Order", "orders"));

        if (entity.Data.ValueKind == JsonValueKind.Object
            && entity.Data.TryGetProperty("orders", out var orders)
            && orders.ValueKind == JsonValueKind.Array
            && orders.GetArrayLength() > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### Fulfillment Orders & Line Items");
            foreach (var order in orders.EnumerateArray())
            {
                var status = MerchelloEntityFormatHelper.TryGetString(order, "statusLabel")
                    ?? MerchelloEntityFormatHelper.TryGetString(order, "status")
                    ?? "Unknown";
                var customStatus = MerchelloEntityFormatHelper.TryGetString(order, "customOrderStatusName");
                var statusSegment = string.IsNullOrWhiteSpace(customStatus) ? status : $"{status} / {customStatus}";
                var deliveryMethod = MerchelloEntityFormatHelper.TryGetString(order, "deliveryMethod") ?? "Standard";
                var shippingCost = order.TryGetProperty("shippingCost", out var sc) ? sc.GetRawText() : "0";

                sb.AppendLine($"- **Order** ({statusSegment}) | Shipping: {deliveryMethod} ({shippingCost})");
                if (order.TryGetProperty("lineItems", out var lineItems) && lineItems.ValueKind == JsonValueKind.Array)
                {
                    foreach (var li in lineItems.EnumerateArray())
                    {
                        var liName = MerchelloEntityFormatHelper.TryGetString(li, "name") ?? "Item";
                        var sku = MerchelloEntityFormatHelper.TryGetString(li, "sku");
                        var qty = li.TryGetProperty("quantity", out var q) ? q.GetRawText() : "1";
                        var total = li.TryGetProperty("calculatedTotal", out var ct) ? ct.GetRawText() : "0";
                        var skuSegment = string.IsNullOrWhiteSpace(sku) ? string.Empty : $" (`{sku}`)";
                        sb.AppendLine($"  - {qty}x {liName}{skuSegment} — {total}");
                    }
                }
            }
        }

        return MerchelloAIOutputSanitizer.WrapMarkdown(sb.ToString().TrimEnd());
    }
}
