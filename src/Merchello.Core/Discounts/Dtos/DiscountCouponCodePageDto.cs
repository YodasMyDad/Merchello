using Merchello.Core.Shared.Models;

namespace Merchello.Core.Discounts.Dtos;

public class DiscountCouponCodePageDto : PaginatedList<DiscountCouponCodeDto>
{
    public DiscountCouponCodePageDto()
    {
    }

    public DiscountCouponCodePageDto(List<DiscountCouponCodeDto> items, int totalItems, int pageIndex, int pageSize)
        : base(items, totalItems, pageIndex, pageSize)
    {
    }
}
