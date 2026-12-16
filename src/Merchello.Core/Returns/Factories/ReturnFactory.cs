using System.Security.Cryptography;
using Merchello.Core.Returns.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Returns.Factories;

/// <summary>
/// Stateless factory for constructing Return, ReturnLineItem, and ReturnReason domain entities.
/// </summary>
public class ReturnFactory
{
    private const string RmaAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    public string GenerateRmaNumber(DateTime? utcNow = null)
    {
        var timestamp = (utcNow ?? DateTime.UtcNow).ToString("yyyyMMdd");
        Span<char> suffix = stackalloc char[6];
        Span<byte> randomBytes = stackalloc byte[6];
        RandomNumberGenerator.Fill(randomBytes);

        for (var i = 0; i < suffix.Length; i++)
        {
            suffix[i] = RmaAlphabet[randomBytes[i] % RmaAlphabet.Length];
        }

        return $"RMA-{timestamp}-{new string(suffix)}";
    }

    public Return CreateReturn(
        Guid invoiceId,
        Guid customerId,
        Guid? orderId,
        Guid? storeId,
        string rmaNumber,
        ReturnType returnType,
        string currencyCode,
        string? customerNotes,
        string? staffNotes = null,
        ReturnStatus initialStatus = ReturnStatus.Requested,
        string? approvedBy = null)
    {
        var now = DateTime.UtcNow;
        var normalizedCurrency = string.IsNullOrWhiteSpace(currencyCode)
            ? "USD"
            : currencyCode.Trim().ToUpperInvariant();

        return new Return
        {
            Id = GuidExtensions.NewSequentialGuid,
            StoreId = storeId,
            InvoiceId = invoiceId,
            OrderId = orderId,
            CustomerId = customerId,
            RmaNumber = rmaNumber,
            Status = initialStatus,
            ReturnType = returnType,
            CustomerNotes = TrimToMax(customerNotes, 2000) ?? string.Empty,
            StaffNotes = TrimToMax(staffNotes, 2000),
            ApprovedBy = initialStatus == ReturnStatus.Approved ? TrimToMax(approvedBy, 255) : null,
            DateApproved = initialStatus == ReturnStatus.Approved ? now : null,
            CurrencyCode = normalizedCurrency,
            RefundAmount = 0m,
            RestockingFee = 0m,
            LineItems = [],
            DateRequested = now,
            DateCreated = now,
            DateUpdated = now,
            ConcurrencyStamp = Guid.NewGuid().ToString("N"),
            ExtendedData = []
        };
    }

    public ReturnLineItem CreateReturnLineItem(
        Guid returnId,
        Guid originalLineItemId,
        Guid? productId,
        Guid? warehouseId,
        string? sku,
        string? name,
        int quantityRequested,
        decimal unitPrice,
        decimal refundAmount,
        Guid returnReasonId,
        string? customerComments)
    {
        return new ReturnLineItem
        {
            Id = GuidExtensions.NewSequentialGuid,
            ReturnId = returnId,
            OriginalLineItemId = originalLineItemId,
            ProductId = productId,
            WarehouseId = warehouseId,
            Sku = TrimToMax(sku, 200),
            Name = TrimToMax(name, 500),
            QuantityRequested = quantityRequested,
            QuantityReceived = 0,
            QuantityRestocked = 0,
            UnitPrice = unitPrice,
            RefundAmount = refundAmount,
            ReturnReasonId = returnReasonId,
            CustomerComments = TrimToMax(customerComments, 2000),
            Condition = ReturnLineItemCondition.Unknown,
            ShouldRestock = true,
            DateCreated = DateTime.UtcNow
        };
    }

    public ReturnReason CreateReturnReason(
        string name,
        string? description = null,
        bool requiresCustomerComment = false,
        bool isActive = true,
        int sortOrder = 0,
        Guid? storeId = null)
    {
        return new ReturnReason
        {
            Id = GuidExtensions.NewSequentialGuid,
            StoreId = storeId,
            Name = TrimToMax(name, 200) ?? string.Empty,
            Description = TrimToMax(description, 1000),
            RequiresCustomerComment = requiresCustomerComment,
            IsActive = isActive,
            SortOrder = sortOrder,
            DateCreated = DateTime.UtcNow
        };
    }

    private static string? TrimToMax(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }
}
