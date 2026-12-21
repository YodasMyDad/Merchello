using System.Text;
using System.Text.Json;
using Merchello.AI.Security;
using Umbraco.AI.Core.EntityAdapter;
using MerchelloCoreConstants = Merchello.Core.Constants;

namespace Merchello.AI.EntityAdapters;

/// <summary>
/// Backend Umbraco.AI entity adapter for Merchello recurring subscriptions (<c>merchello-subscriptions</c>).
/// </summary>
public sealed class MerchelloSubscriptionEntityAdapter : AIEntityAdapterBase
{
    public override string EntityType => MerchelloCoreConstants.EntityTypes.Subscriptions;

    public override string Name => "Merchello Subscription";

    public override string Icon => "icon-refresh";

    public override string FormatForLlm(AISerializedEntity entity)
    {
        var sb = new StringBuilder();
        sb.AppendLine(MerchelloEntityFormatHelper.FormatEntityCore(entity, "Merchello Subscription", "subscriptions"));

        if (entity.Data.ValueKind == JsonValueKind.Object
            && entity.Data.TryGetProperty("invoices", out var invoices)
            && invoices.ValueKind == JsonValueKind.Array
            && invoices.GetArrayLength() > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### Recent Billing Invoices");
            foreach (var inv in invoices.EnumerateArray())
            {
                var invNum = MerchelloEntityFormatHelper.TryGetString(inv, "invoiceNumber") ?? "Invoice";
                var total = inv.TryGetProperty("total", out var totalProp) ? totalProp.GetRawText() : "0";
                var curr = MerchelloEntityFormatHelper.TryGetString(inv, "currencyCode") ?? string.Empty;
                var periodEnd = MerchelloEntityFormatHelper.TryGetString(inv, "periodEnd");
                var periodSegment = string.IsNullOrWhiteSpace(periodEnd) ? string.Empty : $" (through {periodEnd})";
                sb.AppendLine($"- {invNum}: {total} {curr}{periodSegment}");
            }
        }

        return MerchelloAIOutputSanitizer.WrapMarkdown(sb.ToString().TrimEnd());
    }
}
