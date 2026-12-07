namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Active basket and abandoned checkout bundle in a DSAR export.
/// </summary>
public class DsarBasketsAndAbandonedCheckoutsDto
{
    public List<DsarBasketDto> ActiveBaskets { get; set; } = [];

    public List<DsarAbandonedCheckoutDto> AbandonedCheckouts { get; set; } = [];
}
