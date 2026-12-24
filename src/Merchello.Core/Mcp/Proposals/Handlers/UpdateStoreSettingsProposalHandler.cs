using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Authorization;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class UpdateStoreSettingsProposalHandler(
    IMerchelloStoreSettingsService storeSettingsService) : IMcpProposalHandler
{
    // Sections of the payload, with the name the reviewer sees
    private static readonly Dictionary<string, string> SectionLabels = new()
    {
        [string.Empty] = "Store",
        ["store"] = "Store",
        ["policies"] = "Policies",
        ["checkout"] = "Checkout",
        ["checkout.orderTerms"] = "Checkout.OrderTerms",
        ["email"] = "Email",
        ["email.theme"] = "Email.Theme",
        ["invoiceReminders"] = "InvoiceReminders",
        ["abandonedCheckout"] = "AbandonedCheckout"
    };

    // Settings without a value when they are cleared; every other setting must have one
    private static readonly HashSet<string> CanBeCleared = new(StringComparer.OrdinalIgnoreCase)
    {
        "store.email", "store.phone", "store.websiteUrl", "store.address",
        "policies.termsUrl", "policies.privacyUrl",
        "checkout.headerBackgroundColor",
        "email.defaultFromAddress", "email.defaultFromName"
    };

    public McpActionKind ActionKind => McpActionKind.UpdateStoreSettings;

    public McpProposalMode Mode => McpProposalMode.DirectExecute;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Write];

    public bool RequiresTypedConfirm => true;

    public string? BuildConfirmationPhrase(McpProposalPreview preview) => "UPDATE SETTINGS";

    public async Task<CrudResult<McpStagedProposalData>> StageAsync(
        McpProposalStageContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (!McpProposalArguments<StoreSettingsPatch>.TryRead(arguments, out var args, out var error))
        {
            return McpProposalResult.Rejected(error);
        }

        if (args.Has("mcp"))
        {
            return McpProposalResult.Rejected("MCP server settings cannot be modified through MCP proposals.");
        }

        foreach (var url in (string[])["customScriptUrl", "confirmationRedirectUrl"])
        {
            if (McpProposalJson.GetProperty(args.Sent("checkout") as JsonObject, url) != null)
            {
                return McpProposalResult.Rejected($"checkout.{url} cannot be modified through MCP proposals.");
            }
        }

        var payload = args.Value;
        if (FindCleared(args.ToChangePayload(), string.Empty) is { } field)
        {
            return McpProposalResult.Rejected($"{field} cannot be cleared. Leave it out to keep its value.");
        }

        var current = await storeSettingsService.GetStoreConfigurationAsync(ct);
        var warnings = new List<string>();
        var invalid = Normalize(payload, current, warnings);
        if (invalid != null)
        {
            return McpProposalResult.Rejected(invalid);
        }

        var change = args.ToChangePayload();
        var count = CountValues(change);
        var payloadJson = McpProposalJson.Serialize(change);
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var preview = new McpProposalPreview
        {
            Warnings = warnings,
            Skipped = args.Ignored,
            AffectedCount = Math.Max(1, count)
        };

        return new CrudResult<McpStagedProposalData>
        {
            ResultObject = new McpStagedProposalData
            {
                ActionKind = ActionKind,
                Mode = Mode,
                Title = $"Update Store Settings ({count} setting{(count == 1 ? "" : "s")})",
                Summary = $"Update {count} store configuration field{(count == 1 ? "" : "s")}.",
                PayloadJson = payloadJson,
                Preview = preview,
                TargetIds = ["store:default"],
                SnapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, ["store:default"], ct),
                RequiresTypedConfirm = RequiresTypedConfirm,
                ConfirmationPhrase = BuildConfirmationPhrase(preview),
                RequiredPermissions = RequiredPermissions
            }
        };
    }

    public async Task<McpProposalState?> ReadCurrentStateAsync(JsonElement payload, CancellationToken ct = default)
    {
        var current = await storeSettingsService.GetStoreConfigurationAsync(ct);
        return new McpProposalState { Current = McpProposalJson.ToObject(current), EntityLabels = SectionLabels };
    }

    public async Task<string> ComputeSnapshotHashAsync(
        JsonElement payload,
        IReadOnlyList<string> targetIds,
        CancellationToken ct = default)
    {
        var current = await storeSettingsService.GetStoreConfigurationAsync(ct);
        var canonical = JsonSerializer.Serialize(new
        {
            current.Store,
            current.Policies,
            current.Checkout,
            current.Email,
            current.InvoiceReminders,
            current.AbandonedCheckout
        });
        return McpCryptoHelper.ComputeSha256Hex(canonical);
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var change = JsonNode.Parse(proposal.PayloadJson ?? "{}")!.AsObject();
        var current = await storeSettingsService.GetStoreConfigurationAsync(ct);
        var invalid = Normalize(McpProposalJson.Read<StoreSettingsPatch>(change), current, []);
        if (invalid != null)
        {
            return McpProposalResult.NotApplied(invalid);
        }

        var saved = await storeSettingsService.SaveStoreConfigurationAsync(McpProposalJson.Overlay(current, change), ct);
        return saved.Success && saved.ResultObject != null
            ? McpProposalResult.Applied(new { saved = true, updatedFields = ListValues(change, string.Empty).ToList() })
            : McpProposalResult.NotApplied(saved, "Failed to save store configuration.");
    }

    private static string? FindCleared(JsonObject values, string path)
    {
        foreach (var (name, value) in values)
        {
            var childPath = path.Length == 0 ? name : $"{path}.{name}";
            var found = value switch
            {
                null => CanBeCleared.Contains(childPath) ? null : childPath,
                JsonObject child => FindCleared(child, childPath),
                _ => null
            };
            if (found != null)
            {
                return found;
            }
        }

        return null;
    }

    private static int CountValues(JsonObject values) => ListValues(values, string.Empty).Count();

    private static IEnumerable<string> ListValues(JsonObject values, string path) =>
        values.SelectMany(p =>
        {
            var childPath = path.Length == 0 ? p.Key : $"{path}.{p.Key}";
            return p.Value is JsonObject child ? ListValues(child, childPath) : [childPath];
        });

    /// <summary>
    /// Puts codes in their stored form and checks the values. Returns the first problem.
    /// </summary>
    private static string? Normalize(StoreSettingsPatch patch, StoreConfigurationDto current, List<string> warnings)
    {
        if (patch.Store is { } store)
        {
            if (store.StoreCurrencyCode != null)
            {
                store.StoreCurrencyCode = store.StoreCurrencyCode.ToUpperInvariant();
                if (store.StoreCurrencyCode.Length != 3 || !store.StoreCurrencyCode.All(char.IsAsciiLetter))
                {
                    return "store.storeCurrencyCode must be a 3-letter ISO currency code.";
                }

                if (store.StoreCurrencyCode != current.Store.StoreCurrencyCode)
                {
                    if (current.Store.IsCurrencyLocked)
                    {
                        return $"Store currency is locked to {McpProposalText.Quote(current.Store.StoreCurrencyCode)} because invoices already exist.";
                    }

                    warnings.Add("Changing store currency affects all store pricing and reporting.");
                }
            }

            if (store.DefaultShippingCountry != null)
            {
                store.DefaultShippingCountry = store.DefaultShippingCountry.ToUpperInvariant();
                if (store.DefaultShippingCountry.Length != 2 || !store.DefaultShippingCountry.All(char.IsAsciiLetter))
                {
                    return "store.defaultShippingCountry must be a 2-letter ISO country code.";
                }
            }
        }

        if (patch.Checkout?.LogoPosition is { } position && !Enum.IsDefined(position))
        {
            return $"checkout.logoPosition must be one of: {string.Join(", ", Enum.GetNames<LogoPosition>())}.";
        }

        if (patch.Checkout?.ExpressCheckoutLayout is { } layout && !Enum.IsDefined(layout))
        {
            return $"checkout.expressCheckoutLayout must be one of: {string.Join(", ", Enum.GetNames<ExpressCheckoutLayout>())}.";
        }

        if (patch.AbandonedCheckout?.AbandonmentThresholdHours is < 0.5 or > 720)
        {
            return "abandonedCheckout.abandonmentThresholdHours must be between 0.5 and 720.";
        }

        return FindInvalidText(patch)
            ?? OutOfRange("store.lowStockThreshold", patch.Store?.LowStockThreshold, 0, 100000)
            ?? OutOfRange("checkout.logoMaxWidth", patch.Checkout?.LogoMaxWidth, 40, 1000)
            ?? OutOfRange("invoiceReminders.reminderDaysBeforeDue", patch.InvoiceReminders?.ReminderDaysBeforeDue, 0, 90)
            ?? OutOfRange("invoiceReminders.overdueReminderIntervalDays", patch.InvoiceReminders?.OverdueReminderIntervalDays, 1, 90)
            ?? OutOfRange("invoiceReminders.maxOverdueReminders", patch.InvoiceReminders?.MaxOverdueReminders, 0, 20)
            ?? OutOfRange("invoiceReminders.checkIntervalHours", patch.InvoiceReminders?.CheckIntervalHours, 1, 168)
            ?? OutOfRange("abandonedCheckout.recoveryExpiryDays", patch.AbandonedCheckout?.RecoveryExpiryDays, 1, 365)
            ?? OutOfRange("abandonedCheckout.checkIntervalMinutes", patch.AbandonedCheckout?.CheckIntervalMinutes, 5, 1440)
            ?? OutOfRange("abandonedCheckout.firstEmailDelayHours", patch.AbandonedCheckout?.FirstEmailDelayHours, 0, 720)
            ?? OutOfRange("abandonedCheckout.reminderEmailDelayHours", patch.AbandonedCheckout?.ReminderEmailDelayHours, 0, 720)
            ?? OutOfRange("abandonedCheckout.finalEmailDelayHours", patch.AbandonedCheckout?.FinalEmailDelayHours, 0, 720)
            ?? OutOfRange("abandonedCheckout.maxRecoveryEmails", patch.AbandonedCheckout?.MaxRecoveryEmails, 0, 3);
    }

    private static string? FindInvalidText(StoreSettingsPatch patch)
    {
        var theme = patch.Email?.Theme;
        return McpStoreTextChecker.FindEmailProblem("store.email", patch.Store?.Email)
            ?? McpStoreTextChecker.FindUrlProblem("store.websiteUrl", patch.Store?.WebsiteUrl)
            ?? McpStoreTextChecker.FindUrlProblem("policies.termsUrl", patch.Policies?.TermsUrl, allowPath: true)
            ?? McpStoreTextChecker.FindUrlProblem("policies.privacyUrl", patch.Policies?.PrivacyUrl, allowPath: true)
            ?? McpStoreTextChecker.FindEmailProblem("email.defaultFromAddress", patch.Email?.DefaultFromAddress)
            ?? McpStoreTextChecker.FindLineProblem("email.defaultFromName", patch.Email?.DefaultFromName)
            ?? McpStoreTextChecker.FindFontProblem("email.theme.fontFamily", theme?.FontFamily)
            ?? McpStoreTextChecker.FindColorProblem("email.theme.primaryColor", theme?.PrimaryColor)
            ?? McpStoreTextChecker.FindColorProblem("email.theme.textColor", theme?.TextColor)
            ?? McpStoreTextChecker.FindColorProblem("email.theme.backgroundColor", theme?.BackgroundColor)
            ?? McpStoreTextChecker.FindColorProblem("email.theme.secondaryTextColor", theme?.SecondaryTextColor)
            ?? McpStoreTextChecker.FindColorProblem("email.theme.contentBackgroundColor", theme?.ContentBackgroundColor);
    }

    private static string? OutOfRange(string name, int? value, int min, int max) =>
        value < min || value > max ? $"{name} must be between {min} and {max}." : null;

    private sealed class StoreSettingsPatch
    {
        public StorePatch? Store { get; set; }
        public PoliciesPatch? Policies { get; set; }
        public CheckoutPatch? Checkout { get; set; }
        public EmailPatch? Email { get; set; }
        public InvoiceRemindersPatch? InvoiceReminders { get; set; }
        public AbandonedCheckoutPatch? AbandonedCheckout { get; set; }
    }

    private sealed class StorePatch
    {
        public string? Name { get; set; }
        public string? Email { get; set; }
        public string? Phone { get; set; }
        public string? WebsiteUrl { get; set; }
        public string? Address { get; set; }
        public string? InvoiceNumberPrefix { get; set; }
        public bool? DisplayPricesIncTax { get; set; }
        public bool? ShowStockLevels { get; set; }
        public int? LowStockThreshold { get; set; }
        public string? StoreCurrencyCode { get; set; }
        public string? DefaultShippingCountry { get; set; }
    }

    private sealed class PoliciesPatch
    {
        public string? TermsUrl { get; set; }
        public string? PrivacyUrl { get; set; }
    }

    private sealed class CheckoutPatch
    {
        public string? HeaderBackgroundColor { get; set; }
        public LogoPosition? LogoPosition { get; set; }
        public int? LogoMaxWidth { get; set; }
        public ExpressCheckoutLayout? ExpressCheckoutLayout { get; set; }
        public string? PrimaryColor { get; set; }
        public string? AccentColor { get; set; }
        public string? BackgroundColor { get; set; }
        public string? TextColor { get; set; }
        public string? ErrorColor { get; set; }
        public string? HeadingFontFamily { get; set; }
        public string? BodyFontFamily { get; set; }
        public bool? BillingPhoneRequired { get; set; }
        public OrderTermsPatch? OrderTerms { get; set; }
    }

    private sealed class OrderTermsPatch
    {
        public bool? ShowCheckbox { get; set; }
        public string? CheckboxText { get; set; }
        public bool? CheckboxRequired { get; set; }
    }

    private sealed class EmailPatch
    {
        public string? DefaultFromAddress { get; set; }
        public string? DefaultFromName { get; set; }
        public EmailThemePatch? Theme { get; set; }
    }

    private sealed class EmailThemePatch
    {
        public string? PrimaryColor { get; set; }
        public string? TextColor { get; set; }
        public string? BackgroundColor { get; set; }
        public string? FontFamily { get; set; }
        public string? SecondaryTextColor { get; set; }
        public string? ContentBackgroundColor { get; set; }
    }

    private sealed class InvoiceRemindersPatch
    {
        public int? ReminderDaysBeforeDue { get; set; }
        public int? OverdueReminderIntervalDays { get; set; }
        public int? MaxOverdueReminders { get; set; }
        public int? CheckIntervalHours { get; set; }
    }

    private sealed class AbandonedCheckoutPatch
    {
        public double? AbandonmentThresholdHours { get; set; }
        public int? RecoveryExpiryDays { get; set; }
        public int? CheckIntervalMinutes { get; set; }
        public int? FirstEmailDelayHours { get; set; }
        public int? ReminderEmailDelayHours { get; set; }
        public int? FinalEmailDelayHours { get; set; }
        public int? MaxRecoveryEmails { get; set; }
    }
}
