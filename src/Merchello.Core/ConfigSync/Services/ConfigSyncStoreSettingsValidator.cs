using System.Text.RegularExpressions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;

namespace Merchello.Core.ConfigSync.Services;

/// <summary>Checks the store settings that an import changes with the same rules as the Backoffice form.</summary>
internal static partial class ConfigSyncStoreSettingsValidator
{
    [GeneratedRegex(@"^#([0-9a-fA-F]{3}|[0-9a-fA-F]{6})$", RegexOptions.Compiled)]
    private static partial Regex HexColorRegex();

    [GeneratedRegex(@"^[a-zA-Z0-9\s,'-]+$", RegexOptions.Compiled)]
    private static partial Regex SafeFontFamilyRegex();

    public static void Validate(
        StoreConfigSettingsSnapshotDto dto,
        HashSet<string> allowedStoreHosts,
        ConfigSyncFieldErrors errors)
    {
        if (!string.IsNullOrWhiteSpace(dto.StoreCurrencyCode))
        {
            var code = dto.StoreCurrencyCode.Trim();
            if (code.Length != 3 || !code.All(char.IsAsciiLetter))
            {
                errors.Add("Store currency code must be a valid 3-letter ISO 4217 code.", "storeCurrencyCode");
            }
        }

        if (!string.IsNullOrWhiteSpace(dto.DefaultShippingCountry))
        {
            var country = dto.DefaultShippingCountry.Trim();
            if (country.Length != 2 || !country.All(char.IsAsciiLetter))
            {
                errors.Add("Default shipping country must be a valid 2-letter ISO country code.", "defaultShippingCountry");
            }
        }

        if (!string.IsNullOrWhiteSpace(dto.InvoiceNumberPrefix) && dto.InvoiceNumberPrefix.Trim().Length > 20)
        {
            errors.Add("Invoice number prefix must be 20 characters or fewer.", "invoiceNumberPrefix");
        }

        if (!string.IsNullOrWhiteSpace(dto.InvoiceNumberTemplate) && dto.InvoiceNumberTemplate.Trim().Length > 100)
        {
            errors.Add("Invoice number template must be 100 characters or fewer.", "invoiceNumberTemplate");
        }

        CheckChoice<OrderRoundingMode>(dto.OrderRoundingMode, "order rounding mode", "orderRoundingMode");
        CheckChoice<DiscountSelectionMode>(dto.DiscountSelectionMode, "discount selection mode", "discountSelectionMode");
        CheckChoice<TaxCalculationSource>(dto.TaxCalculationSource, "tax calculation source", "taxCalculationSource");
        CheckChoice<MeasurementSystem>(dto.MeasurementSystem, "measurement system", "measurementSystem");
        CheckChoice<StoreMode>(dto.StoreMode, "store mode", "storeMode");

        if (dto.PriceFreezeDurationMinutes is < 1 or > 43200)
        {
            errors.Add("Price freeze duration must be between 1 and 43,200 minutes.", "priceFreezeDurationMinutes");
        }

        if (!string.IsNullOrWhiteSpace(dto.HomeTaxCountryCode))
        {
            var homeCountry = dto.HomeTaxCountryCode.Trim();
            if (homeCountry.Length != 2 || !homeCountry.All(char.IsAsciiLetter))
            {
                errors.Add("Home tax country code must be a valid 2-letter ISO country code.", "homeTaxCountryCode");
            }
        }

        if (dto.Checkout != null)
        {
            var checkout = dto.Checkout;
            foreach (var (label, field, color) in new[]
            {
                ("Checkout header background color", "headerBackgroundColor", checkout.HeaderBackgroundColor),
                ("Checkout primary color", "primaryColor", checkout.PrimaryColor),
                ("Checkout accent color", "accentColor", checkout.AccentColor),
                ("Checkout background color", "backgroundColor", checkout.BackgroundColor),
                ("Checkout text color", "textColor", checkout.TextColor),
                ("Checkout error color", "errorColor", checkout.ErrorColor)
            })
            {
                if (!string.IsNullOrWhiteSpace(color) && !HexColorRegex().IsMatch(color.Trim()))
                {
                    errors.Add($"{label} must be a valid hex color (e.g., #1f2937).", $"checkout.{field}");
                }
            }

            if (checkout.LogoMaxWidth is < 1 or > 1000)
            {
                errors.Add("Checkout logo max width must be between 1 and 1,000 pixels.", "checkout.logoMaxWidth");
            }

            foreach (var (label, field, font) in new[]
            {
                ("Checkout heading font family", "headingFontFamily", checkout.HeadingFontFamily),
                ("Checkout body font family", "bodyFontFamily", checkout.BodyFontFamily)
            })
            {
                if (!string.IsNullOrWhiteSpace(font))
                {
                    var trimmedFont = font.Trim();
                    if (trimmedFont.Length > 200 || !SafeFontFamilyRegex().IsMatch(trimmedFont))
                    {
                        errors.Add($"{label} contains invalid characters or exceeds 200 characters.", $"checkout.{field}");
                    }
                }
            }

            if (!Enum.IsDefined(checkout.LogoPosition))
            {
                errors.Add("Invalid checkout logo position.", "checkout.logoPosition");
            }

            if (!Enum.IsDefined(checkout.ExpressCheckoutLayout))
            {
                errors.Add("Invalid express checkout layout.", "checkout.expressCheckoutLayout");
            }

            if (!Enum.IsDefined(checkout.GuestCheckoutPolicy))
            {
                errors.Add("Invalid guest checkout policy.", "checkout.guestCheckoutPolicy");
            }

            if (!Enum.IsDefined(checkout.CompanyFieldMode))
            {
                errors.Add("Invalid checkout company field mode.", "checkout.companyFieldMode");
            }

            if (!string.IsNullOrWhiteSpace(checkout.ConfirmationRedirectUrl) &&
                !MerchelloStoreSettingsService.IsAllowedCheckoutUrl(
                    checkout.ConfirmationRedirectUrl.Trim(),
                    allowedStoreHosts,
                    requireHttpsForAbsolute: false))
            {
                errors.Add(
                    "Confirmation redirect URL must be a same-origin relative path starting with '/' or a URL on a configured store domain.",
                    "checkout.confirmationRedirectUrl");
            }

            if (!string.IsNullOrWhiteSpace(checkout.CustomScriptUrl) &&
                !MerchelloStoreSettingsService.IsAllowedCheckoutUrl(
                    checkout.CustomScriptUrl.Trim(),
                    allowedStoreHosts,
                    requireHttpsForAbsolute: true))
            {
                errors.Add(
                    "Custom script URL must be a same-origin relative path starting with '/' or an HTTPS URL on a configured store domain.",
                    "checkout.customScriptUrl");
            }
        }

        if (dto.Policies != null)
        {
            foreach (var (label, field, url) in new[]
            {
                ("Terms URL", "termsUrl", dto.Policies.TermsUrl),
                ("Privacy URL", "privacyUrl", dto.Policies.PrivacyUrl),
                ("Refund Policy URL", "refundPolicyUrl", dto.Policies.RefundPolicyUrl),
                ("Shipping Policy URL", "shippingPolicyUrl", dto.Policies.ShippingPolicyUrl)
            })
            {
                if (!string.IsNullOrWhiteSpace(url) &&
                    !IsSafeHttpOrRelativeUrl(url.Trim(), requireHttpsForAbsolute: false))
                {
                    errors.Add($"{label} must be a valid relative path starting with '/' or an HTTP/HTTPS URL.", $"policies.{field}");
                }
            }

            if (!string.IsNullOrWhiteSpace(dto.Policies.TaxRegistrationNumber) &&
                dto.Policies.TaxRegistrationNumber.Trim().Length > 100)
            {
                errors.Add("VAT / Tax registration number must be 100 characters or fewer.", "policies.taxRegistrationNumber");
            }

            if (!string.IsNullOrEmpty(dto.Policies.DocumentFooterNotes) &&
                dto.Policies.DocumentFooterNotes.Length > 1000)
            {
                errors.Add("PDF document footer notes must be 1,000 characters or fewer.", "policies.documentFooterNotes");
            }
        }

        if (dto.AbandonedCheckout != null)
        {
            if (dto.AbandonedCheckout.AbandonmentThresholdHours is < 0.5 or > 720)
            {
                errors.Add("Abandoned checkout threshold must be between 0.5 and 720 hours.", "abandonedCheckout.abandonmentThresholdHours");
            }

            if (dto.AbandonedCheckout.RecoveryExpiryDays is < 1 or > 365)
            {
                errors.Add("Abandoned checkout recovery expiry must be between 1 and 365 days.", "abandonedCheckout.recoveryExpiryDays");
            }

            if (dto.AbandonedCheckout.CheckIntervalMinutes is < 5 or > 1440)
            {
                errors.Add("Abandoned checkout check interval must be between 5 and 1,440 minutes.", "abandonedCheckout.checkIntervalMinutes");
            }

            var wrongDelays = new[]
            {
                (Field: "abandonedCheckout.firstEmailDelayHours", Hours: dto.AbandonedCheckout.FirstEmailDelayHours),
                (Field: "abandonedCheckout.reminderEmailDelayHours", Hours: dto.AbandonedCheckout.ReminderEmailDelayHours),
                (Field: "abandonedCheckout.finalEmailDelayHours", Hours: dto.AbandonedCheckout.FinalEmailDelayHours)
            }.Where(x => x.Hours is < 0 or > 720).Select(x => x.Field).ToArray();
            if (wrongDelays.Length > 0)
            {
                errors.Add("Abandoned checkout email delays must be between 0 and 720 hours.", wrongDelays);
            }

            if (dto.AbandonedCheckout.MaxRecoveryEmails is < 0 or > 3)
            {
                errors.Add("Abandoned checkout max recovery emails must be between 0 and 3.", "abandonedCheckout.maxRecoveryEmails");
            }

            if (dto.AbandonedCheckout.FinishedRetentionDays is < 0 or > 3650)
            {
                errors.Add("Abandoned checkout finished record retention must be between 0 and 3,650 days (0 = keep forever).", "abandonedCheckout.finishedRetentionDays");
            }
        }

        if (dto.InvoiceReminders != null)
        {
            if (dto.InvoiceReminders.ReminderDaysBeforeDue is < 0 or > 365)
            {
                errors.Add("Invoice reminder days before due must be between 0 and 365.", "invoiceReminders.reminderDaysBeforeDue");
            }

            if (dto.InvoiceReminders.OverdueReminderIntervalDays is < 1 or > 365)
            {
                errors.Add("Overdue invoice reminder interval must be between 1 and 365 days.", "invoiceReminders.overdueReminderIntervalDays");
            }

            if (dto.InvoiceReminders.MaxOverdueReminders is < 0 or > 50)
            {
                errors.Add("Max overdue invoice reminders must be between 0 and 50.", "invoiceReminders.maxOverdueReminders");
            }

            if (dto.InvoiceReminders.CheckIntervalHours is < 1 or > 720)
            {
                errors.Add("Invoice reminder check interval must be between 1 and 720 hours.", "invoiceReminders.checkIntervalHours");
            }
        }

        if (dto.BackInStock != null)
        {
            if (dto.BackInStock.MinimumAvailableStock is < 1 or > 10000)
            {
                errors.Add("Back-in-stock minimum available stock must be between 1 and 10,000.", "backInStock.minimumAvailableStock");
            }

            if (dto.BackInStock.NotificationBatchSize is < 1 or > 1000)
            {
                errors.Add("Back-in-stock notification batch size must be between 1 and 1,000.", "backInStock.notificationBatchSize");
            }

            if (dto.BackInStock.MaxNotificationsPerRun is < 1 or > 5000)
            {
                errors.Add("Back-in-stock max notifications per run must be between 1 and 5,000.", "backInStock.maxNotificationsPerRun");
            }

            if (dto.BackInStock.ExpireAfterDays is < 0 or > 3650)
            {
                errors.Add("Back-in-stock expiry days must be between 0 and 3,650.", "backInStock.expireAfterDays");
            }

            if (dto.BackInStock.FinishedRetentionDays is < 0 or > 3650)
            {
                errors.Add("Back-in-stock finished record retention must be between 0 and 3,650 days (0 = keep forever).", "backInStock.finishedRetentionDays");
            }
        }

        if (dto.Returns != null)
        {
            if (dto.Returns.ReturnWindowDays is < 0 or > 3650)
            {
                errors.Add("Return window must be between 0 and 3,650 days (0 = unlimited).", "returns.returnWindowDays");
            }

            if (dto.Returns.DefaultRestockingFeePercentage is < 0m or > 100m)
            {
                errors.Add("Default restocking fee percentage must be between 0 and 100.", "returns.defaultRestockingFeePercentage");
            }

            if (dto.Returns.EnableCustomerSelfServiceReturns &&
                !dto.Returns.AllowRefundResolution &&
                !dto.Returns.AllowStoreCreditResolution &&
                !dto.Returns.AllowExchangeResolution)
            {
                errors.Add(
                    "Enable at least one return resolution type (Refund, Store Credit, or Exchange) when customer self-service returns are enabled.",
                    "returns.enableCustomerSelfServiceReturns",
                    "returns.allowRefundResolution",
                    "returns.allowStoreCreditResolution",
                    "returns.allowExchangeResolution");
            }

            if (!string.IsNullOrEmpty(dto.Returns.ReturnAddressOverride) && dto.Returns.ReturnAddressOverride.Trim().Length > 2000)
            {
                errors.Add("Return address override cannot exceed 2,000 characters.", "returns.returnAddressOverride");
            }
        }

        if (dto.EmailBranding != null)
        {
            var branding = dto.EmailBranding;
            if (!string.IsNullOrWhiteSpace(branding.HeaderBackgroundColor) &&
                !HexColorRegex().IsMatch(branding.HeaderBackgroundColor.Trim()))
            {
                errors.Add("Email header background color must be a valid hex color (e.g., #1f2937).", "emailBranding.headerBackgroundColor");
            }

            if (branding.LogoMaxWidth != 0 && branding.LogoMaxWidth is < 40 or > 400)
            {
                errors.Add("Email logo max width must be between 40 and 400 pixels.", "emailBranding.logoMaxWidth");
            }

            if (!string.IsNullOrWhiteSpace(branding.DefaultFooterText) && branding.DefaultFooterText.Trim().Length > 1000)
            {
                errors.Add("Email default footer text must be 1,000 characters or fewer.", "emailBranding.defaultFooterText");
            }

            if (branding.SocialLinks is { Count: > 10 })
            {
                errors.Add("Email social links cannot exceed 10 entries.", "emailBranding.socialLinks");
            }
            else if (branding.SocialLinks != null)
            {
                foreach (var link in branding.SocialLinks.Where(x => x != null))
                {
                    if (!string.IsNullOrWhiteSpace(link.Label) && link.Label.Trim().Length > 60)
                    {
                        errors.Add("Email social link label must be 60 characters or fewer.", "emailBranding.socialLinks");
                    }

                    if (!string.IsNullOrWhiteSpace(link.Url))
                    {
                        var trimmedUrl = link.Url.Trim();
                        if (trimmedUrl.Length > 500 ||
                            trimmedUrl.Contains('\r') ||
                            trimmedUrl.Contains('\n') ||
                            !Uri.TryCreate(trimmedUrl, UriKind.Absolute, out var uri) ||
                            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                        {
                            errors.Add(
                                $"Invalid email social link URL '{trimmedUrl}'. Only http:// and https:// URLs up to 500 characters are permitted.",
                                "emailBranding.socialLinks");
                        }
                    }
                }
            }

            if (branding.Theme != null)
            {
                foreach (var (colorName, field, colorVal) in new[]
                {
                    ("PrimaryColor", "primaryColor", branding.Theme.PrimaryColor),
                    ("TextColor", "textColor", branding.Theme.TextColor),
                    ("BackgroundColor", "backgroundColor", branding.Theme.BackgroundColor),
                    ("SecondaryTextColor", "secondaryTextColor", branding.Theme.SecondaryTextColor),
                    ("ContentBackgroundColor", "contentBackgroundColor", branding.Theme.ContentBackgroundColor)
                })
                {
                    if (!string.IsNullOrWhiteSpace(colorVal) && !HexColorRegex().IsMatch(colorVal.Trim()))
                    {
                        errors.Add($"Email theme {colorName} must be a valid hex color.", $"emailBranding.theme.{field}");
                    }
                }

                if (!string.IsNullOrWhiteSpace(branding.Theme.FontFamily))
                {
                    var font = branding.Theme.FontFamily.Trim();
                    if (font.Length > 200 || !SafeFontFamilyRegex().IsMatch(font))
                    {
                        errors.Add("Email theme font family contains invalid characters or exceeds 200 characters.", "emailBranding.theme.fontFamily");
                    }
                }
            }
        }

        void CheckChoice<T>(string? value, string label, string field) where T : struct, Enum
        {
            if (!string.IsNullOrWhiteSpace(value) && ConfigSyncMapper.ParseChoice<T>(value) == null)
            {
                errors.Add($"Invalid {label} '{value}'.", field);
            }
        }
    }

    private static bool IsSafeHttpOrRelativeUrl(string value, bool requireHttpsForAbsolute)
    {
        if (value.Length > 500 || value.Contains('\r') || value.Contains('\n'))
        {
            return false;
        }

        if (value.StartsWith('/'))
        {
            if (value.StartsWith("//", StringComparison.Ordinal) ||
                value.StartsWith("/\\", StringComparison.Ordinal))
            {
                return false;
            }

            return Uri.TryCreate(value, UriKind.Relative, out _);
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        if (requireHttpsForAbsolute)
        {
            return uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        }

        return uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
               uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
    }
}
