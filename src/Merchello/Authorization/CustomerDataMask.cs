using System.Text.RegularExpressions;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Core.Authorization;

namespace Merchello.Authorization;

/// <summary>
/// Hides customer data on pages that open without <c>Merchello.Customers.Read</c>: the audit trail, e-mail and webhook
/// logs, the waiting list, gift cards and reviews.
/// </summary>
internal static partial class CustomerDataMask
{
    private const string HiddenEmail = "[redacted-email]";
    private const string HiddenText = "[redacted]";

    public static bool CanViewCustomers(this IMerchelloCurrentUserPermissionService? permissions) =>
        permissions?.HasPermission(MerchelloPermissions.Customers.Read) == true;

    /// <summary>For a field that holds one or more e-mail addresses.</summary>
    public static string? Email(string? value) => string.IsNullOrWhiteSpace(value) ? value : HiddenEmail;

    /// <summary>For a field with other customer data: a name, a message, a whole document.</summary>
    public static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? value : HiddenText;

    /// <summary>For a text that may mention an e-mail address. The rest stays readable.</summary>
    public static string? EmailsIn(string? text) => string.IsNullOrWhiteSpace(text) ? text : EmailPattern().Replace(text, HiddenEmail);

    [GeneratedRegex("""[^\s@<>()\[\]{},;:"\\/=&?]+@[^\s@<>()\[\]{},;:"'\\/=&?]+\.[^\s@<>()\[\]{},;:"'\\/=&?.]{2,}""", RegexOptions.CultureInvariant)]
    private static partial Regex EmailPattern();
}
