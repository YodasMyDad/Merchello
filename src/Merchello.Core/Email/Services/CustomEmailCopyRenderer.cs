using System.Net;
using System.Reflection;
using System.Text;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Email.Helpers;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Base;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Returns.Extensions;
using Merchello.Core.Returns.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Upsells.Extensions;

namespace Merchello.Core.Email.Services;

/// <summary>
/// Builds and compiles theme-aware MJML emails from merchant-customized Backoffice copy fields.
/// Strictly sanitizes body HTML and fails closed if MJML compilation fails.
/// </summary>
public class CustomEmailCopyRenderer(
    IEmailTokenResolver tokenResolver,
    IEmailContentSanitizer contentSanitizer,
    IMjmlCompiler mjmlCompiler,
    ICurrencyService? currencyService = null) : ICustomEmailCopyRenderer
{
    private static readonly MethodInfo ResolveTokensGenericMethod =
        typeof(IEmailTokenResolver).GetMethod(nameof(IEmailTokenResolver.ResolveTokens))
        ?? throw new InvalidOperationException("Could not locate ResolveTokens<TNotification> method");

    private static readonly MethodInfo ResolveTokenGenericMethod =
        typeof(IEmailTokenResolver).GetMethod(nameof(IEmailTokenResolver.ResolveToken))
        ?? throw new InvalidOperationException("Could not locate ResolveToken<TNotification> method");

    public (string Html, IReadOnlyList<string> Warnings) Render(
        EmailConfiguration configuration,
        object emailModel,
        Type notificationType,
        EmailStoreContext store,
        EmailThemeSettings theme,
        string? resolvedSubject = null,
        string? unsubscribeUrl = null)
    {
        var warnings = new List<string>();
        var effectiveTheme = theme ?? new EmailThemeSettings();
        var resolveTokensMethod = ResolveTokensGenericMethod.MakeGenericMethod(notificationType);
        var resolveTokenMethod = ResolveTokenGenericMethod.MakeGenericMethod(notificationType);

        string ResolveText(string? expr, string fieldLabel)
        {
            if (string.IsNullOrWhiteSpace(expr))
            {
                return string.Empty;
            }

            var resolved = resolveTokensMethod.Invoke(tokenResolver, [expr, emailModel]) as string ?? expr;
            if (tokenResolver.HasUnresolvedTokens(resolved))
            {
                warnings.Add($"{fieldLabel} contains unresolved tokens.");
            }

            return resolved;
        }

        string? ResolveSingleToken(string path) =>
            resolveTokenMethod.Invoke(tokenResolver, [path, emailModel]) as string;

        var title = !string.IsNullOrWhiteSpace(resolvedSubject)
            ? resolvedSubject
            : ResolveText(configuration.SubjectExpression, "Subject");
        var heading = ResolveText(configuration.HeadingExpression, "Heading");
        var sanitizedBody = contentSanitizer.RenderAndSanitizeBodyHtml(
            configuration.BodyContent,
            ResolveSingleToken,
            store.WebsiteUrl);
        if (tokenResolver.HasUnresolvedTokens(sanitizedBody))
        {
            warnings.Add("Body content contains unresolved tokens.");
        }

        var ctaLabel = ResolveText(configuration.CtaLabelExpression, "CTA label");
        string? safeCtaUrl = null;
        if (!string.IsNullOrWhiteSpace(configuration.CtaUrlExpression))
        {
            var rawCtaUrl = ResolveText(configuration.CtaUrlExpression, "CTA URL");
            if (!tokenResolver.HasUnresolvedTokens(rawCtaUrl))
            {
                safeCtaUrl = contentSanitizer.ResolveSafeUrl(rawCtaUrl, store.WebsiteUrl, allowMailto: true);
                if (string.IsNullOrEmpty(safeCtaUrl))
                {
                    warnings.Add("CTA URL is not a valid HTTP/HTTPS/mailto link and will be omitted.");
                }
            }
        }

        var perEmailFooter = ResolveText(configuration.FooterCopyExpression, "Footer copy");

        var sb = new StringBuilder();
        AppendEmailStart(sb, title, heading, effectiveTheme);
        AppendHeader(sb, store, effectiveTheme);

        // Main heading & custom rich-text body
        if (!string.IsNullOrWhiteSpace(heading) || !string.IsNullOrWhiteSpace(sanitizedBody))
        {
            sb.AppendLine("<mj-section>");
            sb.AppendLine("  <mj-column>");
            if (!string.IsNullOrWhiteSpace(heading))
            {
                sb.AppendLine($"    <mj-text font-size=\"24px\" font-weight=\"bold\">{HtmlEncode(heading)}</mj-text>");
            }

            if (!string.IsNullOrWhiteSpace(sanitizedBody))
            {
                sb.AppendLine($"    <mj-text>{sanitizedBody}</mj-text>");
            }

            sb.AppendLine("  </mj-column>");
            sb.AppendLine("</mj-section>");
        }

        // Optional dynamic structured details (Order Summary, Shipment, Abandoned Cart, Return RMA, Upsells)
        if (configuration.IncludeOrderSummary && ExtractNotification(emailModel) is { } notification)
        {
            AppendDynamicNotificationSummary(sb, notification, store, effectiveTheme);
        }

        // Optional CTA button
        if (!string.IsNullOrWhiteSpace(ctaLabel) && !string.IsNullOrWhiteSpace(safeCtaUrl))
        {
            var buttonTextColor = EmailColorContrastHelper.GetContrastingTextColor(effectiveTheme.PrimaryColor);
            sb.AppendLine("<mj-section>");
            sb.AppendLine("  <mj-column>");
            sb.AppendLine($"    <mj-button href=\"{HtmlEncode(safeCtaUrl)}\" background-color=\"{HtmlEncode(effectiveTheme.PrimaryColor)}\" color=\"{HtmlEncode(buttonTextColor)}\">{HtmlEncode(ctaLabel)}</mj-button>");
            sb.AppendLine("  </mj-column>");
            sb.AppendLine("</mj-section>");
        }

        // Optional per-email footer note
        if (!string.IsNullOrWhiteSpace(perEmailFooter))
        {
            sb.AppendLine("<mj-section>");
            sb.AppendLine("  <mj-column>");
            sb.AppendLine($"    <mj-text font-size=\"13px\" color=\"{HtmlEncode(effectiveTheme.SecondaryTextColor)}\">{EncodeMultiline(perEmailFooter)}</mj-text>");
            sb.AppendLine("  </mj-column>");
            sb.AppendLine("</mj-section>");
        }

        AppendFooter(sb, store, effectiveTheme, unsubscribeUrl);
        sb.AppendLine("  </mj-body>");
        sb.AppendLine("</mjml>");

        var compileResult = mjmlCompiler.Compile(sb.ToString());
        if (!compileResult.Success)
        {
            var errors = string.Join("; ", compileResult.Errors);
            throw new InvalidOperationException($"Custom email MJML compilation failed: {errors}");
        }

        foreach (var warning in compileResult.Errors)
        {
            warnings.Add($"MJML: {warning}");
        }

        return (compileResult.Html, warnings);
    }

    private void AppendEmailStart(StringBuilder sb, string title, string? preview, EmailThemeSettings theme)
    {
        sb.AppendLine("<mjml>");
        sb.AppendLine("  <mj-head>");
        sb.AppendLine($"    <mj-title>{HtmlEncode(title)}</mj-title>");
        if (!string.IsNullOrWhiteSpace(preview))
        {
            sb.AppendLine($"    <mj-preview>{HtmlEncode(preview)}</mj-preview>");
        }

        sb.AppendLine("    <mj-attributes>");
        sb.AppendLine($"      <mj-all font-family=\"{HtmlEncode(theme.FontFamily)}\" />");
        sb.AppendLine($"      <mj-text font-size=\"14px\" color=\"{HtmlEncode(theme.TextColor)}\" line-height=\"1.6\" />");
        sb.AppendLine($"      <mj-section background-color=\"{HtmlEncode(theme.ContentBackgroundColor)}\" padding=\"20px\" />");
        var buttonTextColor = EmailColorContrastHelper.GetContrastingTextColor(theme.PrimaryColor);
        sb.AppendLine($"      <mj-button background-color=\"{HtmlEncode(theme.PrimaryColor)}\" color=\"{HtmlEncode(buttonTextColor)}\" border-radius=\"4px\" />");
        sb.AppendLine("    </mj-attributes>");
        sb.AppendLine("    <mj-style>");
        sb.AppendLine($"      a {{ color: {HtmlEncode(theme.PrimaryColor)}; }}");
        sb.AppendLine("      p { margin: 0 0 12px 0; }");
        sb.AppendLine("      p:last-child { margin-bottom: 0; }");
        sb.AppendLine("      ul, ol { margin: 0 0 12px 0; padding-left: 20px; }");
        sb.AppendLine("      blockquote { margin: 12px 0; padding-left: 12px; border-left: 3px solid #dddddd; color: #666666; }");
        sb.AppendLine("    </mj-style>");
        sb.AppendLine("  </mj-head>");
        sb.AppendLine($"  <mj-body background-color=\"{HtmlEncode(theme.BackgroundColor)}\">");
    }

    private void AppendHeader(StringBuilder sb, EmailStoreContext store, EmailThemeSettings theme)
    {
        var headerBg = !string.IsNullOrWhiteSpace(store.HeaderBackgroundColor)
            ? store.HeaderBackgroundColor
            : theme.PrimaryColor;
        var logoWidth = Math.Clamp(store.LogoMaxWidth > 0 ? store.LogoMaxWidth : 150, 40, 400);

        sb.AppendLine($"<mj-section background-color=\"{HtmlEncode(headerBg)}\" padding=\"20px\">");
        sb.AppendLine("  <mj-column>");

        var resolvedLogoUrl = contentSanitizer.ResolveSafeUrl(store.LogoUrl, store.WebsiteUrl);
        if (!string.IsNullOrEmpty(resolvedLogoUrl))
        {
            sb.AppendLine($"    <mj-image src=\"{HtmlEncode(resolvedLogoUrl)}\" alt=\"{HtmlEncode(store.Name)}\" width=\"{logoWidth}px\" />");
        }
        else
        {
            var headerTextColor = EmailColorContrastHelper.GetContrastingTextColor(headerBg);
            sb.AppendLine($"    <mj-text font-size=\"24px\" font-weight=\"bold\" color=\"{HtmlEncode(headerTextColor)}\" align=\"center\">{HtmlEncode(store.Name)}</mj-text>");
        }

        sb.AppendLine("  </mj-column>");
        sb.AppendLine("</mj-section>");
    }

    private void AppendFooter(
        StringBuilder sb,
        EmailStoreContext store,
        EmailThemeSettings theme,
        string? unsubscribeUrl)
    {
        sb.AppendLine($"<mj-section background-color=\"{HtmlEncode(theme.BackgroundColor)}\" padding=\"20px\">");
        sb.AppendLine("  <mj-column>");
        sb.AppendLine("    <mj-divider border-color=\"#dddddd\" />");

        if (!string.IsNullOrWhiteSpace(store.FooterText))
        {
            sb.AppendLine($"    <mj-text align=\"center\" color=\"{HtmlEncode(theme.SecondaryTextColor)}\" font-size=\"12px\">");
            sb.AppendLine($"      {EncodeMultiline(store.FooterText)}");
            sb.AppendLine("    </mj-text>");
        }

        // Social links
        var validSocialLinks = (store.SocialLinks ?? [])
            .Select(link => (
                Label: !string.IsNullOrWhiteSpace(link.Label) ? link.Label.Trim() : FormatPlatformLabel(link.Platform),
                SafeUrl: contentSanitizer.ResolveSafeUrl(link.Url, store.WebsiteUrl)))
            .Where(x => !string.IsNullOrWhiteSpace(x.Label) && !string.IsNullOrWhiteSpace(x.SafeUrl))
            .ToList();

        if (validSocialLinks.Count > 0)
        {
            var linksHtml = string.Join(
                " &nbsp;&middot;&nbsp; ",
                validSocialLinks.Select(x =>
                    $"<a href=\"{HtmlEncode(x.SafeUrl!)}\" style=\"color: {HtmlEncode(theme.PrimaryColor)}; text-decoration: none; font-weight: 500;\">{HtmlEncode(x.Label)}</a>"));
            sb.AppendLine($"    <mj-text align=\"center\" color=\"{HtmlEncode(theme.SecondaryTextColor)}\" font-size=\"12px\" padding-bottom=\"6px\">");
            sb.AppendLine($"      {linksHtml}");
            sb.AppendLine("    </mj-text>");
        }

        // Store identity & address
        sb.AppendLine($"    <mj-text align=\"center\" color=\"{HtmlEncode(theme.SecondaryTextColor)}\" font-size=\"12px\">");
        sb.AppendLine($"      {HtmlEncode(store.Name)}");
        if (store.Address != null)
        {
            var addressParts = new List<string>();
            if (!string.IsNullOrEmpty(store.Address.AddressOne)) addressParts.Add(store.Address.AddressOne);
            if (!string.IsNullOrEmpty(store.Address.AddressTwo)) addressParts.Add(store.Address.AddressTwo);
            if (!string.IsNullOrEmpty(store.Address.TownCity)) addressParts.Add(store.Address.TownCity);
            if (!string.IsNullOrEmpty(store.Address.PostalCode)) addressParts.Add(store.Address.PostalCode);
            if (!string.IsNullOrEmpty(store.Address.Country)) addressParts.Add(store.Address.Country);
            if (addressParts.Count > 0)
            {
                sb.AppendLine($"      <br/>{HtmlEncode(string.Join(", ", addressParts))}");
            }
        }
        sb.AppendLine("    </mj-text>");

        if (!string.IsNullOrEmpty(store.Email) || !string.IsNullOrEmpty(store.Phone))
        {
            sb.AppendLine($"    <mj-text align=\"center\" color=\"{HtmlEncode(theme.SecondaryTextColor)}\" font-size=\"12px\">");
            if (!string.IsNullOrEmpty(store.Email))
            {
                sb.AppendLine($"      Email: <a href=\"mailto:{HtmlEncode(store.Email)}\" style=\"color: {HtmlEncode(theme.PrimaryColor)};\">{HtmlEncode(store.Email)}</a>");
            }
            if (!string.IsNullOrEmpty(store.Phone))
            {
                sb.AppendLine($"      {(!string.IsNullOrEmpty(store.Email) ? " | " : "")}Phone: {HtmlEncode(store.Phone)}");
            }
            sb.AppendLine("    </mj-text>");
        }

        var safeUnsubscribeUrl = contentSanitizer.ResolveSafeUrl(unsubscribeUrl, store.WebsiteUrl);
        if (!string.IsNullOrEmpty(safeUnsubscribeUrl))
        {
            sb.AppendLine($"    <mj-text align=\"center\" color=\"{HtmlEncode(theme.SecondaryTextColor)}\" font-size=\"11px\" padding-top=\"8px\">");
            sb.AppendLine($"      Don't want reminder emails? <a href=\"{HtmlEncode(safeUnsubscribeUrl)}\" style=\"color: {HtmlEncode(theme.SecondaryTextColor)}; text-decoration: underline;\">Unsubscribe</a>");
            sb.AppendLine("    </mj-text>");
        }

        sb.AppendLine("  </mj-column>");
        sb.AppendLine("</mj-section>");
    }

    private void AppendDynamicNotificationSummary(
        StringBuilder sb,
        MerchelloNotification notification,
        EmailStoreContext store,
        EmailThemeSettings theme)
    {
        switch (notification)
        {
            case ShipmentStatusChangedNotification shipmentChanged:
                AppendShipmentSummary(sb, shipmentChanged.Shipment, store);
                break;
            case ShipmentCreatedNotification shipmentCreated:
                AppendShipmentSummary(sb, shipmentCreated.Shipment, store);
                break;
            case ShipmentSavedNotification shipmentSaved:
                AppendShipmentSummary(sb, shipmentSaved.Shipment, store);
                break;
            case CheckoutAbandonedNotificationBase abandoned:
                AppendAbandonedCartSummary(sb, abandoned, store);
                break;
            default:
                if (ExtractReturn(notification) is { } ret)
                {
                    AppendReturnSummary(sb, ret, store);
                }
                else if (ExtractInvoice(notification) is { } invoice)
                {
                    AppendOrderSummary(sb, invoice, store);
                }
                break;
        }

        AppendUpsellSuggestions(sb, notification, store, theme);
    }

    private void AppendOrderSummary(StringBuilder sb, Invoice invoice, EmailStoreContext store)
    {
        var currencyCode = !string.IsNullOrWhiteSpace(invoice.CurrencyCode)
            ? invoice.CurrencyCode.Trim().ToUpperInvariant()
            : (store.CurrencyCode ?? "USD");
        var symbol = !string.IsNullOrWhiteSpace(invoice.CurrencySymbol)
            ? invoice.CurrencySymbol
            : ResolveCurrencySymbol(currencyCode, store.CurrencySymbol);

        var allLineItems = invoice.Orders?
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.GiftCard or LineItemType.Addon)
            .ToList() ?? [];
        var parentItems = allLineItems
            .Where(li => li.LineItemType is not LineItemType.Addon)
            .ToList();

        var invoiceCulture = LineItemDisplayExtensions.ResolveCultureOrInvariant(invoice.Culture);
        var prices = ShownLinePrices.For(invoice, currencyService, currencyCode);
        var charges = ShownInvoiceCharges.For(invoice, prices, currencyService);

        if (parentItems.Count > 0)
        {
            sb.AppendLine("<mj-section padding=\"10px 20px\">");
            sb.AppendLine("  <mj-column>");
            sb.AppendLine("    <mj-text font-size=\"18px\" font-weight=\"bold\">Order Summary</mj-text>");
            sb.AppendLine("    <mj-table>");
            sb.AppendLine("      <tr style=\"border-bottom: 1px solid #ecedee;\">");
            sb.AppendLine("        <th style=\"padding: 8px 0; text-align: left;\">Item</th>");
            sb.AppendLine("        <th style=\"padding: 8px 0; text-align: center;\">Qty</th>");
            sb.AppendLine("        <th style=\"padding: 8px 0; text-align: right;\">Price</th>");
            sb.AppendLine("      </tr>");

            foreach (var item in parentItems)
            {
                var addons = allLineItems.Where(li => li.IsAddonLinkedToParent(item)).ToList();
                var lineTotal = prices.LineTotal(item) + addons.Sum(prices.LineTotal);
                var displayName = item.GetProductRootName();
                if (string.IsNullOrWhiteSpace(displayName))
                {
                    displayName = item.Name ?? item.Sku ?? "Item";
                }
                var options = item.GetSelectedOptions();
                var backorderNote = item.GetBackorderOrPreOrderNote(invoiceCulture);

                sb.AppendLine("      <tr style=\"border-bottom: 1px solid #ecedee;\">");
                sb.AppendLine("        <td style=\"padding: 8px 0;\">");
                sb.AppendLine($"          <div style=\"font-weight: 500;\">{HtmlEncode(displayName)}</div>");
                if (options.Count > 0)
                {
                    sb.AppendLine($"          <div style=\"font-size: 13px; color: #666;\">{HtmlEncode(options.FormatOptionsCommaSeparated())}</div>");
                }
                if (!string.IsNullOrWhiteSpace(backorderNote))
                {
                    sb.AppendLine($"          <div style=\"font-size: 12px; color: #8a6500; font-weight: 600; margin-top: 2px;\">{HtmlEncode(backorderNote)}</div>");
                }
                foreach (var addon in addons)
                {
                    var addonName = string.IsNullOrWhiteSpace(addon.Name) ? (addon.Sku ?? "Add-on") : addon.Name;
                    var addonAmountPrefix = addon.Amount >= 0 ? "+" : "-";
                    var addonAmount = Math.Abs(prices.UnitPrice(addon));
                    sb.AppendLine(
                        $"          <div style=\"font-size: 12px; color: #666; margin-top: 2px;\">{HtmlEncode(addonName)} ({addonAmountPrefix}{HtmlEncode(FormatMoney(addonAmount, currencyCode, symbol))})</div>");
                }
                sb.AppendLine("        </td>");
                sb.AppendLine($"        <td style=\"padding: 8px 0; text-align: center;\">{item.Quantity}</td>");
                sb.AppendLine($"        <td style=\"padding: 8px 0; text-align: right;\">{HtmlEncode(FormatMoney(lineTotal, currencyCode, symbol))}</td>");
                sb.AppendLine("      </tr>");
            }

            sb.AppendLine("    </mj-table>");
            sb.AppendLine("  </mj-column>");
            sb.AppendLine("</mj-section>");
        }

        var shippingTotal = charges.Shipping;
        sb.AppendLine("<mj-section padding=\"10px 20px\">");
        sb.AppendLine("  <mj-column>");
        sb.AppendLine("    <mj-table>");
        sb.AppendLine($"      <tr><td style=\"padding: 4px 0;\">Subtotal</td><td style=\"padding: 4px 0; text-align: right;\">{HtmlEncode(FormatMoney(prices.SubTotal, currencyCode, symbol))}</td></tr>");
        if (prices.Discount > 0m)
        {
            sb.AppendLine($"      <tr><td style=\"padding: 4px 0;\">Discount</td><td style=\"padding: 4px 0; text-align: right;\">-{HtmlEncode(FormatMoney(prices.Discount, currencyCode, symbol))}</td></tr>");
        }
        if (shippingTotal > 0m)
        {
            sb.AppendLine($"      <tr><td style=\"padding: 4px 0;\">Shipping</td><td style=\"padding: 4px 0; text-align: right;\">{HtmlEncode(FormatMoney(shippingTotal, currencyCode, symbol))}</td></tr>");
        }
        if (charges.PaymentFee > 0m)
        {
            sb.AppendLine($"      <tr><td style=\"padding: 4px 0;\">Payment Fee</td><td style=\"padding: 4px 0; text-align: right;\">{HtmlEncode(FormatMoney(charges.PaymentFee, currencyCode, symbol))}</td></tr>");
        }
        if (invoice.Tax > 0m)
        {
            sb.AppendLine($"      <tr><td style=\"padding: 4px 0;\">{(invoice.PricesIncludeTax ? "Tax (included)" : "Tax")}</td><td style=\"padding: 4px 0; text-align: right;\">{HtmlEncode(FormatMoney(invoice.Tax, currencyCode, symbol))}</td></tr>");
        }
        if (charges.AdjustmentsAfterTax != 0m)
        {
            sb.AppendLine($"      <tr><td style=\"padding: 4px 0;\">Adjustments</td><td style=\"padding: 4px 0; text-align: right;\">{HtmlEncode(FormatMoney(charges.AdjustmentsAfterTax, currencyCode, symbol))}</td></tr>");
        }
        sb.AppendLine($"      <tr style=\"border-top: 2px solid #333;\"><td style=\"padding: 8px 0; font-weight: bold;\">Total</td><td style=\"padding: 8px 0; text-align: right; font-weight: bold;\">{HtmlEncode(FormatMoney(invoice.Total, currencyCode, symbol))} {HtmlEncode(currencyCode)}</td></tr>");
        sb.AppendLine("    </mj-table>");
        sb.AppendLine("  </mj-column>");
        sb.AppendLine("</mj-section>");

        var physicalOrders = (invoice.Orders ?? [])
            .Where(o => !string.Equals(o.ShippingProviderKey, "digital", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var isPickupInvoice = physicalOrders.Count > 0 &&
            physicalOrders.All(o => o.FulfillmentType == Shipping.Models.ShipmentType.LocalPickup);

        if (invoice.ShippingAddress != null || invoice.BillingAddress != null)
        {
            sb.AppendLine("<mj-section padding=\"10px 20px\">");
            if (invoice.ShippingAddress != null)
            {
                sb.AppendLine("  <mj-column>");
                AppendAddressBlock(sb, isPickupInvoice ? "Pickup Location" : "Shipping Address", invoice.ShippingAddress, showName: !isPickupInvoice);
                sb.AppendLine("  </mj-column>");
            }
            if (invoice.BillingAddress != null)
            {
                sb.AppendLine("  <mj-column>");
                AppendAddressBlock(sb, "Billing Address", invoice.BillingAddress);
                sb.AppendLine("  </mj-column>");
            }
            sb.AppendLine("</mj-section>");
        }

        var showDeliveryInstructions = !isPickupInvoice && !string.IsNullOrWhiteSpace(invoice.DeliveryInstructions);
        if (invoice.IsGift || showDeliveryInstructions || !string.IsNullOrWhiteSpace(invoice.CustomerNote))
        {
            sb.AppendLine("<mj-section padding=\"10px 20px\">");
            sb.AppendLine("  <mj-column background-color=\"#f8f9fa\" border-radius=\"6px\" padding=\"16px\">");
            if (invoice.IsGift)
            {
                sb.AppendLine("    <mj-text><strong>Gift Order</strong></mj-text>");
                if (!string.IsNullOrWhiteSpace(invoice.GiftMessage))
                {
                    sb.AppendLine($"    <mj-text>Gift message: {HtmlEncode(invoice.GiftMessage)}</mj-text>");
                }
            }
            if (showDeliveryInstructions)
            {
                sb.AppendLine($"    <mj-text><strong>Delivery Instructions:</strong> {HtmlEncode(invoice.DeliveryInstructions!)}</mj-text>");
            }
            if (!string.IsNullOrWhiteSpace(invoice.CustomerNote))
            {
                sb.AppendLine($"    <mj-text><strong>Order Note:</strong> {HtmlEncode(invoice.CustomerNote)}</mj-text>");
            }
            sb.AppendLine("  </mj-column>");
            sb.AppendLine("</mj-section>");
        }
    }

    private void AppendShipmentSummary(StringBuilder sb, Shipping.Models.Shipment shipment, EmailStoreContext store)
    {
        if (!string.IsNullOrWhiteSpace(shipment.Carrier) || !string.IsNullOrWhiteSpace(shipment.TrackingNumber))
        {
            sb.AppendLine("<mj-section padding=\"10px 20px\">");
            sb.AppendLine("  <mj-column background-color=\"#f8f9fa\" border-radius=\"6px\" padding=\"16px\">");
            sb.AppendLine("    <mj-table>");
            if (!string.IsNullOrWhiteSpace(shipment.Carrier))
            {
                sb.AppendLine($"      <tr><td style=\"padding: 6px 0; color: #666666;\">Carrier</td><td style=\"padding: 6px 0; text-align: right; font-weight: bold;\">{HtmlEncode(shipment.Carrier)}</td></tr>");
            }
            if (!string.IsNullOrWhiteSpace(shipment.TrackingNumber))
            {
                sb.AppendLine($"      <tr><td style=\"padding: 6px 0; color: #666666;\">Tracking Number</td><td style=\"padding: 6px 0; text-align: right; font-family: monospace;\">{HtmlEncode(shipment.TrackingNumber)}</td></tr>");
            }
            sb.AppendLine("    </mj-table>");
            sb.AppendLine("  </mj-column>");
            sb.AppendLine("</mj-section>");
        }

        var isPickupShipment = shipment.ShipmentType == Shipping.Models.ShipmentType.LocalPickup;

        if (shipment.Address != null)
        {
            var addressTitle = isPickupShipment
                ? "Pickup Location"
                : "Delivery Address";
            sb.AppendLine("<mj-section padding=\"10px 20px\">");
            sb.AppendLine("  <mj-column>");
            AppendAddressBlock(sb, addressTitle, shipment.Address, showName: !isPickupShipment);
            sb.AppendLine("  </mj-column>");
            sb.AppendLine("</mj-section>");
        }

        if (isPickupShipment && shipment.Warehouse != null)
        {
            var wh = shipment.Warehouse;
            var openHours = wh.PickupOperatingHours
                .Where(h => h.IsOpen && !string.IsNullOrWhiteSpace(h.OpenTime) && !string.IsNullOrWhiteSpace(h.CloseTime))
                .ToList();
            if (!string.IsNullOrWhiteSpace(wh.PickupInstructions) ||
                !string.IsNullOrWhiteSpace(wh.ExpectedReadyTimeLabel) ||
                openHours.Count > 0)
            {
                sb.AppendLine("<mj-section padding=\"10px 20px\">");
                sb.AppendLine("  <mj-column background-color=\"#f8f9fa\" border-radius=\"6px\" padding=\"16px\">");
                if (!string.IsNullOrWhiteSpace(wh.Name))
                {
                    sb.AppendLine($"    <mj-text><strong>{HtmlEncode(wh.Name)}</strong></mj-text>");
                }
                if (!string.IsNullOrWhiteSpace(wh.ExpectedReadyTimeLabel))
                {
                    sb.AppendLine($"    <mj-text>{HtmlEncode(wh.ExpectedReadyTimeLabel)}</mj-text>");
                }
                if (!string.IsNullOrWhiteSpace(wh.PickupInstructions))
                {
                    sb.AppendLine($"    <mj-text><strong>Pickup Instructions:</strong> {HtmlEncode(wh.PickupInstructions)}</mj-text>");
                }
                if (openHours.Count > 0)
                {
                    var formattedHours = string.Join(" &middot; ", openHours.Select(h => $"{h.DayOfWeek.ToString()[..3]}: {HtmlEncode(h.OpenTime!)}–{HtmlEncode(h.CloseTime!)}"));
                    sb.AppendLine($"    <mj-text><strong>Opening Hours:</strong> {formattedHours}</mj-text>");
                }
                sb.AppendLine("  </mj-column>");
                sb.AppendLine("</mj-section>");
            }
        }

        var shipmentInvoice = shipment.Order?.Invoice;
        var showShipmentDeliveryInstructions = !isPickupShipment && !string.IsNullOrWhiteSpace(shipmentInvoice?.DeliveryInstructions);
        if (shipmentInvoice != null && (shipmentInvoice.IsGift || showShipmentDeliveryInstructions))
        {
            sb.AppendLine("<mj-section padding=\"10px 20px\">");
            sb.AppendLine("  <mj-column background-color=\"#f8f9fa\" border-radius=\"6px\" padding=\"16px\">");
            if (shipmentInvoice.IsGift)
            {
                sb.AppendLine("    <mj-text><strong>Gift Order</strong></mj-text>");
                if (!string.IsNullOrWhiteSpace(shipmentInvoice.GiftMessage))
                {
                    sb.AppendLine($"    <mj-text>Gift message: {HtmlEncode(shipmentInvoice.GiftMessage)}</mj-text>");
                }
            }
            if (showShipmentDeliveryInstructions)
            {
                sb.AppendLine($"    <mj-text><strong>Delivery Instructions:</strong> {HtmlEncode(shipmentInvoice.DeliveryInstructions!)}</mj-text>");
            }
            sb.AppendLine("  </mj-column>");
            sb.AppendLine("</mj-section>");
        }
    }

    private void AppendAbandonedCartSummary(StringBuilder sb, CheckoutAbandonedNotificationBase abandoned, EmailStoreContext store)
    {
        if (abandoned.LineItems is not { Count: > 0 })
        {
            return;
        }

        var currencyCode = !string.IsNullOrWhiteSpace(abandoned.CurrencyCode)
            ? abandoned.CurrencyCode.Trim().ToUpperInvariant()
            : (store.CurrencyCode ?? "USD");
        var currencySymbol = !string.IsNullOrWhiteSpace(abandoned.CurrencySymbol)
            ? abandoned.CurrencySymbol
            : ResolveCurrencySymbol(currencyCode, store.CurrencySymbol);

        sb.AppendLine("<mj-section padding=\"10px 20px\">");
        sb.AppendLine("  <mj-column>");
        sb.AppendLine("    <mj-table>");
        sb.AppendLine("      <tr style=\"border-bottom: 1px solid #ecedee;\">");
        sb.AppendLine("        <th style=\"padding: 8px 0; text-align: left;\">Item</th>");
        sb.AppendLine("        <th style=\"padding: 8px 0; text-align: center;\">Qty</th>");
        sb.AppendLine("        <th style=\"padding: 8px 0; text-align: right;\">Price</th>");
        sb.AppendLine("      </tr>");

        foreach (var item in abandoned.LineItems)
        {
            var title = !string.IsNullOrWhiteSpace(item.ProductRootName)
                ? item.ProductRootName
                : (!string.IsNullOrWhiteSpace(item.Name) ? item.Name : item.Sku);
            var priceText = !string.IsNullOrWhiteSpace(item.FormattedLineTotal)
                ? item.FormattedLineTotal
                : FormatMoney(item.LineTotal, currencyCode, currencySymbol);
            sb.AppendLine("      <tr style=\"border-bottom: 1px solid #ecedee;\">");
            sb.AppendLine($"        <td style=\"padding: 8px 0;\">{HtmlEncode(title)}</td>");
            sb.AppendLine($"        <td style=\"padding: 8px 0; text-align: center;\">{item.Quantity}</td>");
            sb.AppendLine($"        <td style=\"padding: 8px 0; text-align: right;\">{HtmlEncode(priceText)}</td>");
            sb.AppendLine("      </tr>");
        }

        foreach (var row in abandoned.TotalRows)
        {
            sb.AppendLine("      <tr>");
            sb.AppendLine($"        <td colspan=\"2\" style=\"padding: 5px 0;\">{HtmlEncode(row.Label)}</td>");
            sb.AppendLine($"        <td style=\"padding: 5px 0; text-align: right;\">{HtmlEncode(row.FormattedAmount)}</td>");
            sb.AppendLine("      </tr>");
        }

        sb.AppendLine("    </mj-table>");
        sb.AppendLine("  </mj-column>");
        sb.AppendLine("</mj-section>");
    }

    private static void AppendReturnSummary(StringBuilder sb, Return ret, EmailStoreContext store)
    {
        sb.AppendLine("<mj-section padding=\"10px 20px\">");
        sb.AppendLine("  <mj-column background-color=\"#f8f9fa\" border-radius=\"6px\" padding=\"16px\">");
        sb.AppendLine("    <mj-table>");
        sb.AppendLine($"      <tr><td style=\"padding: 6px 0; color: #666666;\">RMA Number</td><td style=\"padding: 6px 0; text-align: right; font-weight: bold;\">{HtmlEncode(ret.RmaNumber)}</td></tr>");
        sb.AppendLine($"      <tr><td style=\"padding: 6px 0; color: #666666;\">Resolution</td><td style=\"padding: 6px 0; text-align: right;\">{HtmlEncode(ret.ReturnType.GetReturnTypeLabel())}</td></tr>");
        foreach (var item in ret.LineItems ?? [])
        {
            sb.AppendLine($"      <tr><td style=\"padding: 6px 0;\">{HtmlEncode(item.Name)}</td><td style=\"padding: 6px 0; text-align: right;\">Qty {item.QuantityRequested}</td></tr>");
        }
        sb.AppendLine("    </mj-table>");
        sb.AppendLine("  </mj-column>");
        sb.AppendLine("</mj-section>");

        if (!string.IsNullOrWhiteSpace(store.ReturnAddress))
        {
            sb.AppendLine("<mj-section padding=\"10px 20px\">");
            sb.AppendLine("  <mj-column>");
            sb.AppendLine("    <mj-text font-weight=\"bold\" padding-bottom=\"4px\">Return Address</mj-text>");
            sb.AppendLine($"    <mj-text padding-top=\"0\">{EncodeMultiline(store.ReturnAddress)}</mj-text>");
            sb.AppendLine("  </mj-column>");
            sb.AppendLine("</mj-section>");
        }
    }

    private void AppendUpsellSuggestions(
        StringBuilder sb,
        MerchelloNotification notification,
        EmailStoreContext store,
        EmailThemeSettings theme)
    {
        var suggestions = notification.GetUpsellSuggestions();
        if (suggestions.Count == 0)
        {
            return;
        }

        foreach (var suggestion in suggestions)
        {
            var products = suggestion.Products.Take(3).ToList();
            if (products.Count == 0)
            {
                continue;
            }

            sb.AppendLine("<mj-section padding=\"10px 20px\">");
            sb.AppendLine("  <mj-column>");
            sb.AppendLine($"    <mj-text font-size=\"18px\" font-weight=\"bold\">{HtmlEncode(suggestion.Heading)}</mj-text>");
            if (!string.IsNullOrWhiteSpace(suggestion.Message))
            {
                sb.AppendLine($"    <mj-text>{HtmlEncode(suggestion.Message)}</mj-text>");
            }
            sb.AppendLine("  </mj-column>");
            sb.AppendLine("</mj-section>");

            var colWidth = products.Count switch { 1 => "100%", 2 => "50%", _ => "33%" };
            sb.AppendLine("<mj-section padding=\"0 20px 10px 20px\">");
            foreach (var product in products)
            {
                sb.AppendLine($"  <mj-column width=\"{colWidth}\">");
                sb.AppendLine($"    <mj-text align=\"center\" font-weight=\"bold\">{HtmlEncode(product.Name)}</mj-text>");
                sb.AppendLine($"    <mj-text align=\"center\">{HtmlEncode(product.FormattedPrice)}</mj-text>");
                var productUrl = contentSanitizer.ResolveSafeUrl(product.Url, store.WebsiteUrl);
                if (!string.IsNullOrWhiteSpace(productUrl))
                {
                    sb.AppendLine($"    <mj-button href=\"{HtmlEncode(productUrl)}\" background-color=\"{HtmlEncode(theme.PrimaryColor)}\">View Product</mj-button>");
                }
                sb.AppendLine("  </mj-column>");
            }
            sb.AppendLine("</mj-section>");
        }
    }

    private static void AppendAddressBlock(StringBuilder sb, string title, Address address, bool showName = true)
    {
        sb.AppendLine($"    <mj-text font-weight=\"bold\" padding-bottom=\"4px\">{HtmlEncode(title)}</mj-text>");
        var lines = new List<string>();
        if (showName && !string.IsNullOrWhiteSpace(address.Name)) lines.Add(address.Name);
        if (!string.IsNullOrWhiteSpace(address.Company)) lines.Add(address.Company);
        if (!string.IsNullOrWhiteSpace(address.AddressOne)) lines.Add(address.AddressOne);
        if (!string.IsNullOrWhiteSpace(address.AddressTwo)) lines.Add(address.AddressTwo);
        var cityState = string.Join(", ",
            new[] { address.TownCity, address.CountyState?.Name, address.PostalCode }
                .Where(s => !string.IsNullOrWhiteSpace(s)));
        if (!string.IsNullOrWhiteSpace(cityState)) lines.Add(cityState);
        if (!string.IsNullOrWhiteSpace(address.Country)) lines.Add(address.Country);

        if (lines.Count > 0)
        {
            sb.AppendLine($"    <mj-text padding-top=\"0\">{string.Join("<br/>", lines.Select(HtmlEncode))}</mj-text>");
        }
    }

    private static MerchelloNotification? ExtractNotification(object? emailModel) =>
        emailModel as MerchelloNotification
        ?? emailModel?.GetType().GetProperty(nameof(EmailModel.Notification))?.GetValue(emailModel) as MerchelloNotification;

    private static Return? ExtractReturn(MerchelloNotification notification) =>
        notification.GetType().GetProperty("Return")?.GetValue(notification) as Return;

    private static Invoice? ExtractInvoice(MerchelloNotification notification)
    {
        var type = notification.GetType();
        if (type.GetProperty("Invoice")?.GetValue(notification) is Invoice direct)
        {
            return direct;
        }

        foreach (var propName in new[] { "Order", "Payment", "OriginalPayment" })
        {
            var nested = type.GetProperty(propName)?.GetValue(notification);
            if (nested?.GetType().GetProperty("Invoice")?.GetValue(nested) is Invoice nestedInvoice)
            {
                return nestedInvoice;
            }
        }

        return null;
    }

    private string ResolveCurrencySymbol(string currencyCode, string? explicitSymbol)
    {
        if (!string.IsNullOrWhiteSpace(explicitSymbol))
        {
            return explicitSymbol;
        }

        return currencyService?.GetCurrency(currencyCode).Symbol ?? "$";
    }

    private string FormatMoney(decimal amount, string currencyCode, string symbol)
    {
        if (currencyService != null)
        {
            var decimals = currencyService.GetDecimalPlaces(currencyCode);
            return currencyService.FormatWithSymbol(amount, symbol, decimals);
        }

        return $"{symbol}{amount:0.00}";
    }

    private static string FormatPlatformLabel(string? platform) =>
        (platform ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "website" => "Website",
            "instagram" => "Instagram",
            "facebook" => "Facebook",
            "x" or "twitter" => "X",
            "linkedin" => "LinkedIn",
            "youtube" => "YouTube",
            "tiktok" => "TikTok",
            "pinterest" => "Pinterest",
            var other when other.Length > 0 => char.ToUpperInvariant(other[0]) + other[1..],
            _ => string.Empty
        };

    private static string EncodeMultiline(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        return string.Join("<br/>", lines.Select(HtmlEncode));
    }

    private static string HtmlEncode(string? value) =>
        string.IsNullOrEmpty(value) ? string.Empty : WebUtility.HtmlEncode(value);
}
