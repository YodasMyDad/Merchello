using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Email;
using Merchello.Core.Email.Helpers;
using Merchello.Core.Email.Models;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Base;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Upsells.Extensions;
using Merchello.Core.Upsells.Models;
using Microsoft.AspNetCore.Html;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Media;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Services;

namespace Merchello.Email.Services;

/// <summary>
/// MJML helper implementation that outputs MJML markup for responsive emails.
/// All methods return IHtmlContent containing raw MJML tags.
/// </summary>
public class MjmlHelper : IMjmlHelper
{
    private readonly IHtmlHelper _html;
    private readonly EmailThemeSettings _theme;
    private readonly ICurrencyService? _currencyService;
    private readonly IPaymentService? _paymentService;
    private readonly IMediaService? _mediaService;
    private readonly MediaUrlGeneratorCollection? _mediaUrlGenerators;
    private readonly string _defaultCurrencyCode;
    private readonly string _defaultCurrencySymbol;
    private readonly string? _websiteUrl;

    internal const string RuntimeSettingsItemKey = "Merchello.Email.RuntimeSettings";

    public MjmlHelper(IHtmlHelper html)
    {
        _html = html;

        var services = html.ViewContext.HttpContext.RequestServices;
        _currencyService = services.GetService<ICurrencyService>();
        _paymentService = services.GetService<IPaymentService>();
        _mediaService = services.GetService<IMediaService>();
        _mediaUrlGenerators = services.GetService<MediaUrlGeneratorCollection>();

        var fallbackMerchello = services.GetService<IOptions<MerchelloSettings>>()?.Value;
        _defaultCurrencyCode = fallbackMerchello?.StoreCurrencyCode ?? "USD";
        _defaultCurrencySymbol = fallbackMerchello?.CurrencySymbol ?? "$";
        _websiteUrl = fallbackMerchello?.Store.WebsiteUrl;

        // Use the settings that were read for this email. Appsettings only count when no settings service is registered.
        MerchelloStoreRuntimeSettings? runtime = null;
        if (html.ViewContext.HttpContext.Items.TryGetValue(RuntimeSettingsItemKey, out var preloaded) &&
            preloaded is MerchelloStoreRuntimeSettings preloadedSettings)
        {
            runtime = preloadedSettings;
        }
        else if (services.GetService<IMerchelloStoreSettingsService>() is { } storeSettingsService)
        {
            runtime = storeSettingsService.GetCachedOrReadRuntimeSettings();
        }

        if (runtime != null)
        {
            _theme = runtime.Email.Theme;
            if (!string.IsNullOrWhiteSpace(runtime.Merchello.StoreCurrencyCode))
            {
                _defaultCurrencyCode = runtime.Merchello.StoreCurrencyCode;
            }
            if (!string.IsNullOrWhiteSpace(runtime.Merchello.CurrencySymbol))
            {
                _defaultCurrencySymbol = runtime.Merchello.CurrencySymbol;
            }
            if (!string.IsNullOrWhiteSpace(runtime.Merchello.Store.WebsiteUrl))
            {
                _websiteUrl = runtime.Merchello.Store.WebsiteUrl;
            }
            return;
        }

        var settings = services.GetService<IOptions<EmailSettings>>();
        _theme = settings?.Value.Theme ?? new EmailThemeSettings();
    }

    public IHtmlContent EmailStart(string title, string? preview = null) =>
        EmailStart(title, preview, culture: null);

    public IHtmlContent EmailStart(string title, string? preview, string? culture)
    {
        var resolvedCulture = ResolveCultureInfo(culture);
        var lang = !string.IsNullOrWhiteSpace(resolvedCulture.Name) ? resolvedCulture.Name : "en";
        var dir = resolvedCulture.TextInfo.IsRightToLeft ? "rtl" : "ltr";
        var buttonTextColor = EmailColorContrastHelper.GetContrastingTextColor(_theme.PrimaryColor);

        var sb = new StringBuilder();
        sb.AppendLine($"<mjml lang=\"{HtmlEncode(lang)}\" dir=\"{dir}\">");
        sb.AppendLine("  <mj-head>");
        sb.AppendLine($"    <mj-title>{HtmlEncode(title)}</mj-title>");
        if (!string.IsNullOrEmpty(preview))
        {
            sb.AppendLine($"    <mj-preview>{HtmlEncode(preview)}</mj-preview>");
        }
        sb.AppendLine("    <mj-attributes>");
        sb.AppendLine($"      <mj-all font-family=\"{HtmlEncode(_theme.FontFamily)}\" />");
        sb.AppendLine($"      <mj-text font-size=\"14px\" color=\"{HtmlEncode(_theme.TextColor)}\" line-height=\"1.6\" />");
        sb.AppendLine($"      <mj-section background-color=\"{HtmlEncode(_theme.ContentBackgroundColor)}\" padding=\"20px\" />");
        sb.AppendLine($"      <mj-button background-color=\"{HtmlEncode(_theme.PrimaryColor)}\" color=\"{HtmlEncode(buttonTextColor)}\" border-radius=\"4px\" />");
        sb.AppendLine("    </mj-attributes>");
        sb.AppendLine("  </mj-head>");
        sb.AppendLine($"  <mj-body background-color=\"{HtmlEncode(_theme.BackgroundColor)}\">");

        return new HtmlString(sb.ToString());
    }

    public IHtmlContent EmailEnd()
    {
        return new HtmlString("  </mj-body>\n</mjml>");
    }

    public IHtmlContent Header(EmailStoreContext store)
    {
        var headerBg = !string.IsNullOrWhiteSpace(store.HeaderBackgroundColor)
            ? store.HeaderBackgroundColor
            : _theme.PrimaryColor;
        var logoWidth = Math.Clamp(store.LogoMaxWidth > 0 ? store.LogoMaxWidth : 150, 40, 400);

        var sb = new StringBuilder();
        sb.AppendLine($"<mj-section background-color=\"{HtmlEncode(headerBg)}\" padding=\"20px\">");
        sb.AppendLine("  <mj-column>");

        var resolvedLogoUrl = ResolveSafeEmailUrl(store.LogoUrl, store.WebsiteUrl);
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

        return new HtmlString(sb.ToString());
    }

    public IHtmlContent Footer(EmailStoreContext store) => Footer(store, null, null);

    public IHtmlContent Footer(EmailStoreContext store, string? unsubscribeUrl) => Footer(store, unsubscribeUrl, null);

    public IHtmlContent Footer(EmailStoreContext store, string? unsubscribeUrl, string? unsubscribePrompt)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"<mj-section background-color=\"{HtmlEncode(_theme.BackgroundColor)}\" padding=\"20px\">");
        sb.AppendLine("  <mj-column>");
        sb.AppendLine($"    <mj-divider border-color=\"#dddddd\" />");

        // Store-wide default email footer copy
        if (!string.IsNullOrWhiteSpace(store.FooterText))
        {
            var footerLines = store.FooterText
                .Replace("\r\n", "\n")
                .Replace('\r', '\n')
                .Split('\n')
                .Select(HtmlEncode);
            sb.AppendLine($"    <mj-text align=\"center\" color=\"{HtmlEncode(_theme.SecondaryTextColor)}\" font-size=\"12px\">");
            sb.AppendLine($"      {string.Join("<br/>", footerLines)}");
            sb.AppendLine("    </mj-text>");
        }

        // Social links
        var validSocialLinks = (store.SocialLinks ?? [])
            .Select(link => (
                Label: !string.IsNullOrWhiteSpace(link.Label) ? link.Label.Trim() : FormatSocialPlatformLabel(link.Platform),
                SafeUrl: ResolveSafeEmailUrl(link.Url, store.WebsiteUrl)))
            .Where(x => !string.IsNullOrWhiteSpace(x.Label) && !string.IsNullOrWhiteSpace(x.SafeUrl))
            .ToList();
        if (validSocialLinks.Count > 0)
        {
            var linksHtml = string.Join(
                " &nbsp;&middot;&nbsp; ",
                validSocialLinks.Select(x =>
                    $"<a href=\"{HtmlEncode(x.SafeUrl!)}\" style=\"color: {HtmlEncode(_theme.PrimaryColor)}; text-decoration: none; font-weight: 500;\">{HtmlEncode(x.Label)}</a>"));
            sb.AppendLine($"    <mj-text align=\"center\" color=\"{HtmlEncode(_theme.SecondaryTextColor)}\" font-size=\"12px\" padding-bottom=\"6px\">");
            sb.AppendLine($"      {linksHtml}");
            sb.AppendLine("    </mj-text>");
        }

        // Store info
        sb.AppendLine($"    <mj-text align=\"center\" color=\"{HtmlEncode(_theme.SecondaryTextColor)}\" font-size=\"12px\">");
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

        // Contact info
        if (!string.IsNullOrEmpty(store.Email) || !string.IsNullOrEmpty(store.Phone))
        {
            sb.AppendLine($"    <mj-text align=\"center\" color=\"{HtmlEncode(_theme.SecondaryTextColor)}\" font-size=\"12px\">");
            if (!string.IsNullOrEmpty(store.Email))
            {
                sb.AppendLine($"      Email: <a href=\"mailto:{HtmlEncode(store.Email)}\" style=\"color: {HtmlEncode(_theme.PrimaryColor)};\">{HtmlEncode(store.Email)}</a>");
            }
            if (!string.IsNullOrEmpty(store.Phone))
            {
                sb.AppendLine($"      {(!string.IsNullOrEmpty(store.Email) ? " | " : "")}Phone: {HtmlEncode(store.Phone)}");
            }
            sb.AppendLine("    </mj-text>");
        }

        // Unsubscribe link (for abandoned cart / waitlist / review / marketing emails)
        var safeUnsubscribeUrl = ResolveSafeEmailUrl(unsubscribeUrl, store.WebsiteUrl);
        if (!string.IsNullOrEmpty(safeUnsubscribeUrl))
        {
            var promptText = !string.IsNullOrWhiteSpace(unsubscribePrompt)
                ? unsubscribePrompt.Trim()
                : "Don't want cart reminder emails?";
            sb.AppendLine($"    <mj-text align=\"center\" color=\"{HtmlEncode(_theme.SecondaryTextColor)}\" font-size=\"11px\" padding-top=\"8px\">");
            sb.AppendLine($"      {HtmlEncode(promptText)} <a href=\"{HtmlEncode(safeUnsubscribeUrl)}\" style=\"color: {HtmlEncode(_theme.SecondaryTextColor)}; text-decoration: underline;\">Unsubscribe</a>");
            sb.AppendLine("    </mj-text>");
        }

        sb.AppendLine("  </mj-column>");
        sb.AppendLine("</mj-section>");

        return new HtmlString(sb.ToString());
    }

    public IHtmlContent Button(string text, string url, string? backgroundColor = null)
    {
        var safeUrl = ResolveSafeEmailUrl(url);
        if (string.IsNullOrEmpty(safeUrl))
        {
            return HtmlString.Empty;
        }

        var bg = backgroundColor ?? _theme.PrimaryColor;
        var textColor = EmailColorContrastHelper.GetContrastingTextColor(bg);
        return new HtmlString($"<mj-button href=\"{HtmlEncode(safeUrl)}\" background-color=\"{HtmlEncode(bg)}\" color=\"{HtmlEncode(textColor)}\">{HtmlEncode(text)}</mj-button>");
    }

    public IHtmlContent Text(string content, bool bold = false, string? fontSize = null)
    {
        var sb = new StringBuilder();
        sb.Append("<mj-text");
        if (bold) sb.Append(" font-weight=\"bold\"");
        if (!string.IsNullOrEmpty(fontSize)) sb.Append($" font-size=\"{HtmlEncode(fontSize)}\"");
        sb.Append(">");
        sb.Append(HtmlEncode(content));
        sb.Append("</mj-text>");
        return new HtmlString(sb.ToString());
    }

    public IHtmlContent Heading(string text, int level = 1)
    {
        var fontSize = level switch
        {
            1 => "24px",
            2 => "20px",
            3 => "18px",
            _ => "16px"
        };
        return new HtmlString($"<mj-text font-size=\"{fontSize}\" font-weight=\"bold\">{HtmlEncode(text)}</mj-text>");
    }

    public IHtmlContent Divider()
    {
        return new HtmlString("<mj-divider border-color=\"#dddddd\" />");
    }

    public IHtmlContent Spacer(int height = 20)
    {
        return new HtmlString($"<mj-spacer height=\"{height}px\" />");
    }

    public IHtmlContent OrderSummary(Invoice invoice)
    {
        var currencyCode = !string.IsNullOrWhiteSpace(invoice.CurrencyCode)
            ? invoice.CurrencyCode.Trim().ToUpperInvariant()
            : _defaultCurrencyCode;
        var currencySymbol = ResolveCurrencySymbol(currencyCode, invoice.CurrencySymbol);
        var sb = new StringBuilder();

        sb.AppendLine("<mj-section padding=\"10px 20px\">");
        sb.AppendLine("  <mj-column>");
        sb.AppendLine("    <mj-text font-size=\"18px\" font-weight=\"bold\">Order Summary</mj-text>");
        sb.AppendLine("  </mj-column>");
        sb.AppendLine("</mj-section>");

        // Line items table - gather all line items from all orders
        var allLineItems = invoice.Orders?
            .SelectMany(o => o.LineItems ?? Enumerable.Empty<LineItem>())
            .Where(li => li.LineItemType == LineItemType.Product
                      || li.LineItemType == LineItemType.Custom
                      || li.LineItemType == LineItemType.GiftCard
                      || li.LineItemType == LineItemType.Addon)
            .ToList() ?? [];
        var parentLineItems = allLineItems
            .Where(li => li.LineItemType == LineItemType.Product
                      || li.LineItemType == LineItemType.Custom
                      || li.LineItemType == LineItemType.GiftCard)
            .ToList();

        var invoiceCulture = LineItemDisplayExtensions.ResolveCultureOrInvariant(invoice.Culture);
        var prices = ShownLinePrices.For(invoice, _currencyService, currencyCode);

        if (parentLineItems.Count > 0)
        {
            sb.AppendLine("<mj-section padding=\"0 20px\">");
            sb.AppendLine("  <mj-column>");
            sb.AppendLine("    <mj-table>");
            sb.AppendLine("      <tr style=\"border-bottom: 1px solid #ecedee;\">");
            sb.AppendLine("        <th style=\"padding: 10px 0; text-align: left;\">Item</th>");
            sb.AppendLine("        <th style=\"padding: 10px 0; text-align: center;\">Qty</th>");
            sb.AppendLine("        <th style=\"padding: 10px 0; text-align: right;\">Price</th>");
            sb.AppendLine("      </tr>");

            foreach (var item in parentLineItems)
            {
                var itemAddons = allLineItems
                    .Where(li => li.IsAddonLinkedToParent(item))
                    .ToList();

                var itemTotal = prices.LineTotal(item);
                var addonTotal = itemAddons.Sum(prices.LineTotal);
                var displayLineTotal = itemTotal + addonTotal;
                var displayName = item.GetProductRootName();
                if (string.IsNullOrWhiteSpace(displayName))
                {
                    displayName = item.Name ?? item.Sku;
                }

                var options = item.GetSelectedOptions();
                var customProperties = item.GetCustomProperties();
                var backorderNote = item.GetBackorderOrPreOrderNote(invoiceCulture);

                sb.AppendLine("      <tr style=\"border-bottom: 1px solid #ecedee;\">");
                sb.AppendLine("        <td style=\"padding: 10px 0;\">");
                sb.AppendLine($"          <div style=\"font-weight: 500;\">{HtmlEncode(displayName)}</div>");
                if (options.Count > 0)
                {
                    sb.AppendLine($"          <div style=\"font-size: 13px; color: #666;\">{HtmlEncode(options.FormatOptionsCommaSeparated())}</div>");
                }
                if (customProperties.Count > 0)
                {
                    foreach (var prop in customProperties)
                    {
                        var propLabel = FormatCustomPropertyKey(prop.Key);
                        var propVal = FormatCustomPropertyValue(prop.Value);
                        if (!string.IsNullOrWhiteSpace(propLabel) && !string.IsNullOrWhiteSpace(propVal))
                        {
                            sb.AppendLine($"          <div style=\"font-size: 12px; color: #666; margin-top: 2px;\">{HtmlEncode(propLabel)}: {HtmlEncode(propVal)}</div>");
                        }
                    }
                }
                if (!string.IsNullOrWhiteSpace(backorderNote))
                {
                    sb.AppendLine($"          <div style=\"font-size: 12px; color: #8a6500; font-weight: 600; margin-top: 3px;\">{HtmlEncode(backorderNote)}</div>");
                }
                foreach (var addon in itemAddons)
                {
                    var addonName = string.IsNullOrWhiteSpace(addon.Name) ? addon.Sku : addon.Name;
                    var addonAmountPrefix = addon.Amount >= 0 ? "+" : "-";
                    var addonAmount = Math.Abs(prices.UnitPrice(addon));
                    sb.AppendLine(
                        $"          <div style=\"font-size: 12px; color: #666; margin-top: 3px;\">{HtmlEncode(addonName)} ({addonAmountPrefix}{HtmlEncode(FormatCurrency(addonAmount, currencyCode, currencySymbol))})</div>");
                }
                sb.AppendLine("        </td>");
                sb.AppendLine($"        <td style=\"padding: 10px 0; text-align: center;\">{item.Quantity}</td>");
                sb.AppendLine($"        <td style=\"padding: 10px 0; text-align: right;\">{HtmlEncode(FormatCurrency(displayLineTotal, currencyCode, currencySymbol))}</td>");
                sb.AppendLine("      </tr>");
            }

            sb.AppendLine("    </mj-table>");
            sb.AppendLine("  </mj-column>");
            sb.AppendLine("</mj-section>");
        }

        var charges = ShownInvoiceCharges.For(invoice, prices, _currencyService);
        var shippingTotal = charges.Shipping;

        // Totals
        sb.AppendLine("<mj-section padding=\"10px 20px\">");
        sb.AppendLine("  <mj-column>");
        sb.AppendLine("    <mj-table>");

        sb.AppendLine("      <tr>");
        sb.AppendLine($"        <td style=\"padding: 5px 0;\">Subtotal</td>");
        sb.AppendLine($"        <td style=\"padding: 5px 0; text-align: right;\">{HtmlEncode(FormatCurrency(prices.SubTotal, currencyCode, currencySymbol))}</td>");
        sb.AppendLine("      </tr>");

        if (invoice.Tax > 0)
        {
            var taxLabel = invoice.PricesIncludeTax ? "Tax (included)" : "Tax";
            sb.AppendLine("      <tr>");
            sb.AppendLine($"        <td style=\"padding: 5px 0;\">{taxLabel}</td>");
            sb.AppendLine($"        <td style=\"padding: 5px 0; text-align: right;\">{HtmlEncode(FormatCurrency(invoice.Tax, currencyCode, currencySymbol))}</td>");
            sb.AppendLine("      </tr>");
        }

        if (shippingTotal > 0)
        {
            sb.AppendLine("      <tr>");
            sb.AppendLine($"        <td style=\"padding: 5px 0;\">Shipping</td>");
            sb.AppendLine($"        <td style=\"padding: 5px 0; text-align: right;\">{HtmlEncode(FormatCurrency(shippingTotal, currencyCode, currencySymbol))}</td>");
            sb.AppendLine("      </tr>");
        }

        if (charges.PaymentFee > 0m)
        {
            sb.AppendLine("      <tr>");
            sb.AppendLine("        <td style=\"padding: 5px 0;\">Payment Fee</td>");
            sb.AppendLine($"        <td style=\"padding: 5px 0; text-align: right;\">{HtmlEncode(FormatCurrency(charges.PaymentFee, currencyCode, currencySymbol))}</td>");
            sb.AppendLine("      </tr>");
        }

        if (prices.Discount > 0)
        {
            sb.AppendLine("      <tr>");
            sb.AppendLine($"        <td style=\"padding: 5px 0;\">Discount</td>");
            sb.AppendLine($"        <td style=\"padding: 5px 0; text-align: right;\">-{HtmlEncode(FormatCurrency(prices.Discount, currencyCode, currencySymbol))}</td>");
            sb.AppendLine("      </tr>");
        }

        if (charges.AdjustmentsAfterTax != 0m)
        {
            sb.AppendLine("      <tr>");
            sb.AppendLine("        <td style=\"padding: 5px 0;\">Adjustments</td>");
            sb.AppendLine($"        <td style=\"padding: 5px 0; text-align: right;\">{HtmlEncode(FormatCurrency(charges.AdjustmentsAfterTax, currencyCode, currencySymbol))}</td>");
            sb.AppendLine("      </tr>");
        }

        var currencyCodeSuffix = !string.IsNullOrWhiteSpace(currencyCode)
            ? $" {HtmlEncode(currencyCode)}"
            : string.Empty;

        sb.AppendLine("      <tr style=\"border-top: 2px solid #333;\">");
        sb.AppendLine($"        <td style=\"padding: 10px 0; font-weight: bold;\">Total</td>");
        sb.AppendLine($"        <td style=\"padding: 10px 0; text-align: right; font-weight: bold; font-size: 18px;\">{HtmlEncode(FormatCurrency(invoice.Total, currencyCode, currencySymbol))}{currencyCodeSuffix}</td>");
        sb.AppendLine("      </tr>");

        var shownPayments = ShownPayments.For(
            invoice, _paymentService, currencyCode, amount => FormatCurrency(amount, currencyCode, currencySymbol));
        if (shownPayments.HasRows)
        {
            foreach (var payment in shownPayments.Payments)
            {
                sb.AppendLine("      <tr>");
                sb.AppendLine($"        <td style=\"padding: 4px 0; color: #065f46;\">{HtmlEncode(payment.Label)}</td>");
                sb.AppendLine($"        <td style=\"padding: 4px 0; text-align: right; color: #065f46;\">-{HtmlEncode(payment.FormattedAmount)}</td>");
                sb.AppendLine("      </tr>");
            }

            if (shownPayments.Refunded > 0m)
            {
                sb.AppendLine("      <tr>");
                sb.AppendLine("        <td style=\"padding: 4px 0;\">Refunded</td>");
                sb.AppendLine($"        <td style=\"padding: 4px 0; text-align: right;\">{HtmlEncode(FormatCurrency(shownPayments.Refunded, currencyCode, currencySymbol))}</td>");
                sb.AppendLine("      </tr>");
            }

            if (shownPayments.AmountDue > 0m)
            {
                sb.AppendLine("      <tr style=\"border-top: 1px solid #ecedee;\">");
                sb.AppendLine("        <td style=\"padding: 8px 0; font-weight: bold;\">Remaining due</td>");
                sb.AppendLine($"        <td style=\"padding: 8px 0; text-align: right; font-weight: bold;\">{HtmlEncode(FormatCurrency(shownPayments.AmountDue, currencyCode, currencySymbol))}{currencyCodeSuffix}</td>");
                sb.AppendLine("      </tr>");
            }
        }

        sb.AppendLine("    </mj-table>");
        sb.AppendLine("  </mj-column>");
        sb.AppendLine("</mj-section>");

        return new HtmlString(sb.ToString());
    }

    public IHtmlContent AddressBlock(Address? address, string? title = null) => AddressBlock(address, title, showName: true);

    public IHtmlContent AddressBlock(Address? address, string? title, bool showName)
    {
        if (address == null)
        {
            return HtmlString.Empty;
        }

        var sb = new StringBuilder();

        if (!string.IsNullOrEmpty(title))
        {
            sb.AppendLine($"<mj-text font-weight=\"bold\" padding-bottom=\"5px\">{HtmlEncode(title)}</mj-text>");
        }

        sb.AppendLine("<mj-text padding-top=\"0\">");

        if (showName && !string.IsNullOrEmpty(address.Name))
            sb.AppendLine($"  {HtmlEncode(address.Name)}<br/>");
        if (!string.IsNullOrEmpty(address.Company))
            sb.AppendLine($"  {HtmlEncode(address.Company)}<br/>");
        if (!string.IsNullOrEmpty(address.AddressOne))
            sb.AppendLine($"  {HtmlEncode(address.AddressOne)}<br/>");
        if (!string.IsNullOrEmpty(address.AddressTwo))
            sb.AppendLine($"  {HtmlEncode(address.AddressTwo)}<br/>");

        var cityState = new List<string>();
        if (!string.IsNullOrEmpty(address.TownCity)) cityState.Add(address.TownCity);
        if (!string.IsNullOrEmpty(address.CountyState?.Name)) cityState.Add(address.CountyState.Name);
        if (cityState.Count > 0)
            sb.AppendLine($"  {HtmlEncode(string.Join(", ", cityState))}<br/>");
        if (!string.IsNullOrEmpty(address.PostalCode))
            sb.AppendLine($"  {HtmlEncode(address.PostalCode)}<br/>");
        if (!string.IsNullOrEmpty(address.Country))
            sb.AppendLine($"  {HtmlEncode(address.Country)}");

        sb.AppendLine("</mj-text>");

        return new HtmlString(sb.ToString());
    }

    public IHtmlContent LineItemsTable(IEnumerable<LineItem> items, string? currencySymbol = null) =>
        LineItemsTable(items, _defaultCurrencyCode, currencySymbol, hidePrices: false, culture: null);

    public IHtmlContent LineItemsTable(IEnumerable<LineItem> items, string? currencyCode, string? currencySymbol) =>
        LineItemsTable(items, currencyCode, currencySymbol, hidePrices: false, culture: null);

    public IHtmlContent LineItemsTable(
        IEnumerable<LineItem> items,
        string? currencyCode,
        string? currencySymbol,
        bool hidePrices,
        string? culture = null) =>
        LineItemsTable(items, invoice: null, currencyCode, currencySymbol, hidePrices, culture);

    public IHtmlContent InvoiceLineItemsTable(
        IEnumerable<LineItem> items,
        Invoice? invoice,
        bool hidePrices = false,
        string? culture = null) =>
        LineItemsTable(items, invoice, invoice?.CurrencyCode, invoice?.CurrencySymbol, hidePrices, culture);

    private IHtmlContent LineItemsTable(
        IEnumerable<LineItem> items,
        Invoice? invoice,
        string? currencyCode,
        string? currencySymbol,
        bool hidePrices,
        string? culture)
    {
        var effectiveCurrencyCode = !string.IsNullOrWhiteSpace(currencyCode)
            ? currencyCode.Trim().ToUpperInvariant()
            : _defaultCurrencyCode;
        var symbol = ResolveCurrencySymbol(effectiveCurrencyCode, currencySymbol);
        var effectiveCulture = !string.IsNullOrWhiteSpace(culture)
            ? LineItemDisplayExtensions.ResolveCultureOrInvariant(culture)
            : CultureInfo.CurrentUICulture;
        var sb = new StringBuilder();
        var allLineItems = items
            .Where(li => li.LineItemType == LineItemType.Product
                      || li.LineItemType == LineItemType.Custom
                      || li.LineItemType == LineItemType.GiftCard
                      || li.LineItemType == LineItemType.Addon)
            .ToList();
        var parentLineItems = allLineItems
            .Where(li => li.LineItemType == LineItemType.Product
                      || li.LineItemType == LineItemType.Custom
                      || li.LineItemType == LineItemType.GiftCard)
            .ToList();

        var prices = invoice == null ? null : ShownLinePrices.For(invoice, _currencyService, effectiveCurrencyCode, allLineItems);
        decimal LineTotal(LineItem item) => prices?.LineTotal(item) ?? item.Amount * item.Quantity;

        sb.AppendLine("<mj-table>");
        sb.AppendLine("  <tr style=\"border-bottom: 1px solid #ecedee;\">");
        sb.AppendLine("    <th style=\"padding: 10px 0; text-align: left;\">Item</th>");
        sb.AppendLine("    <th style=\"padding: 10px 0; text-align: center;\">Qty</th>");
        if (!hidePrices)
        {
            sb.AppendLine("    <th style=\"padding: 10px 0; text-align: right;\">Price</th>");
        }
        sb.AppendLine("  </tr>");

        foreach (var item in parentLineItems)
        {
            var itemAddons = allLineItems
                .Where(li => li.IsAddonLinkedToParent(item))
                .ToList();

            var itemTotal = LineTotal(item);
            var addonTotal = itemAddons.Sum(LineTotal);
            var displayLineTotal = itemTotal + addonTotal;
            var displayName = item.GetProductRootName();
            if (string.IsNullOrWhiteSpace(displayName))
            {
                displayName = item.Name ?? item.Sku;
            }

            var options = item.GetSelectedOptions();
            var customProperties = item.GetCustomProperties();
            var backorderNote = item.GetBackorderOrPreOrderNote(effectiveCulture);

            sb.AppendLine("  <tr style=\"border-bottom: 1px solid #ecedee;\">");
            sb.AppendLine("    <td style=\"padding: 10px 0;\">");
            sb.AppendLine($"      <div style=\"font-weight: 500;\">{HtmlEncode(displayName)}</div>");
            if (options.Count > 0)
            {
                sb.AppendLine($"      <div style=\"font-size: 13px; color: #666;\">{HtmlEncode(options.FormatOptionsCommaSeparated())}</div>");
            }
            if (customProperties.Count > 0)
            {
                foreach (var prop in customProperties)
                {
                    var propLabel = FormatCustomPropertyKey(prop.Key);
                    var propVal = FormatCustomPropertyValue(prop.Value);
                    if (!string.IsNullOrWhiteSpace(propLabel) && !string.IsNullOrWhiteSpace(propVal))
                    {
                        sb.AppendLine($"      <div style=\"font-size: 12px; color: #666; margin-top: 2px;\">{HtmlEncode(propLabel)}: {HtmlEncode(propVal)}</div>");
                    }
                }
            }
            if (!string.IsNullOrWhiteSpace(backorderNote))
            {
                sb.AppendLine($"      <div style=\"font-size: 12px; color: #8a6500; font-weight: 600; margin-top: 3px;\">{HtmlEncode(backorderNote)}</div>");
            }
            foreach (var addon in itemAddons)
            {
                var addonName = string.IsNullOrWhiteSpace(addon.Name) ? addon.Sku : addon.Name;
                if (hidePrices)
                {
                    sb.AppendLine($"      <div style=\"font-size: 12px; color: #666; margin-top: 3px;\">{HtmlEncode(addonName)}</div>");
                }
                else
                {
                    var addonAmountPrefix = addon.Amount >= 0 ? "+" : "-";
                    var addonAmount = Math.Abs(prices?.UnitPrice(addon) ?? addon.Amount);
                    sb.AppendLine(
                        $"      <div style=\"font-size: 12px; color: #666; margin-top: 3px;\">{HtmlEncode(addonName)} ({addonAmountPrefix}{HtmlEncode(FormatCurrency(addonAmount, effectiveCurrencyCode, symbol))})</div>");
                }
            }
            sb.AppendLine("    </td>");
            sb.AppendLine($"    <td style=\"padding: 10px 0; text-align: center;\">{item.Quantity}</td>");
            if (!hidePrices)
            {
                sb.AppendLine($"    <td style=\"padding: 10px 0; text-align: right;\">{HtmlEncode(FormatCurrency(displayLineTotal, effectiveCurrencyCode, symbol))}</td>");
            }
            sb.AppendLine("  </tr>");
        }

        sb.AppendLine("</mj-table>");

        return new HtmlString(sb.ToString());
    }

    public IHtmlContent AbandonedCartItems(IEnumerable<AbandonedCheckoutLineItemSnapshot>? items) =>
        AbandonedCartItems(items, totalRows: null);

    public IHtmlContent AbandonedCartItems(
        IEnumerable<AbandonedCheckoutLineItemSnapshot>? items,
        IEnumerable<AbandonedCartTotalRow>? totalRows)
    {
        var itemList = items?.ToList();
        if (itemList is not { Count: > 0 })
        {
            return HtmlString.Empty;
        }

        var sb = new StringBuilder();
        sb.AppendLine("<mj-section padding=\"0 20px\">");
        sb.AppendLine("  <mj-column>");
        sb.AppendLine("    <mj-table>");
        sb.AppendLine("      <tr style=\"border-bottom: 1px solid #ecedee;\">");
        sb.AppendLine("        <th style=\"padding: 10px 0; text-align: left;\">Item</th>");
        sb.AppendLine("        <th style=\"padding: 10px 0; text-align: center;\">Qty</th>");
        sb.AppendLine("        <th style=\"padding: 10px 0; text-align: right;\">Price</th>");
        sb.AppendLine("      </tr>");

        foreach (var item in itemList)
        {
            var title = !string.IsNullOrWhiteSpace(item.ProductRootName)
                ? item.ProductRootName
                : (!string.IsNullOrWhiteSpace(item.Name) ? item.Name : item.Sku);
            var safeImageUrl = ResolveSafeEmailUrl(item.ImageUrl);
            var priceText = !string.IsNullOrWhiteSpace(item.FormattedLineTotal)
                ? item.FormattedLineTotal
                : FormatCurrency(item.LineTotal, _defaultCurrencyCode, _defaultCurrencySymbol);

            sb.AppendLine("      <tr style=\"border-bottom: 1px solid #ecedee;\">");
            sb.AppendLine("        <td style=\"padding: 10px 0;\">");
            if (!string.IsNullOrEmpty(safeImageUrl))
            {
                sb.AppendLine("          <table role=\"presentation\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\"><tr>");
                sb.AppendLine($"            <td style=\"padding-right: 12px; vertical-align: top;\"><img src=\"{HtmlEncode(safeImageUrl)}\" alt=\"{HtmlEncode(title)}\" width=\"48\" style=\"display: block; border-radius: 4px; max-width: 48px; height: auto;\" /></td>");
                sb.AppendLine("            <td style=\"vertical-align: top;\">");
            }

            sb.AppendLine($"          <div style=\"font-weight: 500;\">{HtmlEncode(title)}</div>");
            if (item.SelectedOptions is { Count: > 0 })
            {
                var optionText = string.Join(", ", item.SelectedOptions
                    .Where(o => !string.IsNullOrWhiteSpace(o.ValueName))
                    .Select(o => !string.IsNullOrWhiteSpace(o.OptionName) ? $"{o.OptionName}: {o.ValueName}" : o.ValueName));
                if (!string.IsNullOrWhiteSpace(optionText))
                {
                    sb.AppendLine($"          <div style=\"font-size: 12px; color: #666;\">{HtmlEncode(optionText)}</div>");
                }
            }
            if (!string.IsNullOrWhiteSpace(item.Sku))
            {
                sb.AppendLine($"          <div style=\"font-size: 11px; color: #888;\">SKU: {HtmlEncode(item.Sku)}</div>");
            }

            if (!string.IsNullOrEmpty(safeImageUrl))
            {
                sb.AppendLine("            </td></tr></table>");
            }
            sb.AppendLine("        </td>");
            sb.AppendLine($"        <td style=\"padding: 10px 0; text-align: center;\">{item.Quantity}</td>");
            sb.AppendLine($"        <td style=\"padding: 10px 0; text-align: right;\">{HtmlEncode(priceText)}</td>");
            sb.AppendLine("      </tr>");
        }

        foreach (var row in totalRows ?? [])
        {
            sb.AppendLine("      <tr>");
            sb.AppendLine($"        <td colspan=\"2\" style=\"padding: 5px 0;\">{HtmlEncode(row.Label)}</td>");
            sb.AppendLine($"        <td style=\"padding: 5px 0; text-align: right;\">{HtmlEncode(row.FormattedAmount)}</td>");
            sb.AppendLine("      </tr>");
        }

        sb.AppendLine("    </mj-table>");
        sb.AppendLine("  </mj-column>");
        sb.AppendLine("</mj-section>");

        return new HtmlString(sb.ToString());
    }

    public IHtmlContent UpsellSuggestions(MerchelloNotification notification)
    {
        var suggestions = notification.GetUpsellSuggestions();
        if (suggestions.Count == 0)
        {
            return HtmlString.Empty;
        }

        var sb = new StringBuilder();

        foreach (var suggestion in suggestions)
        {
            var surfaceStyle = suggestion.DisplayStyles?.Email;
            var containerAttributes = BuildMjmlAttributes(surfaceStyle?.Container, includeTextColor: false);

            // Heading section
            sb.AppendLine($"<mj-section{containerAttributes}>");
            sb.AppendLine("  <mj-column>");
            sb.AppendLine(
                $"    <mj-text font-size=\"20px\" font-weight=\"bold\"{BuildMjmlTextAttributes(surfaceStyle?.Heading)}>{HtmlEncode(suggestion.Heading)}</mj-text>");
            if (!string.IsNullOrEmpty(suggestion.Message))
            {
                sb.AppendLine($"    <mj-text{BuildMjmlTextAttributes(surfaceStyle?.Message)}>{HtmlEncode(suggestion.Message)}</mj-text>");
            }
            sb.AppendLine("  </mj-column>");
            sb.AppendLine("</mj-section>");

            // Product cards (up to 3 per suggestion)
            var products = suggestion.Products.Take(3).ToList();
            if (products.Count > 0)
            {
                var columnWidth = products.Count switch
                {
                    1 => "100%",
                    2 => "50%",
                    _ => "33%"
                };

                sb.AppendLine($"<mj-section{containerAttributes}>");
                foreach (var product in products)
                {
                    sb.AppendLine($"  <mj-column width=\"{columnWidth}\"{BuildMjmlAttributes(surfaceStyle?.ProductCard, includeTextColor: false)}>");
                    var imageUrl = ResolveEmailImageUrl(product.Images);
                    if (!string.IsNullOrWhiteSpace(imageUrl))
                    {
                        sb.AppendLine($"    <mj-image src=\"{HtmlEncode(imageUrl)}\" alt=\"{HtmlEncode(product.Name)}\" width=\"150px\" />");
                    }
                    sb.AppendLine(
                        $"    <mj-text align=\"center\" font-weight=\"bold\"{BuildMjmlTextAttributes(surfaceStyle?.ProductName)}>{HtmlEncode(product.Name)}</mj-text>");
                    sb.AppendLine(
                        $"    <mj-text align=\"center\"{BuildMjmlTextAttributes(surfaceStyle?.ProductPrice)}>{HtmlEncode(product.FormattedPrice)}</mj-text>");
                    var productUrl = ResolveSafeEmailUrl(product.Url);
                    if (!string.IsNullOrWhiteSpace(productUrl))
                    {
                        var buttonBg = !string.IsNullOrWhiteSpace(surfaceStyle?.Button?.BackgroundColor)
                            ? surfaceStyle!.Button!.BackgroundColor
                            : _theme.PrimaryColor;
                        var buttonTextColor = EmailColorContrastHelper.GetContrastingTextColor(buttonBg);
                        sb.AppendLine(
                            $"    <mj-button href=\"{HtmlEncode(productUrl)}\"{BuildMjmlAttributes(surfaceStyle?.Button, _theme.PrimaryColor, buttonTextColor)}>View Product</mj-button>");
                    }
                    sb.AppendLine("  </mj-column>");
                }
                sb.AppendLine("</mj-section>");
            }
        }

        return new HtmlString(sb.ToString());
    }

    /// <summary>
    /// Builds MJML attributes valid specifically for &lt;mj-text&gt; (color and container-background-color only;
    /// mj-text does not support background-color, border, or border-radius).
    /// </summary>
    private static string BuildMjmlTextAttributes(UpsellElementStyle? style)
    {
        if (style == null)
        {
            return string.Empty;
        }

        var attributes = new List<string>();
        if (!string.IsNullOrWhiteSpace(style.TextColor))
        {
            attributes.Add($"color=\"{HtmlEncode(style.TextColor)}\"");
        }

        if (!string.IsNullOrWhiteSpace(style.BackgroundColor))
        {
            attributes.Add($"container-background-color=\"{HtmlEncode(style.BackgroundColor)}\"");
        }

        return attributes.Count == 0 ? string.Empty : $" {string.Join(" ", attributes)}";
    }

    private string? ResolveEmailImageUrl(List<string>? images)
    {
        if (images == null || images.Count == 0)
        {
            return null;
        }

        foreach (var rawImage in images)
        {
            if (string.IsNullOrWhiteSpace(rawImage)) continue;
            var candidate = rawImage.Trim();

            if (Guid.TryParse(candidate, out var mediaKey))
            {
                var mediaPath = ResolveMediaPath(mediaKey);
                var resolved = ResolveSafeEmailUrl(mediaPath);
                if (!string.IsNullOrWhiteSpace(resolved))
                {
                    return resolved;
                }
                continue;
            }

            var safeUrl = ResolveSafeEmailUrl(candidate);
            if (!string.IsNullOrWhiteSpace(safeUrl))
            {
                return safeUrl;
            }
        }

        return null;
    }

    private string? ResolveMediaPath(Guid mediaKey)
    {
        if (_mediaService == null || _mediaUrlGenerators == null)
        {
            return null;
        }

        var media = _mediaService.GetById(mediaKey);
        if (media == null)
        {
            return null;
        }

        return _mediaUrlGenerators.TryGetMediaPath(media.ContentType.Alias, media.GetValue<string>("umbracoFile"), out var mediaPath)
            ? mediaPath
            : null;
    }

    private string? ResolveSafeEmailUrl(string? url, string? fallbackWebsiteUrl = null)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var trimmed = url.Trim();

        // On Unix/Linux, Uri.TryCreate("/media/logo.png", UriKind.Absolute, ...) parses as a file:// URI.
        // Handle root-relative paths explicitly first while rejecting protocol-relative ("//...") URLs.
        if (trimmed.StartsWith('/') && !trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            var baseUrl = !string.IsNullOrWhiteSpace(_websiteUrl) ? _websiteUrl : fallbackWebsiteUrl;
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                return null;
            }

            // Umbraco media paths (/media/...) are served at the host origin root, not under store path prefixes
            // like /uk; storefront page paths keep the store's path prefix.
            var combined = trimmed.StartsWith("/media/", StringComparison.OrdinalIgnoreCase)
                ? StoreUrlHelper.TryBuildOriginRootUrl(baseUrl, trimmed)
                : StoreUrlHelper.TryBuildStorefrontUrl(baseUrl, trimmed);
            return Uri.TryCreate(combined, UriKind.Absolute, out var combinedUri) &&
                   combinedUri.Scheme is "http" or "https"
                ? combinedUri.AbsoluteUri
                : null;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var absoluteUri))
        {
            return absoluteUri.Scheme is "http" or "https" ? absoluteUri.AbsoluteUri : null;
        }

        return null;
    }

    private static string BuildMjmlAttributes(
        UpsellElementStyle? style,
        string? defaultBackgroundColor = null,
        string? defaultTextColor = null,
        bool includeTextColor = true)
    {
        var attributes = new List<string>();
        var textColor = !string.IsNullOrWhiteSpace(style?.TextColor)
            ? style!.TextColor
            : defaultTextColor;
        var backgroundColor = !string.IsNullOrWhiteSpace(style?.BackgroundColor)
            ? style!.BackgroundColor
            : defaultBackgroundColor;

        if (includeTextColor && !string.IsNullOrWhiteSpace(textColor))
        {
            attributes.Add($"color=\"{HtmlEncode(textColor)}\"");
        }

        if (!string.IsNullOrWhiteSpace(backgroundColor))
        {
            attributes.Add($"background-color=\"{HtmlEncode(backgroundColor)}\"");
        }

        var border = BuildBorderValue(style);
        if (!string.IsNullOrWhiteSpace(border))
        {
            attributes.Add($"border=\"{HtmlEncode(border)}\"");
        }

        if (style?.BorderRadius.HasValue == true)
        {
            attributes.Add($"border-radius=\"{style.BorderRadius.Value}px\"");
        }

        return attributes.Count == 0 ? string.Empty : $" {string.Join(" ", attributes)}";
    }

    private static string FormatSocialPlatformLabel(string? platform) =>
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

    private static string? BuildBorderValue(UpsellElementStyle? style)
    {
        if (style == null)
        {
            return null;
        }

        var hasBorderColor = !string.IsNullOrWhiteSpace(style.BorderColor);
        var hasBorderStyle = !string.IsNullOrWhiteSpace(style.BorderStyle);
        var hasBorderWidth = style.BorderWidth.HasValue;

        if (!hasBorderColor && !hasBorderStyle && !hasBorderWidth)
        {
            return null;
        }

        if (string.Equals(style.BorderStyle, "none", StringComparison.OrdinalIgnoreCase))
        {
            return "none";
        }

        var width = style.BorderWidth.GetValueOrDefault(1);
        var borderStyle = hasBorderStyle ? style.BorderStyle! : "solid";
        var borderColor = hasBorderColor ? style.BorderColor! : "#d1d5db";

        return $"{width}px {borderStyle} {borderColor}";
    }

    private string ResolveCurrencySymbol(string? currencyCode, string? explicitSymbol)
    {
        if (!string.IsNullOrWhiteSpace(explicitSymbol))
        {
            return explicitSymbol;
        }

        if (_currencyService != null && !string.IsNullOrWhiteSpace(currencyCode))
        {
            return _currencyService.GetCurrency(currencyCode).Symbol;
        }

        return _defaultCurrencySymbol;
    }

    private string FormatCurrency(decimal amount, string? currencyCode, string currencySymbol)
    {
        if (_currencyService != null)
        {
            var decimals = !string.IsNullOrWhiteSpace(currencyCode)
                ? _currencyService.GetDecimalPlaces(currencyCode)
                : 2;
            return _currencyService.FormatWithSymbol(amount, currencySymbol, decimals);
        }

        return $"{currencySymbol}{amount.ToString("N2", CultureInfo.InvariantCulture)}";
    }

    private static CultureInfo ResolveCultureInfo(string? culture)
    {
        if (!string.IsNullOrWhiteSpace(culture))
        {
            try
            {
                return CultureInfo.GetCultureInfo(culture.Trim());
            }
            catch (CultureNotFoundException)
            {
                // Fall through to current UI culture
            }
        }

        return CultureInfo.CurrentUICulture;
    }

    private static string FormatCustomPropertyKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return string.Empty;
        }

        var normalized = Regex.Replace(key.Trim(), @"[_-]+", " ");
        normalized = Regex.Replace(normalized, @"([a-z0-9])([A-Z])", "$1 $2");
        normalized = Regex.Replace(normalized, @"\s+", " ").Trim();
        return string.Join(' ', normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => char.ToUpperInvariant(w[0]) + (w.Length > 1 ? w[1..] : string.Empty)));
    }

    private static string FormatCustomPropertyValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim();
        if (trimmed.StartsWith("merchello-upload:", StringComparison.OrdinalIgnoreCase))
        {
            var parts = trimmed.Split(':', 3);
            if (parts.Length == 3 && !string.IsNullOrWhiteSpace(parts[2]))
            {
                var fileName = Path.GetFileName(parts[2].Trim());
                if (!string.IsNullOrWhiteSpace(fileName))
                {
                    return fileName;
                }
            }

            return "Uploaded file";
        }

        var hashMatch = Regex.Match(trimmed, @"^[0-9a-fA-F]{32}(?:\.([a-zA-Z0-9]{1,8}))?$");
        if (hashMatch.Success)
        {
            var ext = hashMatch.Groups[1].Value;
            return !string.IsNullOrWhiteSpace(ext)
                ? $"Uploaded file ({ext.ToUpperInvariant()})"
                : "Uploaded file";
        }

        return trimmed;
    }

    private static string HtmlEncode(string? value)
    {
        return HtmlEncoder.Default.Encode(value ?? string.Empty);
    }
}

