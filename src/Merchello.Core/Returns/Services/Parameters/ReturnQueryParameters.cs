using Merchello.Core.Returns.Models;

namespace Merchello.Core.Returns.Services.Parameters;

public class ReturnQueryParameters
{
    public ReturnStatus? Status { get; init; }
    public IReadOnlyList<ReturnStatus>? Statuses { get; init; }
    public ReturnType? ReturnType { get; init; }
    public string? Search { get; init; }
    public Guid? InvoiceId { get; init; }
    public Guid? CustomerId { get; init; }

    /// <summary>
    /// Leaves out the returns of these invoices, also from the total.
    /// </summary>
    public IReadOnlyCollection<Guid>? ExcludedInvoiceIds { get; init; }
    public DateTime? DateFrom { get; init; }
    public DateTime? DateTo { get; init; }
    public string? SortBy { get; init; }
    public string? SortDirection { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 25;

    /// <summary>
    /// When false, search term matching excludes customer billing email addresses (used by AI/MCP tools when caller lacks PII permission).
    /// </summary>
    public bool CanSearchCustomerEmail { get; init; } = true;
}
