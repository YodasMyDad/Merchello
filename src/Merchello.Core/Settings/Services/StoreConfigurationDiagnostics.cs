using Microsoft.Extensions.Configuration;

namespace Merchello.Core.Settings.Services;

/// <summary>
/// Inspects <see cref="IConfiguration"/> for merchant-facing store settings that are now
/// managed in Umbraco Backoffice (Merchello &gt; Settings) so operators receive clear
/// diagnostics rather than silent configuration drift.
/// </summary>
internal static class StoreConfigurationDiagnostics
{
    private static readonly string[] MerchantScalarKeys =
    [
        "Merchello:StoreCurrencyCode",
        "Merchello:DefaultShippingCountry",
        "Merchello:DisplayPricesIncTax",
        "Merchello:ShowStockLevels",
        "Merchello:LowStockThreshold",
        "Merchello:InvoiceNumberPrefix",
        "Merchello:Checkout:HeaderBackgroundImageUrl",
        "Merchello:Checkout:HeaderBackgroundColor",
        "Merchello:Checkout:LogoPosition",
        "Merchello:Checkout:LogoMaxWidth",
        "Merchello:Checkout:ExpressCheckoutLayout",
        "Merchello:Checkout:PrimaryColor",
        "Merchello:Checkout:AccentColor",
        "Merchello:Checkout:BackgroundColor",
        "Merchello:Checkout:TextColor",
        "Merchello:Checkout:ErrorColor",
        "Merchello:Checkout:HeadingFontFamily",
        "Merchello:Checkout:BodyFontFamily",
        "Merchello:Checkout:BillingPhoneRequired",
        "Merchello:Checkout:RequirePhone",
        "Merchello:Checkout:ConfirmationRedirectUrl",
        "Merchello:Checkout:CustomScriptUrl",
        "Merchello:AbandonedCheckout:Enabled",
        "Merchello:AbandonedCheckout:RequireMarketingConsent",
        "Merchello:AbandonedCheckout:AbandonmentThresholdHours",
        "Merchello:AbandonedCheckout:RecoveryExpiryDays",
        "Merchello:AbandonedCheckout:CheckIntervalMinutes",
        "Merchello:AbandonedCheckout:FirstEmailDelayHours",
        "Merchello:AbandonedCheckout:ReminderEmailDelayHours",
        "Merchello:AbandonedCheckout:FinalEmailDelayHours",
        "Merchello:AbandonedCheckout:MaxRecoveryEmails",
        "Merchello:AbandonedCheckout:FinishedRetentionDays",
        "Merchello:Email:DefaultFromAddress",
        "Merchello:Email:DefaultFromName",
        "Merchello:Email:DefaultReplyToAddress"
    ];

    private static readonly string[] MerchantSectionPrefixes =
    [
        "Merchello:Store",
        "Merchello:Checkout:OrderTerms",
        "Merchello:Checkout:AbandonedCart",
        "Merchello:Invoices:Reminders",
        "Merchello:Email:Theme"
    ];

    public static IReadOnlyList<string> FindConfiguredMerchantSettingKeys(IConfiguration? configuration)
    {
        if (configuration == null)
        {
            return [];
        }

        var found = new List<string>();

        foreach (var key in MerchantScalarKeys)
        {
            var value = configuration[key];
            if (!string.IsNullOrWhiteSpace(value))
            {
                found.Add(key);
            }
        }

        foreach (var sectionPath in MerchantSectionPrefixes)
        {
            CollectConfiguredLeafKeys(configuration.GetSection(sectionPath), found);
        }

        return found
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void CollectConfiguredLeafKeys(IConfigurationSection section, List<string> target)
    {
        var children = section.GetChildren().ToList();
        if (children.Count == 0)
        {
            if (!string.IsNullOrWhiteSpace(section.Value))
            {
                target.Add(section.Path);
            }

            return;
        }

        foreach (var child in children)
        {
            CollectConfiguredLeafKeys(child, target);
        }
    }
}
