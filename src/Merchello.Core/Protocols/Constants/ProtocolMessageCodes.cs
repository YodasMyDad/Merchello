namespace Merchello.Core.Protocols;

/// <summary>
/// Standard UCP v2026-08-25 message codes for checkout, cart, order, catalog, discounts, and AP2 mandates.
/// </summary>
public static class ProtocolMessageCodes
{
    public const string Missing = "missing";
    public const string Invalid = "invalid";
    public const string OutOfStock = "out_of_stock";
    public const string ItemUnavailable = "item_unavailable";
    public const string AddressUndeliverable = "address_undeliverable";
    public const string ShippingUnavailable = AddressUndeliverable;
    public const string PaymentFailed = "payment_failed";
    public const string PaymentDeclined = PaymentFailed;
    public const string NotFound = "not_found";

    // Merchello's own codes. The buyer meets the first five, and the last one, on the shop's checkout page (continue_url).
    public const string AccountRequired = "account_required";
    public const string TermsRequired = "terms_required";
    public const string RecurringBillingConsentRequired = "recurring_billing_consent_required";
    public const string PaymentMethodUnavailable = "payment_method_unavailable";
    public const string BuyerIsPaying = "buyer_is_paying";
    public const string TotalChanged = "total_changed";
    public const string CheckoutChanged = "checkout_changed";
    public const string PaymentProcessing = "payment_processing";
    public const string PaymentIncomplete = "payment_incomplete";
    public const string PaymentRequiresBuyer = "payment_requires_buyer";

    public const string EligibilityInvalid = "eligibility_invalid";
    public const string QuantityLimitExceeded = "quantity_limit_exceeded";
    public const string ConsentInvalid = "consent_invalid";
    public const string DiscountCodeExpired = "discount_code_expired";
    public const string DiscountCodeInvalid = "discount_code_invalid";
    public const string DiscountCodeAlreadyApplied = "discount_code_already_applied";
    public const string DiscountCodeCombinationDisallowed = "discount_code_combination_disallowed";
    public const string DiscountCodeUserNotLoggedIn = "discount_code_user_not_logged_in";
    public const string DiscountCodeUserIneligible = "discount_code_user_ineligible";
    public const string MandateRequired = "mandate_required";
    public const string AgentMissingKey = "agent_missing_key";
    public const string MandateInvalidSignature = "mandate_invalid_signature";
    public const string MandateExpired = "mandate_expired";
    public const string MandateScopeMismatch = "mandate_scope_mismatch";
    public const string MerchantAuthorizationInvalid = "merchant_authorization_invalid";
    public const string MerchantAuthorizationMissing = "merchant_authorization_missing";
}
