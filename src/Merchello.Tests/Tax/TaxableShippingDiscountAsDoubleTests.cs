using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Tax;

public class TaxableShippingDiscountAsDoubleTests
{
    /// <summary>
    /// .NET 11 turns the double 1.135 into 1.135000000000000008…, so 10 - 1.135 would round to 8.86 instead of 8.87.
    /// </summary>
    [Fact]
    public void A_taxable_discount_kept_as_a_double_does_not_change_the_cent()
    {
        var discount = new LineItem
        {
            Id = Guid.NewGuid(),
            LineItemType = LineItemType.Discount,
            Amount = -2m,
            Quantity = 1,
            ExtendedData = new Dictionary<string, object>
            {
                [Constants.ExtendedDataKeys.DiscountCategory] = nameof(DiscountCategory.FreeShipping),
                [LineItemTaxCalculationExtensions.TaxableShippingDiscountAmountExtendedDataKey] = 1.135d
            }
        };

        var taxable = LineItemTaxCalculationExtensions.CalculateNetTaxableShipping(
            [discount],
            shippingTotal: 20m,
            taxableShippingTotal: 10m,
            new CurrencyService(Options.Create(new MerchelloSettings())),
            "USD");

        taxable.ShouldBe(8.87m);
    }
}
