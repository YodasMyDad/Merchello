using System.Security.Cryptography;
using Merchello.Core.Accounting.Models;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Locality.Extensions;
using Merchello.Core.Locality.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.DraftOrders.Factories;

public class DraftOrderFactory
{
    public string GenerateDraftNumber(long sequence) => $"DRF-{sequence:D4}";

    public string GeneratePaymentLinkToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(24);
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    public DraftOrder Create(
        string draftNumber,
        string currencyCode,
        string currencySymbol,
        string storeCurrencyCode,
        Guid? customerId = null,
        string? customerEmail = null,
        Address? billingAddress = null,
        Address? shippingAddress = null,
        bool shippingSameAsBilling = true,
        bool taxExempt = false,
        string? createdBy = null)
    {
        var now = DateTime.UtcNow;
        var resolvedBilling = billingAddress ?? new Address();
        var resolvedShipping = shippingAddress is null
            ? new Address()
            : ReferenceEquals(resolvedBilling, shippingAddress)
                ? shippingAddress.Clone()
                : shippingAddress;

        return new DraftOrder
        {
            Id = GuidExtensions.NewSequentialGuid,
            DraftNumber = draftNumber,
            Status = DraftOrderStatus.Open,
            CustomerId = customerId,
            CustomerEmail = string.IsNullOrWhiteSpace(customerEmail) ? billingAddress?.Email : customerEmail.Trim(),
            BillingAddress = resolvedBilling,
            ShippingAddress = resolvedShipping,
            ShippingSameAsBilling = shippingSameAsBilling,
            CurrencyCode = currencyCode,
            CurrencySymbol = currencySymbol,
            StoreCurrencyCode = storeCurrencyCode,
            TaxExempt = taxExempt,
            CreatedBy = createdBy,
            DateCreated = now,
            DateUpdated = now
        };
    }

    public DraftOrderLineItem CreateLineItem(
        Guid draftOrderId,
        string name,
        int quantity,
        decimal unitPrice,
        decimal cost = 0m,
        bool isTaxable = true,
        Guid? taxGroupId = null,
        decimal taxRate = 0m,
        Guid? productId = null,
        Guid? warehouseId = null,
        string? sku = null,
        LineItemType lineItemType = LineItemType.Product,
        int sortOrder = 0)
    {
        return new DraftOrderLineItem
        {
            Id = GuidExtensions.NewSequentialGuid,
            DraftOrderId = draftOrderId,
            ProductId = productId,
            WarehouseId = warehouseId,
            Sku = string.IsNullOrWhiteSpace(sku) ? null : sku.Trim(),
            Name = name.Trim(),
            Quantity = Math.Max(1, quantity),
            UnitPrice = unitPrice,
            Cost = cost,
            IsTaxable = isTaxable,
            TaxGroupId = taxGroupId,
            TaxRate = taxRate,
            LineItemType = lineItemType,
            SortOrder = sortOrder
        };
    }
}
