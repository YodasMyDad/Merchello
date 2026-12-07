namespace Merchello.Core.Customers.Services.Interfaces;

/// <summary>
/// Optional plugin interface allowing third-party packages or site integrators to contribute
/// additional custom personal data sections into a customer's GDPR DSAR export package.
/// Register implementations in DI as <see cref="IDsarExportContributor"/>.
/// </summary>
public interface IDsarExportContributor
{
    /// <summary>
    /// Unique JSON property key placed under <c>contributedData</c> in the DSAR export.
    /// </summary>
    string SectionKey { get; }

    /// <summary>
    /// Collects JSON-serializable personal data for the specified customer, or returns <see langword="null"/> if none exists.
    /// </summary>
    Task<object?> CollectAsync(Guid customerId, string customerEmail, CancellationToken ct = default);
}
