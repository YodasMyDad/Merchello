using PaypalServerSdk.Standard.Exceptions;

namespace Merchello.Core.Payments.Providers.PayPal;

public partial class PayPalPaymentProvider
{
    /// <summary>
    /// The card, bank or account that the shopper chose was refused. Nothing was charged, and another one can work.
    /// See https://developer.paypal.com/docs/checkout/standard/customize/handle-funding-failures/
    /// </summary>
    private const string InstrumentDeclined = "INSTRUMENT_DECLINED";

    /// <summary>
    /// The business account may not save payment methods. PayPal then refuses every order that asks for it. The Vault feature
    /// of the app is not enough: PayPal must also approve the account.
    /// </summary>
    private const string SavingNotAllowed = "NOT_ENABLED_TO_VAULT_PAYMENT_SOURCE";

    private const string SavingNotAllowedMessage =
        "PayPal cannot save your account in this shop. Please use another payment method.";

    private static bool IsDeclined(ApiException exception) => HasIssue(exception, InstrumentDeclined);

    private static bool HasIssue(ApiException exception, string issue) =>
        exception is ErrorException { Details: { } details } && details.Any(detail => detail.Issue == issue);

    /// <summary>
    /// Why PayPal refused. The message of the exception only describes the HTTP status, for example "The request failed
    /// because it either is semantically incorrect or failed business validation", which helps neither shoppers nor staff.
    /// </summary>
    private static string DescribeRefusal(ApiException exception)
    {
        if (IsDeclined(exception))
        {
            return "PayPal could not charge the chosen card or account. Please choose another one in PayPal or pay another way.";
        }

        if (HasIssue(exception, SavingNotAllowed))
        {
            return SavingNotAllowedMessage;
        }

        var reason = (exception as ErrorException)?.Details?
            .Select(detail => detail.Description)
            .FirstOrDefault(description => !string.IsNullOrWhiteSpace(description));
        return reason ?? exception.Message;
    }
}
