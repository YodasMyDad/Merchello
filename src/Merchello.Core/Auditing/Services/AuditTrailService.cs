using System.Globalization;
using System.Text;
using System.Text.Json;
using Merchello.Core.Auditing.Dtos;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Auditing.Services.Interfaces;
using Merchello.Core.Auditing.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Csv;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shared.Services.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PdfSharp.Drawing;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Auditing.Services;

/// <summary>
/// Append-only compliance audit trail service with multi-store scoping and CSV/JSON/PDF exports.
/// </summary>
public class AuditTrailService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    AuditTrailEntryFactory entryFactory,
    IOptionsMonitor<AuditTrailOptions> optionsMonitor,
    ILogger<AuditTrailService> logger,
    IAuditUserContext? auditUserContext = null,
    IStoreContext? storeContext = null,
    IPdfService? pdfService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null) : IAuditTrailService
{
    private const int MaxPageSize = 200;
    private const int MaxExportRows = 10_000;
    private const int MaxHistoryRows = 500;

    private static readonly JsonSerializerOptions ExportJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private static readonly JsonSerializerOptions ChangesParseOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public async Task<CrudResult<AuditTrailEntry>> LogAsync(
        LogAuditEntryParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<AuditTrailEntry>();
        if (parameters == null)
        {
            result.AddErrorMessage("Audit entry parameters are required.");
            return result;
        }

        var options = optionsMonitor.CurrentValue;
        if (!ShouldLog(options, parameters))
        {
            return result;
        }

        var entry = BuildEntry(parameters);

        await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync(async db =>
            {
                db.AuditTrailEntries.Add(entry);
                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();
        }, logger, $"AuditTrailService.LogAsync({parameters.EntityType})", ct);

        result.ResultObject = entry;
        return result;
    }

    public async Task<CrudResult<IEnumerable<AuditTrailEntry>>> LogBatchAsync(
        IEnumerable<LogAuditEntryParameters> parametersList,
        CancellationToken ct = default)
    {
        var result = new CrudResult<IEnumerable<AuditTrailEntry>>();
        if (parametersList == null)
        {
            result.ResultObject = [];
            return result;
        }

        var options = optionsMonitor.CurrentValue;
        if (!options.Enabled)
        {
            result.ResultObject = [];
            return result;
        }

        var entries = parametersList
            .Where(p => p != null && ShouldLog(options, p))
            .Select(BuildEntry)
            .ToList();

        if (entries.Count == 0)
        {
            result.ResultObject = [];
            return result;
        }

        await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync(async db =>
            {
                db.AuditTrailEntries.AddRange(entries);
                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();
        }, logger, "AuditTrailService.LogBatchAsync", ct);

        result.ResultObject = entries;
        return result;
    }

    public async Task<PaginatedList<AuditTrailEntry>> QueryAsync(
        AuditTrailQueryParameters parameters,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        var page = Math.Max(1, parameters.Page);
        var pageSize = Math.Clamp(parameters.PageSize, 1, MaxPageSize);

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = BuildFilteredQuery(db, parameters);
            var totalCount = await query.CountAsync(ct);
            var items = await query
                .OrderByDescending(e => e.DateCreated)
                .ThenByDescending(e => e.Id)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(ct);

            return new PaginatedList<AuditTrailEntry>(items, totalCount, page, pageSize);
        });
        scope.Complete();

        return result;
    }

    public async Task<AuditTrailEntry?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var entry = await scope.ExecuteWithContextAsync(async db =>
            await db.AuditTrailEntries
                .AsNoTracking()
                .ApplyStoreScope(storeContext, e => e.StoreId)
                .FirstOrDefaultAsync(e => e.Id == id, ct));
        scope.Complete();

        return entry;
    }

    public async Task<IReadOnlyList<AuditTrailEntry>> GetEntityHistoryAsync(
        string entityType,
        Guid entityId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(entityType) || entityId == Guid.Empty)
        {
            return [];
        }

        var normalizedType = entityType.Trim();
        using var scope = efCoreScopeProvider.CreateScope();
        var items = await scope.ExecuteWithContextAsync(async db =>
            await db.AuditTrailEntries
                .AsNoTracking()
                .ApplyStoreScope(storeContext, e => e.StoreId)
                .Where(e =>
                    (e.EntityType == normalizedType && e.EntityId == entityId) ||
                    (e.ParentEntityType == normalizedType && e.ParentEntityId == entityId))
                .OrderByDescending(e => e.DateCreated)
                .ThenByDescending(e => e.Id)
                .Take(MaxHistoryRows)
                .ToListAsync(ct));
        scope.Complete();

        return items;
    }

    public async Task<IReadOnlyList<AuditTrailEntry>> GetUserActivityAsync(
        Guid userId,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken ct = default)
    {
        if (userId == Guid.Empty)
        {
            return [];
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var items = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.AuditTrailEntries
                .AsNoTracking()
                .ApplyStoreScope(storeContext, e => e.StoreId)
                .Where(e => e.UserId == userId);

            if (from.HasValue)
            {
                query = query.Where(e => e.DateCreated >= from.Value);
            }

            if (to.HasValue)
            {
                query = query.Where(e => e.DateCreated <= to.Value);
            }

            return await query
                .OrderByDescending(e => e.DateCreated)
                .ThenByDescending(e => e.Id)
                .Take(MaxHistoryRows)
                .ToListAsync(ct);
        });
        scope.Complete();

        return items;
    }

    public async Task<IReadOnlyList<AuditTrailEntry>> GetByCorrelationIdAsync(
        Guid correlationId,
        CancellationToken ct = default)
    {
        if (correlationId == Guid.Empty)
        {
            return [];
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var items = await scope.ExecuteWithContextAsync(async db =>
            await db.AuditTrailEntries
                .AsNoTracking()
                .ApplyStoreScope(storeContext, e => e.StoreId)
                .Where(e => e.CorrelationId == correlationId)
                .OrderByDescending(e => e.DateCreated)
                .ThenByDescending(e => e.Id)
                .Take(MaxHistoryRows)
                .ToListAsync(ct));
        scope.Complete();

        return items;
    }

    public async Task<AuditTrailFilterOptionsDto> GetFilterOptionsAsync(CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var (entityTypes, sources) = await scope.ExecuteWithContextAsync(async db =>
        {
            var scoped = db.AuditTrailEntries
                .AsNoTracking()
                .ApplyStoreScope(storeContext, e => e.StoreId);

            var types = await scoped
                .Select(e => e.EntityType)
                .Distinct()
                .OrderBy(t => t)
                .ToListAsync(ct);

            var srcs = await scoped
                .Where(e => e.Source != null && e.Source != "")
                .Select(e => e.Source!)
                .Distinct()
                .OrderBy(s => s)
                .ToListAsync(ct);

            return (types, srcs);
        });
        scope.Complete();

        return new AuditTrailFilterOptionsDto
        {
            EntityTypes = entityTypes,
            Sources = sources
        };
    }

    public async Task<Stream> ExportAsync(
        AuditTrailExportParameters parameters,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        var maxRows = Math.Clamp(parameters.MaxRows, 1, MaxExportRows);
        var queryParameters = new AuditTrailQueryParameters
        {
            EntityType = parameters.EntityType,
            EntityId = parameters.EntityId,
            Action = parameters.Action,
            UserId = parameters.UserId,
            Source = parameters.Source,
            CorrelationId = parameters.CorrelationId,
            SearchTerm = parameters.SearchTerm,
            FromDate = parameters.FromDate,
            ToDate = parameters.ToDate,
            Page = 1,
            PageSize = maxRows
        };

        List<AuditTrailEntry> entries;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            entries = await scope.ExecuteWithContextAsync(async db =>
                await BuildFilteredQuery(db, queryParameters)
                    .OrderByDescending(e => e.DateCreated)
                    .ThenByDescending(e => e.Id)
                    .Take(maxRows)
                    .ToListAsync(ct));
            scope.Complete();
        }

        return parameters.Format switch
        {
            ExportFormat.Json => BuildJsonExportStream(entries),
            ExportFormat.Pdf => await BuildPdfExportStreamAsync(entries, parameters, ct),
            _ => BuildCsvExportStream(entries)
        };
    }

    private AuditTrailEntry BuildEntry(LogAuditEntryParameters parameters)
    {
        var actor = auditUserContext?.GetCurrentActor();
        var resolvedStoreId = parameters.StoreId.HasValue && parameters.StoreId.Value != Guid.Empty
            ? parameters.StoreId
            : storeContext?.GetStampStoreId();

        return entryFactory.Create(new CreateAuditTrailEntryParameters
        {
            StoreId = resolvedStoreId,
            EntityType = parameters.EntityType,
            EntityId = parameters.EntityId,
            EntityReference = parameters.EntityReference,
            Action = parameters.Action,
            ActionDescription = parameters.ActionDescription,
            FieldName = parameters.FieldName,
            OldValue = parameters.OldValue,
            NewValue = parameters.NewValue,
            Changes = parameters.Changes,
            UserId = parameters.UserId ?? actor?.UserId,
            UserName = !string.IsNullOrWhiteSpace(parameters.UserName) ? parameters.UserName : (actor?.UserName ?? "System"),
            UserEmail = !string.IsNullOrWhiteSpace(parameters.UserEmail) ? parameters.UserEmail : actor?.UserEmail,
            IpAddress = !string.IsNullOrWhiteSpace(parameters.IpAddress) ? parameters.IpAddress : actor?.IpAddress,
            UserAgent = !string.IsNullOrWhiteSpace(parameters.UserAgent) ? parameters.UserAgent : actor?.UserAgent,
            CorrelationId = parameters.CorrelationId ?? actor?.CorrelationId,
            Source = !string.IsNullOrWhiteSpace(parameters.Source) ? parameters.Source : (actor?.Source ?? "System"),
            ParentEntityId = parameters.ParentEntityId,
            ParentEntityType = parameters.ParentEntityType,
            ExtendedData = parameters.ExtendedData
        });
    }

    private static bool ShouldLog(AuditTrailOptions options, LogAuditEntryParameters parameters)
    {
        if (!options.Enabled)
        {
            return false;
        }

        if (options.ExcludedActions is { Length: > 0 } &&
            options.ExcludedActions.Contains(parameters.Action))
        {
            return false;
        }

        if (options.ExcludedEntityTypes is { Length: > 0 } &&
            options.ExcludedEntityTypes.Any(t => string.Equals(t, parameters.EntityType, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return true;
    }

    private IQueryable<AuditTrailEntry> BuildFilteredQuery(
        MerchelloDbContext db,
        AuditTrailQueryParameters parameters)
    {
        var query = db.AuditTrailEntries
            .AsNoTracking()
            .ApplyStoreScope(storeContext, e => e.StoreId);

        if (!string.IsNullOrWhiteSpace(parameters.EntityType))
        {
            var entityType = parameters.EntityType.Trim();
            query = query.Where(e => e.EntityType == entityType);
        }

        if (parameters.EntityId.HasValue && parameters.EntityId.Value != Guid.Empty)
        {
            var entityId = parameters.EntityId.Value;
            query = query.Where(e => e.EntityId == entityId || e.ParentEntityId == entityId);
        }

        if (parameters.Action.HasValue)
        {
            var action = parameters.Action.Value;
            query = query.Where(e => e.Action == action);
        }

        if (parameters.UserId.HasValue && parameters.UserId.Value != Guid.Empty)
        {
            var userId = parameters.UserId.Value;
            query = query.Where(e => e.UserId == userId);
        }

        if (!string.IsNullOrWhiteSpace(parameters.Source))
        {
            var source = parameters.Source.Trim();
            query = query.Where(e => e.Source == source);
        }

        if (parameters.CorrelationId.HasValue && parameters.CorrelationId.Value != Guid.Empty)
        {
            var correlationId = parameters.CorrelationId.Value;
            query = query.Where(e => e.CorrelationId == correlationId);
        }

        if (parameters.FromDate.HasValue)
        {
            var fromUtc = DateTime.SpecifyKind(parameters.FromDate.Value, DateTimeKind.Utc);
            query = query.Where(e => e.DateCreated >= fromUtc);
        }

        if (parameters.ToDate.HasValue)
        {
            var toUtc = DateTime.SpecifyKind(parameters.ToDate.Value, DateTimeKind.Utc);
            query = query.Where(e => e.DateCreated <= toUtc);
        }

        if (!string.IsNullOrWhiteSpace(parameters.SearchTerm))
        {
            var trimmed = parameters.SearchTerm.Trim();
            var lower = trimmed.ToLower();
            if (Guid.TryParse(trimmed, out var parsedGuid))
            {
                query = query.Where(e =>
                    e.Id == parsedGuid ||
                    e.EntityId == parsedGuid ||
                    e.ParentEntityId == parsedGuid ||
                    e.CorrelationId == parsedGuid ||
                    e.UserId == parsedGuid ||
                    (e.EntityReference != null && e.EntityReference.ToLower().Contains(lower)) ||
                    (e.ActionDescription != null && e.ActionDescription.ToLower().Contains(lower)));
            }
            else
            {
                query = query.Where(e =>
                    e.EntityType.ToLower().Contains(lower) ||
                    (e.EntityReference != null && e.EntityReference.ToLower().Contains(lower)) ||
                    (e.ActionDescription != null && e.ActionDescription.ToLower().Contains(lower)) ||
                    (e.UserName != null && e.UserName.ToLower().Contains(lower)) ||
                    (e.UserEmail != null && e.UserEmail.ToLower().Contains(lower)) ||
                    (e.Source != null && e.Source.ToLower().Contains(lower)) ||
                    (e.FieldName != null && e.FieldName.ToLower().Contains(lower)));
            }
        }

        return query;
    }

    private static MemoryStream BuildCsvExportStream(List<AuditTrailEntry> entries)
    {
        var stream = new MemoryStream();
        using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), leaveOpen: true))
        {
            writer.WriteLine(string.Join(",",
                "TimestampUtc",
                "Id",
                "StoreId",
                "EntityType",
                "EntityId",
                "EntityReference",
                "Action",
                "ActionDescription",
                "FieldName",
                "OldValue",
                "NewValue",
                "UserName",
                "UserEmail",
                "Source",
                "IpAddress",
                "CorrelationId",
                "ParentEntityType",
                "ParentEntityId"));

            foreach (var e in entries)
            {
                writer.WriteLine(string.Join(",",
                    CsvSanitizer.EscapeCsvField(e.DateCreated.ToString("O", CultureInfo.InvariantCulture)),
                    CsvSanitizer.EscapeCsvField(e.Id.ToString("D")),
                    CsvSanitizer.EscapeCsvField(e.StoreId?.ToString("D")),
                    CsvSanitizer.EscapeCsvField(e.EntityType),
                    CsvSanitizer.EscapeCsvField(e.EntityId.ToString("D")),
                    CsvSanitizer.EscapeCsvField(e.EntityReference),
                    CsvSanitizer.EscapeCsvField(e.Action.ToString()),
                    CsvSanitizer.EscapeCsvField(e.ActionDescription),
                    CsvSanitizer.EscapeCsvField(e.FieldName),
                    CsvSanitizer.EscapeCsvField(e.OldValue),
                    CsvSanitizer.EscapeCsvField(e.NewValue),
                    CsvSanitizer.EscapeCsvField(e.UserName),
                    CsvSanitizer.EscapeCsvField(e.UserEmail),
                    CsvSanitizer.EscapeCsvField(e.Source),
                    CsvSanitizer.EscapeCsvField(e.IpAddress),
                    CsvSanitizer.EscapeCsvField(e.CorrelationId?.ToString("D")),
                    CsvSanitizer.EscapeCsvField(e.ParentEntityType),
                    CsvSanitizer.EscapeCsvField(e.ParentEntityId?.ToString("D"))));
            }
        }

        stream.Position = 0;
        return stream;
    }

    private static MemoryStream BuildJsonExportStream(List<AuditTrailEntry> entries)
    {
        var payload = new
        {
            exportedAtUtc = DateTime.UtcNow,
            totalEntries = entries.Count,
            entries = entries.Select(e => new
            {
                e.Id,
                e.StoreId,
                e.DateCreated,
                e.EntityType,
                e.EntityId,
                e.EntityReference,
                Action = e.Action.ToString(),
                e.ActionDescription,
                e.FieldName,
                e.OldValue,
                e.NewValue,
                Changes = ParseChanges(e.ChangesJson),
                e.UserId,
                e.UserName,
                e.UserEmail,
                e.IpAddress,
                e.UserAgent,
                e.Source,
                e.CorrelationId,
                e.ParentEntityType,
                e.ParentEntityId,
                e.ExtendedData
            }).ToList()
        };

        var stream = new MemoryStream();
        JsonSerializer.Serialize(stream, payload, ExportJsonOptions);
        stream.Position = 0;
        return stream;
    }

    private async Task<MemoryStream> BuildPdfExportStreamAsync(
        List<AuditTrailEntry> entries,
        AuditTrailExportParameters parameters,
        CancellationToken ct)
    {
        var pdf = pdfService ?? new PdfService();
        var storeName = "Merchello";
        if (storeSettingsService != null)
        {
            try
            {
                var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
                if (!string.IsNullOrWhiteSpace(runtime.Merchello.Store.Name))
                {
                    storeName = runtime.Merchello.Store.Name;
                }
            }
            catch
            {
                // Keep default title
            }
        }

        using var document = pdf.CreateDocument("Compliance Audit Trail Report", PdfPageSize.A4);
        var (page, graphics) = pdf.AddPage(document, PdfPageSize.A4);
        try
        {
            var pageNumber = 1;

            var y = pdf.DrawHeader(graphics, page, "Compliance Audit Trail", storeName);
            y += 4;

            var filterParts = new List<string>
            {
                $"Generated: {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC",
                $"Entries: {entries.Count}"
            };
            if (!string.IsNullOrWhiteSpace(parameters.EntityType)) filterParts.Add($"Entity: {parameters.EntityType}");
            if (parameters.Action.HasValue) filterParts.Add($"Action: {parameters.Action.Value}");
            if (!string.IsNullOrWhiteSpace(parameters.Source)) filterParts.Add($"Source: {parameters.Source}");
            if (parameters.FromDate.HasValue) filterParts.Add($"From: {parameters.FromDate.Value:yyyy-MM-dd}");
            if (parameters.ToDate.HasValue) filterParts.Add($"To: {parameters.ToDate.Value:yyyy-MM-dd}");

            graphics.DrawString(string.Join("  |  ", filterParts), pdf.Fonts.Small, XBrushes.DimGray, pdf.Margins.Left, y);
            y += 18;

            var contentWidth = page.Width.Point - pdf.Margins.Left - pdf.Margins.Right;
            double[] colWidths = [92, 74, 96, 86, Math.Max(120, contentWidth - 348)];
            string[] headers = ["Timestamp (UTC)", "Action", "Entity", "Actor / Source", "Summary"];

            void DrawTableHeader()
            {
                var x = pdf.Margins.Left;
                graphics.DrawRectangle(XBrushes.WhiteSmoke, x, y - 10, contentWidth, 16);
                for (var i = 0; i < headers.Length; i++)
                {
                    graphics.DrawString(headers[i], pdf.Fonts.TableHeader, XBrushes.Black, x + 2, y);
                    x += colWidths[i];
                }
                y += 14;
                graphics.DrawLine(XPens.LightGray, pdf.Margins.Left, y - 4, pdf.Margins.Left + contentWidth, y - 4);
            }

            DrawTableHeader();

            var bottomLimit = page.Height.Point - pdf.Margins.Bottom - 20;
            foreach (var entry in entries)
            {
                if (y > bottomLimit)
                {
                    graphics.DrawString($"Page {pageNumber}", pdf.Fonts.Small, XBrushes.Gray, page.Width.Point - pdf.Margins.Right - 40, page.Height.Point - 20);
                    graphics.Dispose();
                    pageNumber++;
                    (page, graphics) = pdf.AddPage(document, PdfPageSize.A4);
                    y = pdf.Margins.Top + 10;
                    DrawTableHeader();
                }

                var x = pdf.Margins.Left;
                var timestamp = entry.DateCreated.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                var action = TruncateForPdf(entry.Action.ToString(), 18);
                var entity = TruncateForPdf(
                    string.IsNullOrWhiteSpace(entry.EntityReference)
                        ? entry.EntityType
                        : $"{entry.EntityType}: {entry.EntityReference}",
                    24);
                var actor = TruncateForPdf(
                    string.IsNullOrWhiteSpace(entry.Source)
                        ? (entry.UserName ?? "System")
                        : $"{entry.UserName ?? "System"} ({entry.Source})",
                    22);
                var summary = TruncateForPdf(entry.ActionDescription ?? entry.FieldName ?? string.Empty, 48);

                string[] cells = [timestamp, action, entity, actor, summary];
                for (var i = 0; i < cells.Length; i++)
                {
                    graphics.DrawString(cells[i], pdf.Fonts.Small, XBrushes.Black, x + 2, y);
                    x += colWidths[i];
                }

                y += 13;
            }

            graphics.DrawString($"Page {pageNumber}", pdf.Fonts.Small, XBrushes.Gray, page.Width.Point - pdf.Margins.Right - 40, page.Height.Point - 20);
        }
        finally
        {
            graphics.Dispose();
        }

        var stream = new MemoryStream();
        document.Save(stream, closeStream: false);
        stream.Position = 0;
        return stream;
    }

    internal static List<FieldChangeDto> ParseChanges(string? changesJson)
    {
        if (string.IsNullOrWhiteSpace(changesJson))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<FieldChangeDto>>(changesJson, ChangesParseOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string TruncateForPdf(string? value, int maxChars)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var singleLine = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return singleLine.Length <= maxChars ? singleLine : singleLine[..(maxChars - 1)] + "…";
    }
}
