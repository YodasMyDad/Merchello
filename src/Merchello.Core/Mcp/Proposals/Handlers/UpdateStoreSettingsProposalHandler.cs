using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class UpdateStoreSettingsProposalHandler(
    IMerchelloStoreSettingsService storeSettingsService) : IMcpProposalHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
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
        var result = new CrudResult<McpStagedProposalData>();
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            result.AddErrorMessage("Settings patch object is required.");
            return result;
        }

        if (arguments.TryGetProperty("mcp", out _))
        {
            result.AddErrorMessage("MCP server settings cannot be modified through MCP proposals.");
            return result;
        }

        var current = await storeSettingsService.GetStoreConfigurationAsync(ct);
        var working = CloneConfiguration(current);
        var changes = new List<McpProposalChangeItem>();
        var warnings = new List<string>();

        ApplyPatch(arguments, working, current, changes, warnings, result);
        if (!result.Success)
        {
            return result;
        }

        if (changes.Count == 0)
        {
            result.AddErrorMessage("No store setting changes were detected compared to the current configuration.");
            return result;
        }

        var payloadJson = arguments.GetRawText();
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var snapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, ["store:default"], ct);

        var preview = new McpProposalPreview
        {
            Changes = changes,
            Warnings = warnings,
            AffectedCount = changes.Count
        };

        result.ResultObject = new McpStagedProposalData
        {
            ActionKind = ActionKind,
            Mode = Mode,
            Title = $"Update Store Settings ({changes.Count} change{(changes.Count == 1 ? "" : "s")})",
            Summary = $"Update {changes.Count} store configuration field{(changes.Count == 1 ? "" : "s")}.",
            PayloadJson = payloadJson,
            Preview = preview,
            TargetIds = ["store:default"],
            SnapshotHash = snapshotHash,
            RequiresTypedConfirm = RequiresTypedConfirm,
            ConfirmationPhrase = BuildConfirmationPhrase(preview),
            RequiredPermissions = RequiredPermissions
        };

        return result;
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
        }, JsonOptions);
        return McpCryptoHelper.ComputeSha256Hex(canonical);
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var result = new CrudResult<object>();
        var current = await storeSettingsService.GetStoreConfigurationAsync(ct);
        var working = CloneConfiguration(current);
        var changes = new List<McpProposalChangeItem>();
        var warnings = new List<string>();
        var validation = new CrudResult<McpStagedProposalData>();

        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(proposal.PayloadJson) ? "{}" : proposal.PayloadJson);
        ApplyPatch(doc.RootElement, working, current, changes, warnings, validation);
        if (!validation.Success)
        {
            foreach (var msg in validation.Messages)
            {
                result.Messages.Add(msg);
            }

            return result;
        }

        var saveResult = await storeSettingsService.SaveStoreConfigurationAsync(working, ct);
        if (!saveResult.Success || saveResult.ResultObject == null)
        {
            foreach (var msg in saveResult.Messages)
            {
                result.Messages.Add(msg);
            }

            if (result.Success)
            {
                result.AddErrorMessage("Failed to save store configuration.");
            }

            return result;
        }

        result.ResultObject = new
        {
            saved = true,
            updatedFields = changes.Select(c => $"{c.Entity}.{c.Field}").ToList()
        };
        return result;
    }

    private static StoreConfigurationDto CloneConfiguration(StoreConfigurationDto source)
    {
        var json = JsonSerializer.Serialize(source, JsonOptions);
        return JsonSerializer.Deserialize<StoreConfigurationDto>(json, JsonOptions) ?? new StoreConfigurationDto();
    }

    private static void ApplyPatch(
        JsonElement patch,
        StoreConfigurationDto target,
        StoreConfigurationDto current,
        List<McpProposalChangeItem> changes,
        List<string> warnings,
        CrudResult<McpStagedProposalData> errors)
    {
        if (patch.TryGetProperty("store", out var storeEl) && storeEl.ValueKind == JsonValueKind.Object)
        {
            PatchString(storeEl, "name", "Store", target.Store.Name, v => target.Store.Name = v, changes);
            PatchNullableString(storeEl, "email", "Store", target.Store.Email, v => target.Store.Email = v, changes);
            PatchNullableString(storeEl, "phone", "Store", target.Store.Phone, v => target.Store.Phone = v, changes);
            PatchNullableString(storeEl, "websiteUrl", "Store", target.Store.WebsiteUrl, v => target.Store.WebsiteUrl = v, changes);
            PatchString(storeEl, "address", "Store", target.Store.Address, v => target.Store.Address = v, changes);
            PatchString(storeEl, "invoiceNumberPrefix", "Store", target.Store.InvoiceNumberPrefix, v => target.Store.InvoiceNumberPrefix = v, changes);
            PatchBool(storeEl, "displayPricesIncTax", "Store", target.Store.DisplayPricesIncTax, v => target.Store.DisplayPricesIncTax = v, changes);
            PatchBool(storeEl, "showStockLevels", "Store", target.Store.ShowStockLevels, v => target.Store.ShowStockLevels = v, changes);

            if (TryGetInt(storeEl, "lowStockThreshold", out var threshold))
            {
                if (threshold < 0 || threshold > 100000)
                {
                    errors.AddErrorMessage("store.lowStockThreshold must be between 0 and 100000.");
                }
                else if (threshold != target.Store.LowStockThreshold)
                {
                    AddChange(changes, "Store", "lowStockThreshold", target.Store.LowStockThreshold.ToString(), threshold.ToString());
                    target.Store.LowStockThreshold = threshold;
                }
            }

            if (TryGetString(storeEl, "storeCurrencyCode", out var currency))
            {
                var normalized = currency.Trim().ToUpperInvariant();
                if (normalized.Length != 3 || !normalized.All(char.IsAsciiLetter))
                {
                    errors.AddErrorMessage("store.storeCurrencyCode must be a 3-letter ISO currency code.");
                }
                else if (!string.Equals(normalized, target.Store.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase))
                {
                    if (current.Store.IsCurrencyLocked)
                    {
                        errors.AddErrorMessage(
                            $"Store currency is locked to '{current.Store.StoreCurrencyCode}' because invoices already exist.");
                    }
                    else
                    {
                        AddChange(changes, "Store", "storeCurrencyCode", target.Store.StoreCurrencyCode, normalized);
                        target.Store.StoreCurrencyCode = normalized;
                        warnings.Add("Changing store currency affects all store pricing and reporting.");
                    }
                }
            }

            if (TryGetString(storeEl, "defaultShippingCountry", out var country))
            {
                var normalized = country.Trim().ToUpperInvariant();
                if (normalized.Length != 2 || !normalized.All(char.IsAsciiLetter))
                {
                    errors.AddErrorMessage("store.defaultShippingCountry must be a 2-letter ISO country code.");
                }
                else if (!string.Equals(normalized, target.Store.DefaultShippingCountry, StringComparison.OrdinalIgnoreCase))
                {
                    AddChange(changes, "Store", "defaultShippingCountry", target.Store.DefaultShippingCountry, normalized);
                    target.Store.DefaultShippingCountry = normalized;
                }
            }
        }

        if (patch.TryGetProperty("policies", out var policiesEl) && policiesEl.ValueKind == JsonValueKind.Object)
        {
            PatchNullableString(policiesEl, "termsUrl", "Policies", target.Policies.TermsUrl, v => target.Policies.TermsUrl = v, changes);
            PatchNullableString(policiesEl, "privacyUrl", "Policies", target.Policies.PrivacyUrl, v => target.Policies.PrivacyUrl = v, changes);
        }

        if (patch.TryGetProperty("checkout", out var checkoutEl) && checkoutEl.ValueKind == JsonValueKind.Object)
        {
            PatchNullableString(checkoutEl, "headerBackgroundColor", "Checkout", target.Checkout.HeaderBackgroundColor, v => target.Checkout.HeaderBackgroundColor = v, changes);
            PatchString(checkoutEl, "logoPosition", "Checkout", target.Checkout.LogoPosition, v => target.Checkout.LogoPosition = v, changes);
            PatchInt(checkoutEl, "logoMaxWidth", "Checkout", target.Checkout.LogoMaxWidth, 40, 1000, v => target.Checkout.LogoMaxWidth = v, changes, errors);
            PatchString(checkoutEl, "expressCheckoutLayout", "Checkout", target.Checkout.ExpressCheckoutLayout, v => target.Checkout.ExpressCheckoutLayout = v, changes);
            PatchString(checkoutEl, "primaryColor", "Checkout", target.Checkout.PrimaryColor, v => target.Checkout.PrimaryColor = v, changes);
            PatchString(checkoutEl, "accentColor", "Checkout", target.Checkout.AccentColor, v => target.Checkout.AccentColor = v, changes);
            PatchString(checkoutEl, "backgroundColor", "Checkout", target.Checkout.BackgroundColor, v => target.Checkout.BackgroundColor = v, changes);
            PatchString(checkoutEl, "textColor", "Checkout", target.Checkout.TextColor, v => target.Checkout.TextColor = v, changes);
            PatchString(checkoutEl, "errorColor", "Checkout", target.Checkout.ErrorColor, v => target.Checkout.ErrorColor = v, changes);
            PatchString(checkoutEl, "headingFontFamily", "Checkout", target.Checkout.HeadingFontFamily, v => target.Checkout.HeadingFontFamily = v, changes);
            PatchString(checkoutEl, "bodyFontFamily", "Checkout", target.Checkout.BodyFontFamily, v => target.Checkout.BodyFontFamily = v, changes);
            PatchBool(checkoutEl, "billingPhoneRequired", "Checkout", target.Checkout.BillingPhoneRequired, v => target.Checkout.BillingPhoneRequired = v, changes);

            if (HasPropertyCaseInsensitive(checkoutEl, "customScriptUrl"))
            {
                errors.AddErrorMessage("checkout.customScriptUrl cannot be modified through MCP proposals.");
            }

            if (HasPropertyCaseInsensitive(checkoutEl, "confirmationRedirectUrl"))
            {
                errors.AddErrorMessage("checkout.confirmationRedirectUrl cannot be modified through MCP proposals.");
            }

            if (checkoutEl.TryGetProperty("orderTerms", out var termsEl) && termsEl.ValueKind == JsonValueKind.Object)
            {
                PatchBool(termsEl, "showCheckbox", "Checkout.OrderTerms", target.Checkout.OrderTerms.ShowCheckbox, v => target.Checkout.OrderTerms.ShowCheckbox = v, changes);
                PatchString(termsEl, "checkboxText", "Checkout.OrderTerms", target.Checkout.OrderTerms.CheckboxText, v => target.Checkout.OrderTerms.CheckboxText = v, changes);
                PatchBool(termsEl, "checkboxRequired", "Checkout.OrderTerms", target.Checkout.OrderTerms.CheckboxRequired, v => target.Checkout.OrderTerms.CheckboxRequired = v, changes);
            }
        }

        if (patch.TryGetProperty("email", out var emailEl) && emailEl.ValueKind == JsonValueKind.Object)
        {
            PatchNullableString(emailEl, "defaultFromAddress", "Email", target.Email.DefaultFromAddress, v => target.Email.DefaultFromAddress = v, changes);
            PatchNullableString(emailEl, "defaultFromName", "Email", target.Email.DefaultFromName, v => target.Email.DefaultFromName = v, changes);

            if (emailEl.TryGetProperty("theme", out var themeEl) && themeEl.ValueKind == JsonValueKind.Object)
            {
                PatchString(themeEl, "primaryColor", "Email.Theme", target.Email.Theme.PrimaryColor, v => target.Email.Theme.PrimaryColor = v, changes);
                PatchString(themeEl, "textColor", "Email.Theme", target.Email.Theme.TextColor, v => target.Email.Theme.TextColor = v, changes);
                PatchString(themeEl, "backgroundColor", "Email.Theme", target.Email.Theme.BackgroundColor, v => target.Email.Theme.BackgroundColor = v, changes);
                PatchString(themeEl, "fontFamily", "Email.Theme", target.Email.Theme.FontFamily, v => target.Email.Theme.FontFamily = v, changes);
                PatchString(themeEl, "secondaryTextColor", "Email.Theme", target.Email.Theme.SecondaryTextColor, v => target.Email.Theme.SecondaryTextColor = v, changes);
                PatchString(themeEl, "contentBackgroundColor", "Email.Theme", target.Email.Theme.ContentBackgroundColor, v => target.Email.Theme.ContentBackgroundColor = v, changes);
            }
        }

        if (patch.TryGetProperty("invoiceReminders", out var remEl) && remEl.ValueKind == JsonValueKind.Object)
        {
            PatchInt(remEl, "reminderDaysBeforeDue", "InvoiceReminders", target.InvoiceReminders.ReminderDaysBeforeDue, 0, 90, v => target.InvoiceReminders.ReminderDaysBeforeDue = v, changes, errors);
            PatchInt(remEl, "overdueReminderIntervalDays", "InvoiceReminders", target.InvoiceReminders.OverdueReminderIntervalDays, 1, 90, v => target.InvoiceReminders.OverdueReminderIntervalDays = v, changes, errors);
            PatchInt(remEl, "maxOverdueReminders", "InvoiceReminders", target.InvoiceReminders.MaxOverdueReminders, 0, 20, v => target.InvoiceReminders.MaxOverdueReminders = v, changes, errors);
            PatchInt(remEl, "checkIntervalHours", "InvoiceReminders", target.InvoiceReminders.CheckIntervalHours, 1, 168, v => target.InvoiceReminders.CheckIntervalHours = v, changes, errors);
        }

        if (patch.TryGetProperty("abandonedCheckout", out var acEl) && acEl.ValueKind == JsonValueKind.Object)
        {
            if (acEl.TryGetProperty("abandonmentThresholdHours", out var thProp) && thProp.TryGetDouble(out var th))
            {
                if (th <= 0 || th > 720)
                {
                    errors.AddErrorMessage("abandonedCheckout.abandonmentThresholdHours must be between 0.1 and 720.");
                }
                else if (Math.Abs(th - target.AbandonedCheckout.AbandonmentThresholdHours) > 0.0001)
                {
                    AddChange(changes, "AbandonedCheckout", "abandonmentThresholdHours", target.AbandonedCheckout.AbandonmentThresholdHours.ToString("0.##"), th.ToString("0.##"));
                    target.AbandonedCheckout.AbandonmentThresholdHours = th;
                }
            }

            PatchInt(acEl, "recoveryExpiryDays", "AbandonedCheckout", target.AbandonedCheckout.RecoveryExpiryDays, 1, 365, v => target.AbandonedCheckout.RecoveryExpiryDays = v, changes, errors);
            PatchInt(acEl, "checkIntervalMinutes", "AbandonedCheckout", target.AbandonedCheckout.CheckIntervalMinutes, 5, 1440, v => target.AbandonedCheckout.CheckIntervalMinutes = v, changes, errors);
            PatchInt(acEl, "firstEmailDelayHours", "AbandonedCheckout", target.AbandonedCheckout.FirstEmailDelayHours, 0, 720, v => target.AbandonedCheckout.FirstEmailDelayHours = v, changes, errors);
            PatchInt(acEl, "reminderEmailDelayHours", "AbandonedCheckout", target.AbandonedCheckout.ReminderEmailDelayHours, 0, 720, v => target.AbandonedCheckout.ReminderEmailDelayHours = v, changes, errors);
            PatchInt(acEl, "finalEmailDelayHours", "AbandonedCheckout", target.AbandonedCheckout.FinalEmailDelayHours, 0, 720, v => target.AbandonedCheckout.FinalEmailDelayHours = v, changes, errors);
            PatchInt(acEl, "maxRecoveryEmails", "AbandonedCheckout", target.AbandonedCheckout.MaxRecoveryEmails, 0, 10, v => target.AbandonedCheckout.MaxRecoveryEmails = v, changes, errors);
        }
    }

    private static bool TryGetString(JsonElement parent, string prop, out string value)
    {
        if (parent.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String)
        {
            value = el.GetString() ?? string.Empty;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static bool TryGetInt(JsonElement parent, string prop, out int value)
    {
        if (parent.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    private static void PatchString(
        JsonElement parent,
        string prop,
        string entity,
        string existing,
        Action<string> apply,
        List<McpProposalChangeItem> changes)
    {
        if (!TryGetString(parent, prop, out var next))
        {
            return;
        }

        var trimmed = next.Trim();
        if (!string.Equals(existing, trimmed, StringComparison.Ordinal))
        {
            AddChange(changes, entity, prop, existing, trimmed);
            apply(trimmed);
        }
    }

    private static void PatchNullableString(
        JsonElement parent,
        string prop,
        string entity,
        string? existing,
        Action<string?> apply,
        List<McpProposalChangeItem> changes)
    {
        if (!parent.TryGetProperty(prop, out var el))
        {
            return;
        }

        string? next = el.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => string.IsNullOrWhiteSpace(el.GetString()) ? null : el.GetString()!.Trim(),
            _ => null
        };

        if (!string.Equals(existing, next, StringComparison.Ordinal))
        {
            AddChange(changes, entity, prop, existing, next);
            apply(next);
        }
    }

    private static void PatchBool(
        JsonElement parent,
        string prop,
        string entity,
        bool existing,
        Action<bool> apply,
        List<McpProposalChangeItem> changes)
    {
        if (!parent.TryGetProperty(prop, out var el))
        {
            return;
        }

        bool next;
        if (el.ValueKind == JsonValueKind.True)
        {
            next = true;
        }
        else if (el.ValueKind == JsonValueKind.False)
        {
            next = false;
        }
        else
        {
            return;
        }

        if (existing != next)
        {
            AddChange(changes, entity, prop, existing.ToString(), next.ToString());
            apply(next);
        }
    }

    private static void PatchInt(
        JsonElement parent,
        string prop,
        string entity,
        int existing,
        int min,
        int max,
        Action<int> apply,
        List<McpProposalChangeItem> changes,
        CrudResult<McpStagedProposalData> errors)
    {
        if (!TryGetInt(parent, prop, out var next))
        {
            return;
        }

        if (next < min || next > max)
        {
            errors.AddErrorMessage($"{entity}.{prop} must be between {min} and {max}.");
            return;
        }

        if (existing != next)
        {
            AddChange(changes, entity, prop, existing.ToString(), next.ToString());
            apply(next);
        }
    }

    private static bool HasPropertyCaseInsensitive(JsonElement parent, string propertyName)
    {
        if (parent.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var prop in parent.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase) &&
                prop.Value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            {
                return true;
            }
        }

        return false;
    }

    private static void AddChange(List<McpProposalChangeItem> changes, string entity, string field, string? before, string? after)
    {
        changes.Add(new McpProposalChangeItem
        {
            Entity = entity,
            Field = field,
            Operation = "update",
            OldValue = before,
            NewValue = after
        });
    }
}
