using System.Text;
using System.Text.Json;
using Merchello.AI.Security;
using Umbraco.AI.Core.EntityAdapter;
using MerchelloCoreConstants = Merchello.Core.Constants;

namespace Merchello.AI.EntityAdapters;

/// <summary>
/// Backend Umbraco.AI entity adapter for Merchello returns/RMAs (<c>merchello-returns</c>).
/// </summary>
public sealed class MerchelloReturnEntityAdapter : AIEntityAdapterBase
{
    public override string EntityType => MerchelloCoreConstants.EntityTypes.Returns;

    public override string Name => "Merchello Return";

    public override string Icon => "icon-undo";

    public override string FormatForLlm(AISerializedEntity entity)
    {
        var sb = new StringBuilder();
        sb.AppendLine(MerchelloEntityFormatHelper.FormatEntityCore(entity, "Merchello Return", "returns"));

        if (entity.Data.ValueKind == JsonValueKind.Object
            && entity.Data.TryGetProperty("lineItems", out var lineItems)
            && lineItems.ValueKind == JsonValueKind.Array
            && lineItems.GetArrayLength() > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### Returned Line Items");
            foreach (var li in lineItems.EnumerateArray())
            {
                var liName = MerchelloEntityFormatHelper.TryGetString(li, "name") ?? "Item";
                var sku = MerchelloEntityFormatHelper.TryGetString(li, "sku");
                var qtyReq = li.TryGetProperty("quantityRequested", out var qr) ? qr.GetRawText() : "0";
                var qtyRec = li.TryGetProperty("quantityReceived", out var qrc) ? qrc.GetRawText() : "0";
                var condition = MerchelloEntityFormatHelper.TryGetString(li, "conditionLabel")
                    ?? MerchelloEntityFormatHelper.TryGetString(li, "condition")
                    ?? "Unknown";
                var reason = MerchelloEntityFormatHelper.TryGetString(li, "returnReasonName");
                var skuSegment = string.IsNullOrWhiteSpace(sku) ? string.Empty : $" (`{sku}`)";
                var reasonSegment = string.IsNullOrWhiteSpace(reason) ? string.Empty : $" — Reason: {reason}";
                sb.AppendLine($"- {liName}{skuSegment}: requested {qtyReq}, received {qtyRec}, condition {condition}{reasonSegment}");
            }
        }

        return MerchelloAIOutputSanitizer.WrapMarkdown(sb.ToString().TrimEnd());
    }
}
