using System.Globalization;
using System.Text;
using Merchello.Core.Discounts.Services.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Merchello.Controllers;

/// <summary>
/// Streams bulk coupon codes as UTF-8 BOM CSV in <see cref="ExecuteResultAsync"/> so Umbraco's
/// result filters (such as <c>DisableBrowserCacheAttribute</c>) execute before response headers are committed.
/// </summary>
internal sealed class BulkCouponCsvExportActionResult(
    IDiscountService discountService,
    Guid discountId,
    string? batchName,
    bool? redeemedOnly,
    string fileName) : ActionResult
{
    public override async Task ExecuteResultAsync(ActionContext context)
    {
        var ct = context.HttpContext.RequestAborted;
        var response = context.HttpContext.Response;

        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "text/csv; charset=utf-8";
        var disposition = new ContentDispositionHeaderValue("attachment")
        {
            FileName = fileName,
            FileNameStar = fileName
        };
        response.Headers[HeaderNames.ContentDisposition] = disposition.ToString();
        response.Headers[HeaderNames.CacheControl] = "no-store";
        response.Headers["X-Content-Type-Options"] = "nosniff";

        var utf8WithBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        await using var writer = new StreamWriter(response.Body, utf8WithBom, bufferSize: 16384, leaveOpen: true);
        await writer.WriteLineAsync("Code,BatchName,Status,RedemptionCount,MaxRedemptions,ExpiresAtUtc,RedeemedAtUtc,DateCreatedUtc");

        var nowUtc = DateTime.UtcNow;
        var written = 0;
        await foreach (var coupon in discountService.StreamBulkCouponCodesAsync(discountId, batchName, redeemedOnly, ct))
        {
            var status = coupon.IsRevoked
                ? "Revoked"
                : coupon.RedemptionCount >= coupon.MaxRedemptions
                    ? "Redeemed"
                    : coupon.ExpiresAtUtc.HasValue && coupon.ExpiresAtUtc.Value < nowUtc
                        ? "Expired"
                        : "Available";

            var line = string.Join(',',
                EscapeCsvField(coupon.Code),
                EscapeCsvField(coupon.BatchName),
                EscapeCsvField(status),
                coupon.RedemptionCount.ToString(CultureInfo.InvariantCulture),
                coupon.MaxRedemptions.ToString(CultureInfo.InvariantCulture),
                EscapeCsvField(coupon.ExpiresAtUtc?.ToString("O", CultureInfo.InvariantCulture)),
                EscapeCsvField(coupon.RedeemedAtUtc?.ToString("O", CultureInfo.InvariantCulture)),
                EscapeCsvField(coupon.DateCreated.ToString("O", CultureInfo.InvariantCulture)));

            await writer.WriteLineAsync(line);
            written++;
            if (written % 200 == 0)
            {
                await writer.FlushAsync(ct);
            }
        }

        await writer.FlushAsync(ct);
    }

    internal static string EscapeCsvField(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        // Neutralize spreadsheet formula injection (=, +, -, @, \t, \r, \n), including after leading whitespace
        var sanitized = value;
        var trimmedStart = sanitized.TrimStart(' ');
        if (sanitized[0] is '=' or '+' or '-' or '@' or '\t' or '\r' or '\n' ||
            (trimmedStart.Length > 0 && trimmedStart[0] is '=' or '+' or '-' or '@' or '\t' or '\r' or '\n'))
        {
            sanitized = "'" + sanitized;
        }

        if (sanitized.Contains(',') || sanitized.Contains('"') || sanitized.Contains('\n') || sanitized.Contains('\r'))
        {
            return $"\"{sanitized.Replace("\"", "\"\"")}\"";
        }

        return sanitized;
    }
}
