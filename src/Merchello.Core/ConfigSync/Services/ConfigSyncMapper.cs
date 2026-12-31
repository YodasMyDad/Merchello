using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Email.Models;
using Merchello.Core.Markets.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Returns.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Providers;

namespace Merchello.Core.ConfigSync.Services;

/// <summary>
/// Turns entities into config file sections. The export writes what this returns, and an import compares what this returns
/// before and after it applied the file. So a setting that is added here is exported, compared and reported at once.
/// All lists are sorted in memory: a database sorts text by its collation, which differs per server.
/// </summary>
internal static class ConfigSyncMapper
{
    public const string TaxModeInherit = "Inherit";
    public const string TaxModeIncluded = "Included";
    public const string TaxModeExcluded = "Excluded";

    public static StoreConfigSettingsSnapshotDto ToDto(MerchelloStore? store) => new()
    {
        StoreKey = store?.StoreKey ?? "default",
        DisplayName = store?.DisplayName,
        StoreCurrencyCode = store == null ? "USD" : NullIfBlank(store.StoreCurrencyCode),
        DefaultShippingCountry = store == null ? "US" : NullIfBlank(store.DefaultShippingCountry),
        DisplayPricesIncTax = store?.DisplayPricesIncTax ?? false,
        PricesIncludeTax = store?.PricesIncludeTax ?? false,
        ShippingPricesIncludeTax = store?.ShippingPricesIncludeTax ?? false,
        FreezeBasketPrices = store?.FreezeBasketPrices ?? false,
        PriceFreezeDurationMinutes = store?.PriceFreezeDurationMinutes ?? 1440,
        EnableCrossBorderDynamicVat = store?.EnableCrossBorderDynamicVat ?? false,
        // Empty means "none"; a file from Merchello 2.14.2 or older says null, which leaves the target alone.
        HomeTaxCountryCode = store == null ? null : store.HomeTaxCountryCode ?? string.Empty,
        ShowStockLevels = store?.ShowStockLevels ?? false,
        LowStockThreshold = store?.LowStockThreshold ?? 5,
        InvoiceNumberPrefix = store?.InvoiceNumberPrefix ?? "INV-",
        InvoiceNumberTemplate = store?.InvoiceNumberTemplate,
        OrderRoundingMode = (store?.OrderRoundingMode ?? OrderRoundingMode.Default).ToString(),
        DiscountSelectionMode = (store?.DiscountSelectionMode ?? DiscountSelectionMode.Priority).ToString(),
        TaxCalculationSource = (store?.TaxCalculationSource ?? TaxCalculationSource.Destination).ToString(),
        MeasurementSystem = (store?.MeasurementSystem ?? MeasurementSystem.Metric).ToString(),
        StoreMode = (store?.StoreMode ?? StoreMode.Simple).ToString(),
        HeadlessCatalogRequireApiKey = store?.HeadlessCatalogRequireApiKey ?? false,
        Checkout = NormalizeCheckoutSettings(store?.Checkout),
        Policies = NormalizePoliciesSettings(store?.Policies),
        AbandonedCheckout = NormalizeAbandonedCheckoutSettings(store?.AbandonedCheckout),
        InvoiceReminders = NormalizeInvoiceRemindersSettings(store?.InvoiceReminders),
        Reviews = NormalizeReviewsSettings(store?.Reviews),
        Returns = NormalizeReturnsSettings(store?.Returns),
        BackInStock = NormalizeBackInStockSettings(store?.BackInStock),
        EmailBranding = ToBrandingDto(store?.Email)
    };

    public static ConfigSyncTaxGroupDto ToDto(TaxGroup group) => new()
    {
        Id = group.Id,
        Name = group.Name ?? string.Empty,
        TaxPercentage = group.TaxPercentage,
        Rates = group.Rates
            .OrderBy(r => r.CountryCode, StringComparer.Ordinal)
            .ThenBy(r => r.RegionCode, StringComparer.Ordinal)
            .Select(r => new ConfigSyncTaxGroupRateDto
            {
                Id = r.Id,
                CountryCode = r.CountryCode,
                RegionCode = r.RegionCode,
                TaxPercentage = r.TaxPercentage
            })
            .ToList()
    };

    public static ConfigSyncMarketDto ToDto(Market m) => new()
    {
        Id = m.Id,
        Alias = m.Alias,
        Name = m.Name,
        CountryCodes = m.Countries.Select(c => c.CountryCode).Order(StringComparer.Ordinal).ToList(),
        CurrencyCode = m.CurrencyCode,
        DefaultCulture = m.DefaultCulture,
        PriceAdjustmentPercent = m.PercentageAdjustment,
        RoundingRule = m.RoundingRule.ToString(),
        PricesIncludeTax = m.PricesIncludeTax,
        ShippingTaxMode = m.ShippingPricesIncludeTax switch
        {
            null => TaxModeInherit,
            true => TaxModeIncluded,
            false => TaxModeExcluded
        },
        IsDefault = m.IsDefault,
        IsActive = m.IsActive,
        SortOrder = m.SortOrder
    };

    public static ConfigSyncCustomOrderStatusDto ToDto(CustomOrderStatus c) => new()
    {
        Id = c.Id,
        Alias = c.Alias,
        Name = c.Name,
        ColorHex = c.ColorHex,
        MappedOrderStatus = c.MappedOrderStatus.ToString(),
        SortOrder = c.SortOrder,
        IsActive = c.IsActive,
        TriggerEmailTopic = c.TriggerEmailTopic,
        TriggerWebhookTopic = c.TriggerWebhookTopic
    };

    public static ConfigSyncReturnReasonDto ToDto(ReturnReason r) => new()
    {
        Id = r.Id,
        Name = r.Name,
        Description = r.Description,
        RequiresCustomerComment = r.RequiresCustomerComment,
        IsActive = r.IsActive,
        SortOrder = r.SortOrder
    };

    public static ConfigSyncDocumentTemplateDto ToDto(DocumentTemplate d) => new()
    {
        Id = d.Id,
        Alias = d.Alias,
        Name = d.Name,
        Description = d.Description,
        TemplateType = d.TemplateType.ToString(),
        EntityType = d.EntityType.ToString(),
        OutputFormat = d.OutputFormat.ToString(),
        ViewPath = d.ViewPath,
        TemplateContent = d.TemplateContent,
        PdfSettings = d.PdfSettings,
        IsDefault = d.IsDefault,
        IsEnabled = d.IsEnabled,
        SortOrder = d.SortOrder
    };

    public static ConfigSyncEmailTemplateDto ToDto(EmailConfiguration e) => new()
    {
        Id = e.Id,
        Name = e.Name,
        Topic = e.Topic,
        Enabled = e.Enabled,
        TemplatePath = e.TemplatePath,
        ToExpression = e.ToExpression,
        CcExpression = e.CcExpression,
        BccExpression = e.BccExpression,
        FromExpression = e.FromExpression,
        ReplyToExpression = e.ReplyToExpression,
        SubjectExpression = e.SubjectExpression,
        Description = e.Description,
        UseCustomCopy = e.UseCustomCopy,
        HeadingExpression = e.HeadingExpression,
        BodyContent = e.BodyContent,
        CtaLabelExpression = e.CtaLabelExpression,
        CtaUrlExpression = e.CtaUrlExpression,
        FooterCopyExpression = e.FooterCopyExpression,
        IncludeOrderSummary = e.IncludeOrderSummary,
        AttachmentAliases = [.. e.AttachmentAliases ?? []]
    };

    public static ConfigSyncProviderMetadataDto ToDto(ProviderConfiguration p) => new()
    {
        ProviderType = p.GetType().Name,
        ProviderKey = p.ProviderKey,
        DisplayName = p.DisplayName ?? p.ProviderKey,
        IsEnabled = p.IsEnabled,
        IsTestMode = p is PaymentProviderSetting pps && pps.IsTestMode,
        SortOrder = p.SortOrder
    };

    public static IEnumerable<TaxGroup> Sort(IEnumerable<TaxGroup> groups) =>
        groups.OrderBy(x => x.Name, StringComparer.Ordinal).ThenBy(x => x.Id);

    public static IEnumerable<Market> Sort(IEnumerable<Market> markets) =>
        markets.OrderBy(x => x.SortOrder).ThenBy(x => x.Alias, StringComparer.Ordinal).ThenBy(x => x.Id);

    public static IEnumerable<CustomOrderStatus> Sort(IEnumerable<CustomOrderStatus> statuses) =>
        statuses.OrderBy(x => x.SortOrder).ThenBy(x => x.Alias, StringComparer.Ordinal).ThenBy(x => x.Id);

    public static IEnumerable<ReturnReason> Sort(IEnumerable<ReturnReason> reasons) =>
        reasons.OrderBy(x => x.SortOrder).ThenBy(x => x.Name, StringComparer.Ordinal).ThenBy(x => x.Id);

    public static IEnumerable<DocumentTemplate> Sort(IEnumerable<DocumentTemplate> templates) =>
        templates.OrderBy(x => x.SortOrder).ThenBy(x => x.Alias, StringComparer.Ordinal).ThenBy(x => x.Id);

    public static IEnumerable<EmailConfiguration> Sort(IEnumerable<EmailConfiguration> emails) =>
        emails.OrderBy(x => x.Topic, StringComparer.Ordinal).ThenBy(x => x.Name, StringComparer.Ordinal).ThenBy(x => x.Id);

    public static IEnumerable<ProviderConfiguration> Sort(IEnumerable<ProviderConfiguration> providers) =>
        providers.OrderBy(x => x.SortOrder)
            .ThenBy(x => x.ProviderKey, StringComparer.Ordinal)
            .ThenBy(x => x.GetType().Name, StringComparer.Ordinal)
            .ThenBy(x => x.Id);

    /// <summary>Applies the section to the store. The sender address and name belong to the site, so they stay.</summary>
    public static MerchelloStoreEmailSettings ToSettings(StoreConfigEmailBrandingSnapshotDto branding, MerchelloStoreEmailSettings? existing)
    {
        var normalized = NormalizeEmailBrandingSnapshot(branding);
        return new MerchelloStoreEmailSettings
        {
            DefaultFromAddress = existing?.DefaultFromAddress,
            DefaultFromName = existing?.DefaultFromName,
            DefaultReplyToAddress = existing?.DefaultReplyToAddress,
            HeaderLogoMediaKey = normalized.HeaderLogoMediaKey,
            HeaderBackgroundColor = normalized.HeaderBackgroundColor,
            LogoMaxWidth = normalized.LogoMaxWidth,
            DefaultFooterText = normalized.DefaultFooterText,
            SocialLinks = normalized.SocialLinks,
            Theme = normalized.Theme
        };
    }

    private static StoreConfigEmailBrandingSnapshotDto ToBrandingDto(MerchelloStoreEmailSettings? email)
    {
        var source = email ?? new MerchelloStoreEmailSettings();
        return NormalizeEmailBrandingSnapshot(new StoreConfigEmailBrandingSnapshotDto
        {
            HeaderLogoMediaKey = source.HeaderLogoMediaKey,
            HeaderBackgroundColor = source.HeaderBackgroundColor,
            LogoMaxWidth = source.LogoMaxWidth,
            DefaultFooterText = source.DefaultFooterText,
            SocialLinks = source.SocialLinks ?? [],
            Theme = source.Theme ?? new MerchelloStoreEmailThemeSettings()
        });
    }

    private static StoreConfigEmailBrandingSnapshotDto NormalizeEmailBrandingSnapshot(StoreConfigEmailBrandingSnapshotDto branding)
    {
        var theme = branding.Theme ?? new MerchelloStoreEmailThemeSettings();
        return new StoreConfigEmailBrandingSnapshotDto
        {
            HeaderLogoMediaKey = branding.HeaderLogoMediaKey is { } key && key != Guid.Empty ? key : null,
            HeaderBackgroundColor = string.IsNullOrWhiteSpace(branding.HeaderBackgroundColor) ? null : branding.HeaderBackgroundColor.Trim(),
            LogoMaxWidth = branding.LogoMaxWidth > 0 ? Math.Clamp(branding.LogoMaxWidth, 40, 400) : 150,
            DefaultFooterText = string.IsNullOrWhiteSpace(branding.DefaultFooterText) ? null : branding.DefaultFooterText.Trim(),
            SocialLinks = (branding.SocialLinks ?? [])
                .Where(s => !string.IsNullOrWhiteSpace(s?.Url))
                .Take(10)
                .Select(s => new EmailSocialLink
                {
                    Platform = s.Platform?.Trim() ?? string.Empty,
                    Label = string.IsNullOrWhiteSpace(s.Label) ? null : s.Label.Trim(),
                    Url = s.Url.Trim()
                })
                .ToList(),
            Theme = new MerchelloStoreEmailThemeSettings
            {
                PrimaryColor = string.IsNullOrWhiteSpace(theme.PrimaryColor) ? "#000000" : theme.PrimaryColor.Trim(),
                TextColor = string.IsNullOrWhiteSpace(theme.TextColor) ? "#333333" : theme.TextColor.Trim(),
                BackgroundColor = string.IsNullOrWhiteSpace(theme.BackgroundColor) ? "#f4f4f4" : theme.BackgroundColor.Trim(),
                FontFamily = string.IsNullOrWhiteSpace(theme.FontFamily) ? "Arial, Helvetica, sans-serif" : theme.FontFamily.Trim(),
                SecondaryTextColor = string.IsNullOrWhiteSpace(theme.SecondaryTextColor) ? "#666666" : theme.SecondaryTextColor.Trim(),
                ContentBackgroundColor = string.IsNullOrWhiteSpace(theme.ContentBackgroundColor) ? "#ffffff" : theme.ContentBackgroundColor.Trim()
            }
        };
    }

    public static MerchelloStoreCheckoutSettings NormalizeCheckoutSettings(MerchelloStoreCheckoutSettings? source)
    {
        var checkout = source ?? new MerchelloStoreCheckoutSettings();
        var terms = checkout.OrderTerms ?? new OrderTermsSettings();
        return new MerchelloStoreCheckoutSettings
        {
            HeaderBackgroundImageMediaKey = checkout.HeaderBackgroundImageMediaKey is { } key && key != Guid.Empty ? key : null,
            HeaderBackgroundColor = string.IsNullOrWhiteSpace(checkout.HeaderBackgroundColor) ? null : checkout.HeaderBackgroundColor.Trim(),
            LogoPosition = Enum.IsDefined(checkout.LogoPosition) ? checkout.LogoPosition : LogoPosition.Left,
            LogoMaxWidth = Math.Clamp(checkout.LogoMaxWidth > 0 ? checkout.LogoMaxWidth : 200, 1, 1000),
            ExpressCheckoutLayout = Enum.IsDefined(checkout.ExpressCheckoutLayout) ? checkout.ExpressCheckoutLayout : ExpressCheckoutLayout.Auto,
            PrimaryColor = string.IsNullOrWhiteSpace(checkout.PrimaryColor) ? "#000000" : checkout.PrimaryColor.Trim(),
            AccentColor = string.IsNullOrWhiteSpace(checkout.AccentColor) ? "#0066FF" : checkout.AccentColor.Trim(),
            BackgroundColor = string.IsNullOrWhiteSpace(checkout.BackgroundColor) ? "#FFFFFF" : checkout.BackgroundColor.Trim(),
            TextColor = string.IsNullOrWhiteSpace(checkout.TextColor) ? "#333333" : checkout.TextColor.Trim(),
            ErrorColor = string.IsNullOrWhiteSpace(checkout.ErrorColor) ? "#DC2626" : checkout.ErrorColor.Trim(),
            HeadingFontFamily = string.IsNullOrWhiteSpace(checkout.HeadingFontFamily) ? "system-ui" : checkout.HeadingFontFamily.Trim(),
            BodyFontFamily = string.IsNullOrWhiteSpace(checkout.BodyFontFamily) ? "system-ui" : checkout.BodyFontFamily.Trim(),
            BillingPhoneRequired = checkout.BillingPhoneRequired,
            RequireMarketingDoubleOptIn = checkout.RequireMarketingDoubleOptIn,
            GuestCheckoutPolicy = Enum.IsDefined(checkout.GuestCheckoutPolicy) ? checkout.GuestCheckoutPolicy : GuestCheckoutPolicy.AllowGuest,
            CompanyFieldMode = Enum.IsDefined(checkout.CompanyFieldMode) ? checkout.CompanyFieldMode : CheckoutFieldRequirement.Optional,
            ShowAddressTwoField = checkout.ShowAddressTwoField,
            ShowMarketingOptIn = checkout.ShowMarketingOptIn,
            DefaultMarketingOptIn = checkout.DefaultMarketingOptIn,
            HideGiftCardInputWhenUnused = checkout.HideGiftCardInputWhenUnused,
            ShowOrderNotes = checkout.ShowOrderNotes,
            ShowDeliveryInstructions = checkout.ShowDeliveryInstructions,
            ShowGiftOptions = checkout.ShowGiftOptions,
            ConfirmationRedirectUrl = string.IsNullOrWhiteSpace(checkout.ConfirmationRedirectUrl) ? null : checkout.ConfirmationRedirectUrl.Trim(),
            CustomScriptUrl = string.IsNullOrWhiteSpace(checkout.CustomScriptUrl) ? null : checkout.CustomScriptUrl.Trim(),
            OrderTerms = new OrderTermsSettings
            {
                ShowCheckbox = terms.ShowCheckbox,
                CheckboxText = string.IsNullOrWhiteSpace(terms.CheckboxText)
                    ? "I agree to the {terms:Terms & Conditions} and {privacy:Privacy Policy}"
                    : terms.CheckboxText,
                CheckboxRequired = terms.CheckboxRequired
            }
        };
    }

    public static MerchelloStorePoliciesSettings NormalizePoliciesSettings(MerchelloStorePoliciesSettings? source)
    {
        var policies = source ?? new MerchelloStorePoliciesSettings();
        return new MerchelloStorePoliciesSettings
        {
            TermsContent = policies.TermsContent,
            PrivacyContent = policies.PrivacyContent,
            TermsUrl = string.IsNullOrWhiteSpace(policies.TermsUrl) ? null : policies.TermsUrl.Trim(),
            PrivacyUrl = string.IsNullOrWhiteSpace(policies.PrivacyUrl) ? null : policies.PrivacyUrl.Trim(),
            RefundPolicyContent = policies.RefundPolicyContent,
            ShippingPolicyContent = policies.ShippingPolicyContent,
            RefundPolicyUrl = string.IsNullOrWhiteSpace(policies.RefundPolicyUrl) ? null : policies.RefundPolicyUrl.Trim(),
            ShippingPolicyUrl = string.IsNullOrWhiteSpace(policies.ShippingPolicyUrl) ? null : policies.ShippingPolicyUrl.Trim(),
            TaxRegistrationNumber = string.IsNullOrWhiteSpace(policies.TaxRegistrationNumber) ? null : policies.TaxRegistrationNumber.Trim(),
            DocumentFooterNotes = string.IsNullOrWhiteSpace(policies.DocumentFooterNotes) ? null : policies.DocumentFooterNotes.Trim()
        };
    }

    public static MerchelloStoreAbandonedCheckoutSettings NormalizeAbandonedCheckoutSettings(MerchelloStoreAbandonedCheckoutSettings? source)
    {
        var abandoned = source ?? new MerchelloStoreAbandonedCheckoutSettings();
        return new MerchelloStoreAbandonedCheckoutSettings
        {
            Enabled = abandoned.Enabled,
            RequireMarketingConsent = abandoned.RequireMarketingConsent,
            AbandonmentThresholdHours = Math.Clamp(abandoned.AbandonmentThresholdHours, 0.5, 720.0),
            RecoveryExpiryDays = Math.Clamp(abandoned.RecoveryExpiryDays, 1, 365),
            CheckIntervalMinutes = Math.Clamp(abandoned.CheckIntervalMinutes, 5, 1440),
            FirstEmailDelayHours = Math.Clamp(abandoned.FirstEmailDelayHours, 0, 720),
            ReminderEmailDelayHours = Math.Clamp(abandoned.ReminderEmailDelayHours, 0, 720),
            FinalEmailDelayHours = Math.Clamp(abandoned.FinalEmailDelayHours, 0, 720),
            MaxRecoveryEmails = Math.Clamp(abandoned.MaxRecoveryEmails, 0, 3),
            FinishedRetentionDays = Math.Clamp(abandoned.FinishedRetentionDays, 0, 3650)
        };
    }

    public static MerchelloStoreInvoiceRemindersSettings NormalizeInvoiceRemindersSettings(MerchelloStoreInvoiceRemindersSettings? source)
    {
        var reminders = source ?? new MerchelloStoreInvoiceRemindersSettings();
        return new MerchelloStoreInvoiceRemindersSettings
        {
            ReminderDaysBeforeDue = Math.Clamp(reminders.ReminderDaysBeforeDue, 0, 365),
            OverdueReminderIntervalDays = Math.Clamp(reminders.OverdueReminderIntervalDays, 1, 365),
            MaxOverdueReminders = Math.Clamp(reminders.MaxOverdueReminders, 0, 50),
            CheckIntervalHours = Math.Clamp(reminders.CheckIntervalHours, 1, 720)
        };
    }

    public static MerchelloStoreReviewsSettings NormalizeReviewsSettings(MerchelloStoreReviewsSettings? source)
    {
        var reviews = source ?? new MerchelloStoreReviewsSettings();
        return new MerchelloStoreReviewsSettings
        {
            Enabled = reviews.Enabled,
            AutoApproveVerified = reviews.AutoApproveVerified,
            AutoApproveUnverified = reviews.AutoApproveUnverified,
            AllowGuestReviews = reviews.AllowGuestReviews,
            RequireVerifiedToReview = reviews.RequireVerifiedToReview,
            AllowPhotoUploads = reviews.AllowPhotoUploads,
            MaxPhotosPerReview = Math.Clamp(reviews.MaxPhotosPerReview, 0, 10),
            MaxPhotoSizeMb = Math.Clamp(reviews.MaxPhotoSizeMb, 1, 20),
            EnableReviewInvitations = reviews.EnableReviewInvitations,
            InvitationTrigger = reviews.InvitationTrigger,
            InvitationDelayDays = Math.Clamp(reviews.InvitationDelayDays, 0, 90),
            SendReminderEmail = reviews.SendReminderEmail,
            ReminderDelayDays = Math.Clamp(reviews.ReminderDelayDays, 1, 90),
            RequireMarketingConsent = reviews.RequireMarketingConsent,
            DefaultSort = reviews.DefaultSort
        };
    }

    public static MerchelloStoreReturnsSettings NormalizeReturnsSettings(MerchelloStoreReturnsSettings? source)
    {
        var returns = source ?? new MerchelloStoreReturnsSettings();
        return new MerchelloStoreReturnsSettings
        {
            EnableCustomerSelfServiceReturns = returns.EnableCustomerSelfServiceReturns,
            ReturnWindowDays = Math.Clamp(returns.ReturnWindowDays, 0, 3650),
            RequireShippedForSelfService = returns.RequireShippedForSelfService,
            DefaultRestockingFeePercentage = Math.Clamp(returns.DefaultRestockingFeePercentage, 0m, 100m),
            AllowRefundResolution = returns.AllowRefundResolution,
            AllowStoreCreditResolution = returns.AllowStoreCreditResolution,
            AllowExchangeResolution = returns.AllowExchangeResolution,
            AutoRestockResellableByDefault = returns.AutoRestockResellableByDefault,
            ReturnAddressOverride = NullIfBlank(returns.ReturnAddressOverride)
        };
    }

    public static MerchelloStoreBackInStockSettings NormalizeBackInStockSettings(MerchelloStoreBackInStockSettings? source)
    {
        var backInStock = source ?? new MerchelloStoreBackInStockSettings();
        return new MerchelloStoreBackInStockSettings
        {
            Enabled = backInStock.Enabled,
            MinimumAvailableStock = Math.Clamp(backInStock.MinimumAvailableStock, 1, 10000),
            NotificationBatchSize = Math.Clamp(backInStock.NotificationBatchSize, 1, 1000),
            MaxNotificationsPerRun = Math.Clamp(backInStock.MaxNotificationsPerRun, 1, 5000),
            ExpireAfterDays = Math.Clamp(backInStock.ExpireAfterDays, 0, 3650),
            FinishedRetentionDays = Math.Clamp(backInStock.FinishedRetentionDays, 0, 3650)
        };
    }

    /// <summary>Returns the choice that the text names, or <c>null</c> when it is blank or names none.</summary>
    public static T? ParseChoice<T>(string? value) where T : struct, Enum =>
        Enum.TryParse<T>(value?.Trim(), ignoreCase: true, out var choice) && Enum.IsDefined(choice) ? choice : null;

    public static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
