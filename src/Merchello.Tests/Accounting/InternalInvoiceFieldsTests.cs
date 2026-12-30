using System.Text.RegularExpressions;
using Merchello.Services;
using Merchello.Tests.Customers;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting;

/// <summary>
/// Everything that Merchello writes down on an invoice for itself is a field that staff cannot edit.
/// </summary>
public partial class InternalInvoiceFieldsTests
{
    // The groups of GdprDataManifest, which another test keeps complete, that hold fields of an invoice
    private static readonly string[] GroupsWithoutInvoiceFields =
        ["What was sold", "Product settings", "On a", "On the customer record", "Belongs to", "The plan", "Passed along", "Delivery progress", "Where an imported", "How the price"];

    // Written on order lines only, or by the shop's own code: "taxjar:exemption_type" is an option for developers
    private static readonly string[] NotOnTheInvoice = ["LatePaymentHold", "LatePaymentUnreservedStock", "UcpAgentId", "UcpProtocol", "taxCode", "CustomPropertiesHash", "taxjar:exemption_type"];

    [Fact]
    public void EveryFieldThatMerchelloWritesOnAnInvoice_IsInternal()
    {
        var written = ExtendedDataWriteScanner.ScanProduct()
            .Where(write => write.IsConstantKey && InvoiceData().IsMatch(write.Target))
            .Select(write => write.Key);
        var classified = GdprDataManifest.KeptKeys
            .Where(group => !GroupsWithoutInvoiceFields.Any(start => group.Reason.StartsWith(start, StringComparison.Ordinal)))
            .Select(group => group.Keys)
            .Append(GdprDataManifest.RemovedKeys)
            .SelectMany(names => names.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(name => !name.StartsWith("Shopify:", StringComparison.Ordinal));

        written.Concat(classified).Distinct().Except(NotOnTheInvoice).Where(name => !InternalInvoiceFields.Contains(name)).ShouldBeEmpty(
            "New fields on an invoice. Add them to InternalInvoiceFields, so that nobody can overwrite them on the order page.");
    }

    [Theory]
    [InlineData("paymentrefundattempts", true)]
    [InlineData(" PAYMENTLINK:url ", true)]
    [InlineData("Merchello:SomethingNew", true)]
    [InlineData("erpReference", false)]
    [InlineData("PaymentTermsNote", false)]
    [InlineData("taxjar:exemption_type", false)]
    public void Contains_IgnoresLetterCaseAndSpaces(string name, bool isInternal) => InternalInvoiceFields.Contains(name).ShouldBe(isInternal);

    [GeneratedRegex(@"\w*[iI]nv(oice)?\w*[!?]*\.ExtendedData")]
    private static partial Regex InvoiceData();
}
