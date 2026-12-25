namespace Merchello.Core.Customers.Services.Parameters;

/// <summary>
/// Parameters for deleting a customer without financial or legal history.
/// </summary>
public class DeleteCustomerParameters
{
    public required Guid CustomerId { get; set; }

    /// <summary>
    /// Keeps import and export files, sessions and runs that hold the customer. Set it only to undo something, such as
    /// reverting an import: that is not a privacy request. By default they are removed too.
    /// </summary>
    public bool KeepImportData { get; set; }
}
