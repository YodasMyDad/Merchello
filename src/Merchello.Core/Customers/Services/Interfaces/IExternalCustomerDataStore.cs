namespace Merchello.Core.Customers.Services.Interfaces;

/// <summary>
/// A place outside Merchello that keeps copies of customer data which Merchello can neither export nor erase, such as the
/// run history of Umbraco Automate. Register an implementation in DI as <see cref="IExternalCustomerDataStore"/>. Staff
/// then see it in the checklist after an erasure, and in the list of what an access export leaves out.
/// </summary>
public interface IExternalCustomerDataStore
{
    /// <summary>
    /// What the place is called, for example "Automation run history".
    /// </summary>
    string Name { get; }

    /// <summary>
    /// The product or company that keeps the data.
    /// </summary>
    string Provider { get; }

    /// <summary>
    /// What staff have to do there after an erasure.
    /// </summary>
    string ErasureAction { get; }

    /// <summary>
    /// Why the data is not in an access export, and where to look.
    /// </summary>
    string ExportNotice { get; }
}
