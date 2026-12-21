using System.Globalization;
using System.Text;
using Merchello.Core.ProductSync.Models;
using Merchello.Core.ProductSync.Services.Interfaces;
using Microsoft.Extensions.Options;

namespace Merchello.Core.ProductSync.Services;

public class ShopifyCsvMapper(IOptions<ProductSyncSettings>? options = null) : IShopifyCsvMapper
{
    private readonly int? _maxCsvBytes = options?.Value.MaxCsvBytes;

    public async Task<ProductSyncCsvDocument> ParseAsync(
        Stream csvStream,
        ProductSyncProfile profile,
        CancellationToken cancellationToken = default)
    {
        if (csvStream.CanSeek)
        {
            csvStream.Seek(0, SeekOrigin.Begin);
            if (_maxCsvBytes.HasValue && csvStream.Length > _maxCsvBytes.Value)
            {
                throw new InvalidOperationException(
                    $"CSV exceeded the maximum allowed size of {_maxCsvBytes.Value} bytes.");
            }
        }

        Stream readStream = _maxCsvBytes.HasValue
            ? new ByteCountingStream(csvStream, _maxCsvBytes.Value)
            : csvStream;

        try
        {
            using var reader = new StreamReader(
                readStream,
                Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true,
                bufferSize: 8192,
                leaveOpen: true);

            List<string>? headers = null;
            var rows = new List<ProductSyncCsvRow>();
            var rawRecordIndex = 0;

            await foreach (var record in ReadRecordsAsync(reader, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (headers == null)
                {
                    headers = record.Select(x => x.Trim()).ToList();
                    rawRecordIndex = 1;
                    continue;
                }

                rawRecordIndex++;
                if (record.All(x => string.IsNullOrWhiteSpace(x)))
                {
                    continue;
                }

                var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                for (var columnIndex = 0; columnIndex < headers.Count; columnIndex++)
                {
                    var header = headers[columnIndex];
                    var value = columnIndex < record.Count
                        ? record[columnIndex]
                        : null;

                    values[header] = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
                }

                // Row numbers are 1-based and include the header row.
                rows.Add(new ProductSyncCsvRow(rawRecordIndex, values));
            }

            if (headers == null)
            {
                return new ProductSyncCsvDocument();
            }

            return new ProductSyncCsvDocument
            {
                Headers = headers,
                Rows = rows
            };
        }
        finally
        {
            if (!ReferenceEquals(readStream, csvStream))
            {
                await readStream.DisposeAsync();
            }
        }
    }

    public async Task WriteAsync(
        Stream destinationStream,
        ProductSyncProfile profile,
        IReadOnlyList<ProductSyncCsvRow> rows,
        CancellationToken cancellationToken = default)
    {
        var headers = profile == ProductSyncProfile.ShopifyStrict
            ? ShopifyCsvSchema.BaseExportHeaders.ToList()
            : ShopifyCsvSchema.ExtendedExportHeaders.ToList();

        var metaFieldHeaders = rows
            .SelectMany(x => x.Values.Keys)
            .Where(x => x.StartsWith("Metafield:", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var header in metaFieldHeaders)
        {
            if (!headers.Contains(header, StringComparer.OrdinalIgnoreCase))
            {
                headers.Add(header);
            }
        }

        using var writer = new StreamWriter(destinationStream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), leaveOpen: true);
        await writer.WriteLineAsync(string.Join(",", headers.Select(EscapeCsvValue)).AsMemory(), cancellationToken);

        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var values = headers
                .Select(header => row[header] ?? string.Empty)
                .Select(EscapeCsvValue);

            await writer.WriteLineAsync(string.Join(",", values).AsMemory(), cancellationToken);
        }

        await writer.FlushAsync(cancellationToken);
    }

    public async Task WriteAsync(
        Stream destinationStream,
        ProductSyncProfile profile,
        IAsyncEnumerable<ProductSyncCsvRow> rows,
        CancellationToken cancellationToken = default)
    {
        var headers = profile == ProductSyncProfile.ShopifyStrict
            ? ShopifyCsvSchema.BaseExportHeaders.ToList()
            : ShopifyCsvSchema.ExtendedExportHeaders.ToList();

        await using var writer = new StreamWriter(
            destinationStream,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
            bufferSize: 16384,
            leaveOpen: true);

        await writer.WriteLineAsync(string.Join(",", headers.Select(EscapeCsvValue)).AsMemory(), cancellationToken);

        var written = 0;
        await foreach (var row in rows.WithCancellation(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var values = headers
                .Select(header => row[header] ?? string.Empty)
                .Select(EscapeCsvValue);

            await writer.WriteLineAsync(string.Join(",", values).AsMemory(), cancellationToken);
            written++;

            if (written % 500 == 0)
            {
                await writer.FlushAsync(cancellationToken);
            }
        }

        await writer.FlushAsync(cancellationToken);
    }

    private static async IAsyncEnumerable<List<string>> ReadRecordsAsync(
        StreamReader reader,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var buffer = new char[8192];
        List<string> currentRecord = [];
        var fieldBuilder = new StringBuilder();
        var inQuotes = false;
        var pendingQuoteInQuotedField = false;
        var pendingCarriageReturn = false;

        while (true)
        {
            var charsRead = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (charsRead == 0)
            {
                break;
            }

            for (var i = 0; i < charsRead; i++)
            {
                var c = buffer[i];

                if (pendingCarriageReturn)
                {
                    pendingCarriageReturn = false;
                    if (c == '\n')
                    {
                        continue;
                    }
                }

                if (pendingQuoteInQuotedField)
                {
                    pendingQuoteInQuotedField = false;
                    if (c == '"')
                    {
                        // Escaped double-quote ("") inside a quoted field
                        fieldBuilder.Append('"');
                        continue;
                    }

                    // Previous quote closed the quoted field; process current character outside quotes
                    inQuotes = false;
                }

                if (inQuotes)
                {
                    if (c == '"')
                    {
                        pendingQuoteInQuotedField = true;
                    }
                    else if (c == '\r')
                    {
                        // Normalize quoted multiline fields to LF so behavior is platform-consistent.
                        fieldBuilder.Append('\n');
                        pendingCarriageReturn = true;
                    }
                    else
                    {
                        fieldBuilder.Append(c);
                    }

                    continue;
                }

                switch (c)
                {
                    case '"':
                        if (fieldBuilder.Length == 0)
                        {
                            inQuotes = true;
                        }
                        else
                        {
                            fieldBuilder.Append('"');
                        }
                        break;
                    case ',':
                        currentRecord.Add(fieldBuilder.ToString());
                        fieldBuilder.Clear();
                        break;
                    case '\r':
                        currentRecord.Add(fieldBuilder.ToString());
                        fieldBuilder.Clear();
                        yield return currentRecord;
                        currentRecord = [];
                        pendingCarriageReturn = true;
                        break;
                    case '\n':
                        currentRecord.Add(fieldBuilder.ToString());
                        fieldBuilder.Clear();
                        yield return currentRecord;
                        currentRecord = [];
                        break;
                    default:
                        fieldBuilder.Append(c);
                        break;
                }
            }
        }

        // Final row at EOF
        if (fieldBuilder.Length > 0 || currentRecord.Count > 0)
        {
            currentRecord.Add(fieldBuilder.ToString());
            yield return currentRecord;
        }
    }

    private static string EscapeCsvValue(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var output = ShouldNeutralizeFormula(value)
            ? "'" + value
            : value;

        if (output.Contains(',') || output.Contains('"') || output.Contains('\n') || output.Contains('\r'))
        {
            return $"\"{output.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
        }

        return output;
    }

    private static bool ShouldNeutralizeFormula(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        var first = value[0];
        if (first is '=' or '@' or '\t' or '\r' or '\n')
        {
            return true;
        }

        var trimmedStart = value.TrimStart();
        if (trimmedStart.Length > 0)
        {
            var trimmedFirst = trimmedStart[0];
            if (trimmedFirst is '=' or '@')
            {
                return true;
            }

            if (trimmedFirst is '+' or '-')
            {
                // Allow plain signed numbers (e.g. "-12.50") without breaking spreadsheet numeric columns.
                return !decimal.TryParse(trimmedStart, NumberStyles.Number, CultureInfo.InvariantCulture, out _);
            }
        }

        return false;
    }

    private sealed class ByteCountingStream(Stream inner, int maxBytes) : Stream
    {
        private long _totalBytesRead;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            AccountBytes(read);
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken);
            AccountBytes(read);
            return read;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var read = await inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken);
            AccountBytes(read);
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private void AccountBytes(int bytesRead)
        {
            if (bytesRead <= 0)
            {
                return;
            }

            _totalBytesRead += bytesRead;
            if (_totalBytesRead > maxBytes)
            {
                throw new InvalidOperationException(
                    $"CSV exceeded the maximum allowed size of {maxBytes} bytes.");
            }
        }
    }
}
