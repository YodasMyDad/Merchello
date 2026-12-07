using Merchello.Core.Customers.Dtos;

namespace Merchello.Core.Customers.Services.Interfaces;

public interface ICustomerAddressService
{
    Task<List<CustomerAddressDto>> GetByCustomerIdAsync(Guid customerId, CancellationToken cancellationToken = default);
}
