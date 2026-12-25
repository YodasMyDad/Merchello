namespace Merchello.Core.Accounting.Models;

/// <summary>
/// A customer statement as PDF, with what staff should know about it.
/// </summary>
/// <param name="Pdf">The document for the customer.</param>
/// <param name="OmittedInvoiceCount">
/// How many invoices are not on the statement because they were placed with an email address that is not the customer's.
/// The document itself does not mention them: they may be somebody else's.
/// </param>
public sealed record CustomerStatementPdf(byte[] Pdf, int OmittedInvoiceCount);
