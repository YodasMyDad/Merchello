using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;

namespace Merchello.Core.Accounting.Services.Interfaces;

/// <summary>
/// Pluggable invoice number generator. Registered in DI so host applications can customize
/// numbering schemes (e.g., sequential templates or compact sortable IDs).
/// </summary>
public interface IInvoiceNumberGenerator
{
    /// <summary>
    /// Formats a preview or candidate invoice number without querying the database.
    /// </summary>
    string FormatNumber(InvoiceNumberGenerationContext context);

    /// <summary>
    /// Generates the next unique invoice number using the current database context.
    /// </summary>
    Task<string> GenerateNextAsync(
        MerchelloDbContext db,
        InvoiceNumberGenerationContext context,
        CancellationToken cancellationToken = default);
}
