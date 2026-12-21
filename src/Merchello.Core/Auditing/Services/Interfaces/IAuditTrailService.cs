using Merchello.Core.Auditing.Dtos;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Auditing.Services.Parameters;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Auditing.Services.Interfaces;

/// <summary>
/// Append-only compliance audit trail service supporting multi-store isolation,
/// entity/user/correlation queries, and CSV/JSON/PDF exports.
/// </summary>
public interface IAuditTrailService
{
    Task<CrudResult<AuditTrailEntry>> LogAsync(
        LogAuditEntryParameters parameters,
        CancellationToken ct = default);

    Task<CrudResult<IEnumerable<AuditTrailEntry>>> LogBatchAsync(
        IEnumerable<LogAuditEntryParameters> parametersList,
        CancellationToken ct = default);

    Task<PaginatedList<AuditTrailEntry>> QueryAsync(
        AuditTrailQueryParameters parameters,
        CancellationToken ct = default);

    Task<AuditTrailEntry?> GetByIdAsync(Guid id, CancellationToken ct = default);

    Task<IReadOnlyList<AuditTrailEntry>> GetEntityHistoryAsync(
        string entityType,
        Guid entityId,
        CancellationToken ct = default);

    Task<IReadOnlyList<AuditTrailEntry>> GetUserActivityAsync(
        Guid userId,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken ct = default);

    Task<IReadOnlyList<AuditTrailEntry>> GetByCorrelationIdAsync(
        Guid correlationId,
        CancellationToken ct = default);

    Task<AuditTrailFilterOptionsDto> GetFilterOptionsAsync(CancellationToken ct = default);

    Task<Stream> ExportAsync(
        AuditTrailExportParameters parameters,
        CancellationToken ct = default);
}
