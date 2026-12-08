using Merchello.Core.Customers.Dtos;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Customers.Services.Interfaces;

/// <summary>
/// Self-service member account portal operations (profile, paginated order history,
/// order details, 1-click reorder, and customer gift card summary).
/// </summary>
public interface ICustomerAccountService
{
    Task<CustomerProfileDto?> GetProfileAsync(Guid customerId, CancellationToken ct = default);
    Task<CrudResult<CustomerProfileDto>> UpdateProfileAsync(Guid customerId, UpdateCustomerProfileDto dto, CancellationToken ct = default);
    Task<CustomerOrderHistoryDto> GetOrderHistoryAsync(Guid customerId, int page = 1, int pageSize = 20, CancellationToken ct = default);
    Task<CustomerOrderDetailDto?> GetOrderDetailAsync(Guid customerId, Guid invoiceId, CancellationToken ct = default);
    Task<CustomerReorderResultDto> ReorderAsync(Guid customerId, Guid invoiceId, CancellationToken ct = default);
    Task<List<CustomerGiftCardSummaryDto>> GetGiftCardsAsync(Guid customerId, string customerEmail, CancellationToken ct = default);
}
