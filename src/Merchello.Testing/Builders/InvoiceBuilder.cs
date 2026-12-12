using Merchello.Core.Accounting.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Testing.Builders;

/// <summary>
/// Fluent builder for creating <see cref="Invoice"/> aggregates (with default <see cref="Order"/>,
/// <see cref="LineItem"/>s, and <see cref="Payment"/>s) in tests.
/// </summary>
public class InvoiceBuilder
{
    private readonly Invoice _invoice;
    private readonly Order _defaultOrder;

    public InvoiceBuilder()
    {
        var invoiceId = GuidExtensions.NewSequentialGuid;
        var orderId = GuidExtensions.NewSequentialGuid;

        _invoice = TestEntityFactory.CreateInvoice();
        _invoice.Id = invoiceId;
        _invoice.CustomerId = GuidExtensions.NewSequentialGuid;
        _invoice.InvoiceNumber = $"INV-{Random.Shared.Next(10000, 99999)}";
        _invoice.CurrencyCode = "USD";
        _invoice.CurrencySymbol = "$";
        _invoice.StoreCurrencyCode = "USD";
        _invoice.BillingAddress = new Address { CountryCode = "US", Email = "buyer@example.test", Name = "Alex Mercer" };
        _invoice.ShippingAddress = new Address { CountryCode = "US", Email = "buyer@example.test", Name = "Alex Mercer" };
        _invoice.Orders = [];
        _invoice.Payments = [];

        _defaultOrder = TestEntityFactory.CreateOrder();
        _defaultOrder.Id = orderId;
        _defaultOrder.InvoiceId = invoiceId;
        _defaultOrder.Invoice = _invoice;
        _defaultOrder.Status = OrderStatus.Pending;
        _defaultOrder.LineItems = [];

        _invoice.Orders.Add(_defaultOrder);
    }

    public InvoiceBuilder WithId(Guid id)
    {
        _invoice.Id = id;
        if (_invoice.Orders is { Count: > 0 } orders)
        {
            foreach (var order in orders)
            {
                order.InvoiceId = id;
                if (order.LineItems is { Count: > 0 } lineItems)
                {
                    foreach (var line in lineItems)
                    {
                        line.InvoiceId = id;
                    }
                }
            }
        }
        else
        {
            _defaultOrder.InvoiceId = id;
        }

        if (_invoice.Payments is { Count: > 0 } payments)
        {
            foreach (var payment in payments)
            {
                payment.InvoiceId = id;
            }
        }

        return this;
    }

    public InvoiceBuilder WithStoreId(Guid? storeId)
    {
        _invoice.StoreId = storeId;
        _defaultOrder.StoreId = storeId;
        return this;
    }

    public InvoiceBuilder WithInvoiceNumber(string invoiceNumber)
    {
        _invoice.InvoiceNumber = invoiceNumber;
        return this;
    }

    public InvoiceBuilder WithCustomer(Customer customer)
    {
        _invoice.CustomerId = customer.Id;
        _invoice.BillingAddress.Email = customer.Email;
        _invoice.BillingAddress.Name = $"{customer.FirstName} {customer.LastName}".Trim();
        return this;
    }

    public InvoiceBuilder WithCustomerId(Guid customerId)
    {
        _invoice.CustomerId = customerId;
        return this;
    }

    public InvoiceBuilder WithCurrency(string currencyCode, string symbol = "$")
    {
        _invoice.CurrencyCode = currencyCode.Trim().ToUpperInvariant();
        _invoice.CurrencySymbol = symbol;
        return this;
    }

    public InvoiceBuilder WithStoreCurrency(string storeCurrencyCode)
    {
        _invoice.StoreCurrencyCode = storeCurrencyCode.Trim().ToUpperInvariant();
        return this;
    }

    public InvoiceBuilder WithExchangeRate(decimal presentmentToStoreRate, string source = "test")
    {
        _invoice.PricingExchangeRate = presentmentToStoreRate;
        _invoice.PricingExchangeRateSource = source;
        _invoice.PricingExchangeRateTimestampUtc = DateTime.UtcNow;
        RecalculateTotals();
        return this;
    }

    public InvoiceBuilder WithPricesIncludeTax(bool pricesIncludeTax = true)
    {
        _invoice.PricesIncludeTax = pricesIncludeTax;
        RecalculateTotals();
        return this;
    }

    public InvoiceBuilder WithCulture(string culture)
    {
        _invoice.Culture = culture;
        return this;
    }

    public InvoiceBuilder WithBillingAddress(Address address)
    {
        _invoice.BillingAddress = address;
        return this;
    }

    public InvoiceBuilder WithShippingAddress(Address address)
    {
        _invoice.ShippingAddress = address;
        return this;
    }

    public InvoiceBuilder WithShippingCost(decimal shippingCost)
    {
        _defaultOrder.ShippingCost = shippingCost;
        RecalculateTotals();
        return this;
    }

    public InvoiceBuilder AddLineItem(string name, decimal unitAmount, int quantity = 1, string? sku = null, decimal taxRate = 0m, Guid? productId = null)
    {
        var line = TestEntityFactory.CreateLineItem();
        line.Id = GuidExtensions.NewSequentialGuid;
        line.InvoiceId = _invoice.Id;
        line.OrderId = _defaultOrder.Id;
        line.ProductId = productId;
        line.Name = name;
        line.Sku = sku ?? $"SKU-{(_defaultOrder.LineItems?.Count ?? 0) + 1}";
        line.Quantity = quantity;
        line.Amount = unitAmount;
        line.LineItemType = LineItemType.Product;
        line.IsTaxable = taxRate > 0m;
        line.TaxRate = taxRate;

        _defaultOrder.LineItems ??= [];
        _defaultOrder.LineItems.Add(line);
        RecalculateTotals();
        return this;
    }

    public InvoiceBuilder WithPayment(decimal amount, string providerAlias = "manual", string? transactionId = null, bool success = true)
    {
        var payment = TestEntityFactory.CreatePayment();
        payment.Id = GuidExtensions.NewSequentialGuid;
        payment.InvoiceId = _invoice.Id;
        payment.Invoice = _invoice;
        payment.Amount = amount;
        payment.CurrencyCode = _invoice.CurrencyCode;
        payment.PaymentProviderAlias = providerAlias;
        payment.PaymentMethod = providerAlias;
        payment.TransactionId = transactionId ?? $"txn_{Guid.NewGuid():N}";
        payment.PaymentSuccess = success;
        payment.PaymentType = amount < 0m ? PaymentType.Refund : PaymentType.Payment;
        payment.CaptureStatus = PaymentCaptureStatus.Captured;
        if (_invoice.PricingExchangeRate is { } rate and > 0m)
        {
            payment.AmountInStoreCurrency = Math.Round(amount * rate, 2, MidpointRounding.AwayFromZero);
        }

        _invoice.Payments ??= [];
        _invoice.Payments.Add(payment);
        return this;
    }

    private void RecalculateTotals()
    {
        var lines = _defaultOrder.LineItems ?? [];
        var subTotal = lines.Where(l => l.LineItemType != LineItemType.Discount).Sum(l => l.Amount * l.Quantity);
        var discount = lines.Where(l => l.LineItemType == LineItemType.Discount).Sum(l => Math.Abs(l.Amount * l.Quantity));
        var adjusted = Math.Max(0m, subTotal - discount);
        var tax = _invoice.PricesIncludeTax
            ? lines.Where(l => l.IsTaxable && l.TaxRate > 0m).Sum(l =>
            {
                var gross = l.Amount * l.Quantity;
                var net = Math.Round(gross / (1m + (l.TaxRate / 100m)), 2, MidpointRounding.AwayFromZero);
                return gross - net;
            })
            : lines.Where(l => l.IsTaxable && l.TaxRate > 0m).Sum(l =>
                Math.Round(l.Amount * l.Quantity * (l.TaxRate / 100m), 2, MidpointRounding.AwayFromZero));

        _invoice.SubTotal = subTotal;
        _invoice.Discount = discount;
        _invoice.AdjustedSubTotal = adjusted;
        _invoice.Tax = tax;
        _invoice.Total = _invoice.PricesIncludeTax
            ? adjusted + _defaultOrder.ShippingCost
            : adjusted + _defaultOrder.ShippingCost + tax;

        if (_invoice.PricingExchangeRate is { } rate and > 0m)
        {
            _invoice.SubTotalInStoreCurrency = Math.Round(_invoice.SubTotal * rate, 2, MidpointRounding.AwayFromZero);
            _invoice.DiscountInStoreCurrency = Math.Round(_invoice.Discount * rate, 2, MidpointRounding.AwayFromZero);
            _invoice.TaxInStoreCurrency = Math.Round(_invoice.Tax * rate, 2, MidpointRounding.AwayFromZero);
            _invoice.TotalInStoreCurrency = Math.Round(_invoice.Total * rate, 2, MidpointRounding.AwayFromZero);
            _defaultOrder.ShippingCostInStoreCurrency = Math.Round(_defaultOrder.ShippingCost * rate, 2, MidpointRounding.AwayFromZero);

            foreach (var line in lines)
            {
                line.AmountInStoreCurrency = Math.Round(line.Amount * rate, 2, MidpointRounding.AwayFromZero);
            }

            if (_invoice.Payments is { Count: > 0 } payments)
            {
                foreach (var payment in payments)
                {
                    payment.AmountInStoreCurrency = Math.Round(payment.Amount * rate, 2, MidpointRounding.AwayFromZero);
                }
            }
        }
    }

    public Invoice Build() => _invoice;
}
