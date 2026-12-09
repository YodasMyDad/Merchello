using Merchello.Core.Customers.Dtos;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Customers.Services.Interfaces;

public interface ICustomerAddressService
{
    Task<List<CustomerAddressDto>> GetByCustomerIdAsync(Guid customerId, CancellationToken cancellationToken = default);

    Task<CustomerAddressDto?> GetByIdAsync(Guid customerId, Guid addressId, CancellationToken cancellationToken = default) =>
        Task.FromResult<CustomerAddressDto?>(null);

    Task<CrudResult<CustomerAddressDto>> CreateAsync(Guid customerId, CreateCustomerAddressDto dto, CancellationToken cancellationToken = default) =>
        Task.FromResult(new CrudResult<CustomerAddressDto>());

    Task<CrudResult<CustomerAddressDto>> UpdateAsync(Guid customerId, Guid addressId, UpdateCustomerAddressDto dto, CancellationToken cancellationToken = default) =>
        Task.FromResult(new CrudResult<CustomerAddressDto>());

    Task<bool> DeleteAsync(Guid customerId, Guid addressId, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    Task<CrudResult<CustomerAddressDto>> SetDefaultAsync(Guid customerId, Guid addressId, CancellationToken cancellationToken = default) =>
        Task.FromResult(new CrudResult<CustomerAddressDto>());
}
