using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Widgets.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewEngines;

namespace Merchello.Widgets.ViewComponents;

/// <summary>
/// Renders a tax-aware (gross/net), multi-currency formatted product price with optional compare-at price and VAT note.
/// Override at <c>~/Views/Shared/Merchello/Widgets/Price.cshtml</c>.
/// </summary>
[ViewComponent(Name = "MerchelloPrice")]
public class MerchelloPriceViewComponent(
    IStorefrontContextService storefrontContext,
    ITaxService taxService,
    ICurrencyService currencyService,
    ICompositeViewEngine? viewEngine = null,
    IStoreContext? storeContext = null,
    IPriceResolutionService? priceResolutionService = null,
    ICheckoutMemberService? checkoutMemberService = null,
    ICustomerSegmentService? customerSegmentService = null,
    ICustomerService? customerService = null) : MerchelloWidgetViewComponentBase(viewEngine, storeContext)
{
    public async Task<IViewComponentResult> InvokeAsync(
        Product product,
        StorefrontDisplayContext? displayContext = null,
        bool showCompareAt = true,
        bool showTaxNote = true,
        string? cssClass = null,
        string? viewName = null)
    {
        ArgumentNullException.ThrowIfNull(product);

        var ct = RequestAborted;
        var resolvedContext = displayContext ?? await storefrontContext.GetDisplayContextAsync(ct);
        var memberContext = priceResolutionService != null
            ? await StorefrontWidgetPriceResolver.ResolveMemberContextAsync(
                checkoutMemberService,
                customerSegmentService,
                customerService,
                ct)
            : null;

        var displayPrice = await StorefrontWidgetPriceResolver.ResolveDisplayPriceAsync(
            product,
            resolvedContext,
            taxService,
            currencyService,
            priceResolutionService,
            memberContext,
            ct: ct);

        var formattedPrice = currencyService.FormatWithSymbol(
            displayPrice.Amount,
            displayPrice.CurrencySymbol,
            displayPrice.DecimalPlaces);

        var formattedCompareAt = displayPrice.CompareAtAmount.HasValue
            ? currencyService.FormatWithSymbol(
                displayPrice.CompareAtAmount.Value,
                displayPrice.CurrencySymbol,
                displayPrice.DecimalPlaces)
            : null;

        var model = new MerchelloPriceViewModel
        {
            DisplayPrice = displayPrice,
            FormattedPrice = formattedPrice,
            FormattedCompareAtPrice = formattedCompareAt,
            ShowCompareAt = showCompareAt,
            ShowTaxNote = showTaxNote,
            CssClass = cssClass
        };

        return View(ResolveWidgetViewPath("Price", viewName), model);
    }
}
