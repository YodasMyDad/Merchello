namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// A kind of record that can hold the customer's data and is not in the DSAR export, and why.
/// </summary>
public class DsarOmittedDataDto
{
    /// <summary>
    /// What is left out, for example "Import and export files".
    /// </summary>
    public string RecordType { get; set; } = string.Empty;

    /// <summary>
    /// Why it is left out, and where to find it when that helps.
    /// </summary>
    public string Reason { get; set; } = string.Empty;
}
