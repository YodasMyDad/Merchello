using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Models;

namespace Merchello.Testing.Builders;

/// <summary>
/// Internal test entity factory used by public Merchello.Testing fluent builders.
/// </summary>
internal static class TestEntityFactory
{
    public static MerchelloStore CreateStore() => new();
    public static Customer CreateCustomer() => new();
    public static ProductRoot CreateProductRoot() => new();
    public static Product CreateProduct() => new();
    public static TaxGroup CreateTaxGroup() => new();
    public static ProductType CreateProductType() => new();
    public static Basket CreateBasket() => new();
    public static Invoice CreateInvoice() => new();
    public static Order CreateOrder() => new();
    public static LineItem CreateLineItem() => new();
    public static Payment CreatePayment() => new();
}
