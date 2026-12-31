using Merchello.Core.Accounting.Dtos;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Catalog of available tokens, structured blocks, and CSV columns for editable document templates.
/// </summary>
public static class DocumentTemplateTokenCatalog
{
    public static IReadOnlyList<DocumentTemplateTokenDto> GetPrintTokens() =>
    [
        // Structured native PDF blocks
        new() { Token = "{{block:orderMeta}}", Label = "Order Metadata", Category = "Blocks", Description = "Invoice/order reference number, date, PO number, due date, warehouse, and shipping method.", IsBlock = true },
        new() { Token = "{{block:addresses}}", Label = "Addresses Block", Category = "Blocks", Description = "Side-by-side Bill To and Ship To address columns.", IsBlock = true },
        new() { Token = "{{block:lineItems}}", Label = "Line Items Table", Category = "Blocks", Description = "Formatted line items table honoring column visibility toggles.", IsBlock = true },
        new() { Token = "{{block:totals}}", Label = "Totals Summary", Category = "Blocks", Description = "Right-aligned subtotal, discount, shipping, payment fee, tax, and total.", IsBlock = true },
        new() { Token = "{{block:bankDetails}}", Label = "Bank Details Box", Category = "Blocks", Description = "Formatted remittance / bank transfer details configured on the template.", IsBlock = true },

        // Store tokens
        new() { Token = "{{store.name}}", Label = "Store Name", Category = "Store", Description = "Active store display name." },
        new() { Token = "{{store.address}}", Label = "Store Address", Category = "Store", Description = "Store legal/business address." },
        new() { Token = "{{store.email}}", Label = "Store Email", Category = "Store", Description = "Store contact email address." },
        new() { Token = "{{store.phone}}", Label = "Store Phone", Category = "Store", Description = "Store contact phone number." },
        new() { Token = "{{store.websiteUrl}}", Label = "Store Website URL", Category = "Store", Description = "Public storefront URL." },
        new() { Token = "{{store.taxRegistrationNumber}}", Label = "Tax Registration ID", Category = "Store", Description = "Effective VAT / GST / tax registration number." },

        // Invoice tokens
        new() { Token = "{{invoice.invoiceNumber}}", Label = "Invoice Number", Category = "Invoice", Description = "Formatted invoice/order reference number." },
        new() { Token = "{{invoice.dateCreated}}", Label = "Invoice Date", Category = "Invoice", Description = "Invoice creation date (yyyy-MM-dd)." },
        new() { Token = "{{invoice.dueDate}}", Label = "Due Date", Category = "Invoice", Description = "Invoice due date if set." },
        new() { Token = "{{invoice.purchaseOrder}}", Label = "Purchase Order #", Category = "Invoice", Description = "Buyer purchase order reference if provided." },
        new() { Token = "{{invoice.customerNote}}", Label = "Customer Note", Category = "Invoice", Description = "Customer-provided order note captured at checkout." },
        new() { Token = "{{invoice.deliveryInstructions}}", Label = "Delivery Instructions", Category = "Invoice", Description = "Customer delivery instructions captured at checkout." },
        new() { Token = "{{invoice.isGift}}", Label = "Is Gift Order", Category = "Invoice", Description = "Yes/No indicator for whether the order is marked as a gift." },
        new() { Token = "{{invoice.giftMessage}}", Label = "Gift Message", Category = "Invoice", Description = "Optional gift message provided by the customer." },
        new() { Token = "{{invoice.currencyCode}}", Label = "Currency Code", Category = "Invoice", Description = "ISO 4217 currency code (e.g., GBP, USD)." },
        new() { Token = "{{invoice.subTotal}}", Label = "Subtotal", Category = "Invoice", Description = "Formatted invoice subtotal." },
        new() { Token = "{{invoice.discount}}", Label = "Discount", Category = "Invoice", Description = "Formatted discount total." },
        new() { Token = "{{invoice.shipping}}", Label = "Shipping", Category = "Invoice", Description = "Formatted total shipping cost." },
        new() { Token = "{{invoice.paymentFee}}", Label = "Payment Fee", Category = "Invoice", Description = "Formatted payment fee if applicable." },
        new() { Token = "{{invoice.tax}}", Label = "Tax", Category = "Invoice", Description = "Formatted total tax amount." },
        new() { Token = "{{invoice.total}}", Label = "Grand Total", Category = "Invoice", Description = "Formatted invoice total including currency code." },
        new() { Token = "{{invoice.paymentStatus}}", Label = "Payment Status", Category = "Invoice", Description = "Calculated payment status (e.g., PAID, UNPAID)." },

        // Customer & order tokens
        new() { Token = "{{customer.name}}", Label = "Customer Name", Category = "Customer", Description = "Billing contact full name." },
        new() { Token = "{{customer.email}}", Label = "Customer Email", Category = "Customer", Description = "Billing contact email address." },
        new() { Token = "{{customer.company}}", Label = "Customer Company", Category = "Customer", Description = "Billing company name if provided." },
        new() { Token = "{{customer.phone}}", Label = "Customer Phone", Category = "Customer", Description = "Billing phone number if provided." },
        new() { Token = "{{order.warehouseName}}", Label = "Warehouse Name", Category = "Order", Description = "Fulfilling warehouse name." },
        new() { Token = "{{order.shippingMethod}}", Label = "Shipping Method", Category = "Order", Description = "Selected shipping method/service name." },
        new() { Token = "{{order.status}}", Label = "Order Status", Category = "Order", Description = "Core fulfilment order status." },
        new() { Token = "{{order.customStatus}}", Label = "Custom Order Status", Category = "Order", Description = "Assigned custom sub-status name if set." },
        new() { Token = "{{order.totalUnits}}", Label = "Total Units", Category = "Order", Description = "Total quantity of units across line items." },
        new() { Token = "{{template.bankDetails}}", Label = "Bank Details Text", Category = "Template", Description = "Configured bank transfer details text." }
    ];

    public static IReadOnlyList<string> StandardCsvColumns { get; } =
    [
        "InvoiceNumber",
        "DateCreatedUtc",
        "CustomerName",
        "CustomerEmail",
        "CurrencyCode",
        "SubTotal",
        "Discount",
        "Shipping",
        "PaymentFee",
        "Tax",
        "Total",
        "PaymentStatus",
        "OrderStatus",
        "CustomOrderStatus",
        "ItemCount",
        "TrackingNumbers",
        "BillingCountry",
        "ShippingCountry",
        "PricesIncludeTax",
        "AdjustmentsAfterTax"
    ];
}
