using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Services.Interfaces;

namespace Merchello.Core.Customers.Services;

/// <summary>
/// The records a DSAR export leaves out. They are listed in the export itself, so whoever answers the request knows
/// what is missing and can add it by hand.
/// </summary>
internal static class DsarOmittedRecords
{
    public const string UploadedFiles = "Uploaded files";
    public const string EmailContent = "Email content and attachments";
    public const string WebhookDeliveries = "Webhook deliveries";
    public const string FulfilmentWebhooks = "Fulfilment webhook messages";
    public const string AgentSessions = "Checkouts by AI agents";
    public const string ImportsAndExports = "Imports and exports";
    public const string AssistantProposals = "Proposed changes from AI assistants";
    public const string NamedCustomerRules = "Discounts, offers and segments that name the customer";
    public const string RiskAndDisputes = "Fraud checks and payment disputes";
    public const string SecuritySecrets = "Codes, tokens and gateway references";
    public const string TechnicalData = "Technical data stored with orders";
    public const string OrderAuditTrail = "Audit trail of orders and other records";
    public const string ReviewVotes = "Review votes";
    public const string InternalNotes = "Internal notes";
    public const string OtherAddress = "Records found by another email address";
    public const string OperationalLogs = "Emails sent, offers seen and audit trail";

    public static List<DsarOmittedDataDto> Get(bool includeOperationalLogs, bool includeInternalNotes)
    {
        List<DsarOmittedDataDto> omitted =
        [
            Create(UploadedFiles, "Files for personalised products and review photos are not part of this file. Download them from the order or the review."),
            Create(EmailContent, "With operational logs, emails are listed with their subject and dates. Open the delivery in the backoffice to see the text."),
            Create(WebhookDeliveries, "These are copies of records in this export, sent to the systems you connected. Ask those systems for their own data."),
            Create(FulfilmentWebhooks, "These are status messages about orders in this export. They are deleted after a while."),
            Create(AgentSessions, "These are short-lived copies of baskets and orders. The orders themselves are in this export."),
            Create(ImportsAndExports, "Import and export files, their previews and their row messages are copies of records in this export, and hold other customers' data too."),
            Create(AssistantProposals, "The text of a proposed change can mention the customer. Look in the list of proposals."),
            Create(NamedCustomerRules, "A discount, an offer or a segment rule can name one customer. Segments the customer is a member of are in this export."),
            Create(RiskAndDisputes, "Fraud scores and dispute details are left out because sharing them can weaken fraud checks. Look at the payment on the order."),
            Create(SecuritySecrets, "Gift card PINs, download and recovery links, and payment gateway references are secrets, not information about the customer."),
            Create(TechnicalData, "Extra values that the shop, its packages or an import stored with an order, a payment or a shipment. Look at the order."),
            Create(OrderAuditTrail, "With operational logs, only entries about the customer record itself are included. Entries about orders and other records are in the audit trail."),
            Create(ReviewVotes, "A vote is stored under a scrambled code instead of a name, and only says whether a review was helpful.")
        ];

        if (!includeOperationalLogs)
        {
            omitted.Add(Create(OperationalLogs, "Not asked for. Export again with operational logs to include them."));
        }

        if (!includeInternalNotes)
        {
            omitted.Add(Create(InternalNotes, "Staff notes on the customer, orders, segments and returns, and the old and new values in the audit trail, can mention other people. Review them, then export again with internal notes if they should be included."));
        }
        else
        {
            omitted.Add(Create(InternalNotes, "Staff notes on returns, individual orders and segment memberships are not included. Look at the order or the return."));
        }

        return omitted;
    }

    /// <summary>
    /// For orders that carry the address of another customer. The file goes to the person who asked, so it does not say
    /// that the address has an account.
    /// </summary>
    public static DsarOmittedDataDto CreateOtherAddress(IReadOnlyCollection<string> orderNumbers) =>
        Create(OtherAddress, $"An order in this export carries an email address that is not the one on the customer record: {string.Join(", ", orderNumbers)}. Baskets, gift cards, emails and other records that only that address leads to are not included.");

    /// <summary>
    /// Copies that another system keeps, such as the run history of Umbraco Automate.
    /// </summary>
    public static DsarOmittedDataDto CreateExternal(IExternalCustomerDataStore store) => Create(store.Name, store.ExportNotice);

    /// <summary>
    /// A part of the export that could not be collected. Without this the export would look complete.
    /// </summary>
    public static DsarOmittedDataDto CreateFailed(string sectionKey) =>
        Create(sectionKey, "This part could not be collected because of an error. See the log, then export again.");

    private static DsarOmittedDataDto Create(string recordType, string reason) => new() { RecordType = recordType, Reason = reason };
}
