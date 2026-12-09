namespace Merchello.Core.Accounting.Services.Parameters;

/// <summary>
/// Context passed to <see cref="Interfaces.IInvoiceNumberGenerator"/> when formatting or generating invoice numbers.
/// </summary>
public class InvoiceNumberGenerationContext
{
    /// <summary>
    /// Store invoice number prefix (default "INV-").
    /// </summary>
    public string Prefix { get; init; } = "INV-";

    /// <summary>
    /// Optional template with tokens {Prefix}, {Seq}, {Seq:D6}, {Year}, {Month}, {Day}, {StoreKey}.
    /// Null or whitespace falls back to legacy "{Prefix}{Seq:D4}".
    /// </summary>
    public string? Template { get; init; }

    /// <summary>
    /// Store key identifier (default "default").
    /// </summary>
    public string StoreKey { get; init; } = "default";

    /// <summary>
    /// Optional explicit store ID used to scope sequential invoice numbers per store.
    /// </summary>
    public Guid? StoreId { get; init; }

    /// <summary>
    /// Sequence number (used by sequential generators and template previews).
    /// </summary>
    public long Sequence { get; init; } = 1;

    /// <summary>
    /// Reference UTC timestamp (defaults to DateTime.UtcNow).
    /// </summary>
    public DateTime UtcNow { get; init; } = DateTime.UtcNow;
}
