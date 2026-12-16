using System.Globalization;
using System.Text;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Csv;

namespace Merchello.Core.Reporting.Export;

/// <summary>
/// Streaming RFC 4180 CSV writer with UTF-8 BOM and formula-injection sanitization on text cells.
/// </summary>
internal static class ReportCsvWriter
{
    public static async Task WriteCsvAsync(
        Stream outputStream,
        OpenXmlWorksheetData sheet,
        CancellationToken cancellationToken)
    {
        await using var writer = new StreamWriter(
            outputStream,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
            bufferSize: 16384,
            leaveOpen: true);

        await writer.WriteLineAsync(
            string.Join(",", sheet.Headers.Select(CsvSanitizer.EscapeCsvField)).AsMemory(),
            cancellationToken);

        var lineBuilder = new StringBuilder(256);
        foreach (var row in sheet.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lineBuilder.Clear();

            for (var i = 0; i < row.Count; i++)
            {
                if (i > 0)
                {
                    lineBuilder.Append(',');
                }

                var cell = row[i];
                if (cell.NumericValue.HasValue)
                {
                    var formatted = cell.Kind switch
                    {
                        OpenXmlCellKind.Integer => ((long)cell.NumericValue.Value).ToString(CultureInfo.InvariantCulture),
                        OpenXmlCellKind.Currency or OpenXmlCellKind.Percentage => cell.NumericValue.Value.ToString("0.00", CultureInfo.InvariantCulture),
                        _ => cell.NumericValue.Value.ToString("G29", CultureInfo.InvariantCulture)
                    };
                    lineBuilder.Append(formatted);
                }
                else
                {
                    lineBuilder.Append(CsvSanitizer.EscapeCsvField(cell.TextValue));
                }
            }

            await writer.WriteLineAsync(lineBuilder.ToString().AsMemory(), cancellationToken);
        }

        await writer.FlushAsync(cancellationToken);
    }
}
