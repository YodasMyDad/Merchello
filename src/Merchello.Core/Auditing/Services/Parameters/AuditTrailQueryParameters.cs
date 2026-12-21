using Merchello.Core.Auditing.Models;

namespace Merchello.Core.Auditing.Services.Parameters;

public class AuditTrailQueryParameters
{
    public string? EntityType { get; init; }
    public Guid? EntityId { get; init; }
    public AuditAction? Action { get; init; }
    public Guid? UserId { get; init; }
    public string? Source { get; init; }
    public Guid? CorrelationId { get; init; }
    public string? SearchTerm { get; init; }
    public DateTime? FromDate { get; init; }
    public DateTime? ToDate { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 50;

    /// <summary>
    /// Controls whether <see cref="SearchTerm"/> may match email-bearing PII columns.
    /// Defaults to <see langword="true"/> for backward compatibility on internal service calls;
    /// backoffice API controllers derive this from <c>Merchello.Customers.Read</c>.
    /// </summary>
    public bool CanSearchCustomerPii { get; init; } = true;
}
