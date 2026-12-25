using Merchello.Core.Products.Extensions;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace Merchello.Site.Shared.Components.PriceRangeSlider;

public class PriceRangeSliderViewComponent(IStorefrontContextService storefrontContext) : ViewComponent
{
    public async Task<IViewComponentResult> InvokeAsync(
        decimal rangeMin,
        decimal rangeMax,
        decimal? selectedMin,
        decimal? selectedMax,
        decimal taxRate = 0m,
        bool hasMixedTaxRates = false,
        StorefrontDisplayContext? displayContext = null,
        decimal? homeTaxRate = null)
    {
        var resolvedContext = displayContext ?? await storefrontContext.GetDisplayContextAsync();

        // Normalize bounds to whole units so the max thumb is always reachable with integer steps
        var normalizedMin = Math.Floor(rangeMin);
        var normalizedMax = Math.Ceiling(rangeMax);
        var span = normalizedMax - normalizedMin;

        var step = span switch
        {
            <= 0 => 1m,
            <= 2 => 0.5m,
            _ => 1m
        };

        var includesTax = resolvedContext.DisplayPricesIncTax && !hasMixedTaxRates && taxRate > 0;
        var displayMultiplier = resolvedContext.GetCatalogPriceDisplayMultiplier(taxRate, hasMixedTaxRates, homeTaxRate);

        var displayRangeMin = Math.Round(normalizedMin * displayMultiplier, resolvedContext.DecimalPlaces, MidpointRounding.AwayFromZero);
        var displayRangeMax = Math.Round(normalizedMax * displayMultiplier, resolvedContext.DecimalPlaces, MidpointRounding.AwayFromZero);
        var displaySelectedMin = selectedMin.HasValue
            ? Math.Round(selectedMin.Value * displayMultiplier, resolvedContext.DecimalPlaces, MidpointRounding.AwayFromZero)
            : (decimal?)null;
        var displaySelectedMax = selectedMax.HasValue
            ? Math.Round(selectedMax.Value * displayMultiplier, resolvedContext.DecimalPlaces, MidpointRounding.AwayFromZero)
            : (decimal?)null;

        var model = new PriceRangeSliderViewModel
        {
            RangeMin = normalizedMin,
            RangeMax = normalizedMax,
            SelectedMin = selectedMin,
            SelectedMax = selectedMax,
            DisplayRangeMin = displayRangeMin,
            DisplayRangeMax = displayRangeMax,
            DisplaySelectedMin = displaySelectedMin,
            DisplaySelectedMax = displaySelectedMax,
            DisplayMultiplier = displayMultiplier,
            Step = step,
            CurrencyCode = resolvedContext.CurrencyCode,
            CurrencySymbol = resolvedContext.CurrencySymbol,
            DecimalPlaces = resolvedContext.DecimalPlaces,
            IncludesTax = includesTax,
            TaxRate = taxRate,
            HasMixedTaxRates = resolvedContext.DisplayPricesIncTax && hasMixedTaxRates
        };

        return View(model);
    }
}
