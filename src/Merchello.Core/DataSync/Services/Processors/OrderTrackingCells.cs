using System.Text.Json;
using Merchello.Core.DataSync.Models;
using Merchello.Core.Shipping.Models;

namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// Our exports have the tracking details of the first shipment twice: in columns that a person can read, and in the JSON
/// column. When the two are different, one of them was edited. What was exported tells which. It never depends on what the
/// shipment has now alone, because the second import of a file must not undo the first.
/// </summary>
internal static class OrderTrackingCells
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly OrderRowProblem BothEdited = new("order_tracking_ambiguous", "TrackingNumber",
        "the tracking columns and the Merchello:FulfillmentsJson column were both edited, and they are different, so the order was skipped. Edit only one of them.");

    private static readonly OrderRowProblem NotTold = new("order_tracking_unclear", "TrackingNumber",
        "the tracking columns and the Merchello:FulfillmentsJson column are different, and a file of an earlier release does not say which one was edited. The tracking columns were used.");

    /// <summary>
    /// What the export writes, so that an import can tell which cell was edited.
    /// </summary>
    public static string? Export(Shipment? shipment) => shipment == null
        ? null
        : JsonSerializer.Serialize(new DataSyncTrackingDetails(shipment.TrackingNumber, shipment.Carrier, shipment.TrackingUrl), JsonOptions);

    /// <summary>
    /// The tracking number that the first entry has in the columns, for finding its shipment.
    /// </summary>
    public static string? FirstNumber(IReadOnlyList<DataSyncMappedRow> rows) =>
        OrderExportComparer.IsOwnExport(rows) ? rows[0].Get("TrackingNumber") : null;

    /// <summary>
    /// Puts the edited details in the first entry.
    /// </summary>
    /// <param name="shipment">The shipment that the first entry is about, when it exists.</param>
    public static OrderTrackingResult Apply(IReadOnlyList<DataSyncMappedRow> rows, List<DataSyncFulfillmentEntry> entries, Shipment? shipment)
    {
        if (entries.Count == 0 || !OrderDataSyncResyncHelper.HasFulfillmentsJson(rows))
        {
            return new OrderTrackingResult();
        }

        var (row, first, isOwnExport) = (rows[0], entries[0], OrderExportComparer.IsOwnExport(rows));
        var exported = Read(row);
        var (isEdited, isUnclear, isConflict) = (false, false, false);
        var number = Pick("TrackingNumber", first.TrackingNumber, exported?.TrackingNumber, shipment?.TrackingNumber, 200);
        var company = Pick("TrackingCompany", first.TrackingCompany, exported?.TrackingCompany, shipment?.Carrier, 100);
        var url = Pick("TrackingUrl", first.TrackingUrl, exported?.TrackingUrl, shipment?.TrackingUrl, 1000);
        if (isConflict)
        {
            return new OrderTrackingResult(Problem: BothEdited);
        }

        (first.TrackingNumber, first.TrackingCompany, first.TrackingUrl) = (number, company, url);
        return new OrderTrackingResult(isEdited, Note: isUnclear ? NotTold : null);

        string? Pick(string field, string? json, string? atExport, string? stored, int maxLength)
        {
            var cell = DataSyncHelpers.Truncate(row.Get(field), maxLength);
            if (cell == null || DataSyncCellComparer.SameText(cell, json))
            {
                return json;
            }

            if (!isOwnExport)
            {
                // Other sources fill these columns themselves
                return entries.Count > 1 || !string.IsNullOrWhiteSpace(json) ? json : cell;
            }

            isEdited = true;
            if (exported != null)
            {
                atExport = DataSyncHelpers.Truncate(atExport, maxLength);
                if (DataSyncCellComparer.SameText(cell, atExport))
                {
                    return json;
                }

                isConflict |= !DataSyncCellComparer.SameText(json, atExport);
                return cell;
            }

            // Without that column, only a JSON column that still has the stored value proves that the cell was edited. The
            // cell also wins when it has the stored value: this can be the second import of the file.
            var isJsonStored = shipment != null && DataSyncCellComparer.SameText(json, stored);
            var isCellStored = shipment != null && DataSyncCellComparer.SameText(cell, stored);
            isUnclear |= shipment == null || isCellStored;
            isConflict |= shipment != null && !isJsonStored && !isCellStored;
            return cell;
        }
    }

    private static DataSyncTrackingDetails? Read(DataSyncMappedRow row)
    {
        try
        {
            return row.GetFromColumn(OrderExportComparer.TrackingAtExportHeader) is { } json
                ? JsonSerializer.Deserialize<DataSyncTrackingDetails>(json, JsonOptions)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
