using Merchello.Core.Customers.Services.Interfaces;

namespace Merchello.Automate.Security;

/// <summary>
/// Umbraco Automate stores the data of each trigger and step with the run. Order, customer and payment triggers hold the
/// customer's email address, name or phone number, and Automate has no public way to remove one run.
/// </summary>
internal sealed class AutomationRunHistoryDataStore : IExternalCustomerDataStore
{
    public string Name => "Automation run history";

    public string Provider => "Umbraco Automate";

    public string ErasureAction =>
        "Runs of automations about this customer's orders can hold their email address, name and phone number. Umbraco Automate deletes them when its retention time is over.";

    public string ExportNotice =>
        "Runs of automations hold copies of the data they worked with, such as the email address and name on an order. Look in the run history of the automation.";
}
