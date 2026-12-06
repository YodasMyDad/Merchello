namespace Merchello.Core.Protocols;

/// <summary>
/// Order line item statuses per UCP v2026-08-25 order_line_item.json.
/// </summary>
public static class ProtocolOrderLineItemStatuses
{
    public const string Processing = "processing";
    public const string Partial = "partial";
    public const string Fulfilled = "fulfilled";
    public const string Removed = "removed";
}
