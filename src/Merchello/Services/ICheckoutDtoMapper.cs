using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Strategies.Models;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Models;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Storefront.Models;

namespace Merchello.Services;

/// <summary>
/// Maps checkout domain models to API DTOs.
/// </summary>
public interface ICheckoutDtoMapper
{
    /// <summary>
    /// Maps basket data to a checkout response DTO using the active storefront display context.
    /// </summary>
    Task<CheckoutBasketDto> MapBasketToDtoWithCurrencyAsync(Basket basket, CancellationToken ct = default);

    /// <summary>
    /// Maps basket data to a checkout response DTO using a provided display context.
    /// </summary>
    CheckoutBasketDto MapBasketToDto(Basket basket, StorefrontDisplayContext displayContext);

    /// <summary>
    /// Maps basket data to a checkout response DTO using a provided display context and resolves
    /// missing product thumbnail URLs from catalog media.
    /// </summary>
    async Task<CheckoutBasketDto> MapBasketToDtoAsync(
        Basket basket,
        StorefrontDisplayContext displayContext,
        CancellationToken ct = default)
    {
        var dto = MapBasketToDto(basket, displayContext);
        await PopulateLineItemImagesAsync(dto.LineItems, ct);
        return dto;
    }

    /// <summary>
    /// Resolves missing or raw-media-GUID <see cref="CheckoutLineItemDto.ImageUrl"/> values
    /// from product/root catalog images.
    /// </summary>
    Task PopulateLineItemImagesAsync(
        IEnumerable<CheckoutLineItemDto> lineItems,
        CancellationToken ct = default)
        => Task.CompletedTask;

    /// <summary>
    /// Maps grouped shipping options to checkout DTOs.
    /// </summary>
    List<ShippingGroupDto> MapOrderGroupsToDto(
        OrderGroupingResult result,
        Dictionary<Guid, string>? selectedOptions,
        StorefrontDisplayContext displayContext,
        decimal? effectiveShippingTaxRate = null,
        Dictionary<Guid, DateTime>? selectedDeliveryDates = null);

    /// <summary>
    /// Maps Click &amp; Collect pickup locations to checkout shipping option DTOs.
    /// Default interface implementation preserves backward compatibility for existing mocks.
    /// </summary>
    List<CheckoutShippingOptionDto> MapPickupLocationsToDto(
        IEnumerable<ShippingOptionInfo>? pickupLocations,
        StorefrontDisplayContext displayContext) => [];

    /// <summary>
    /// Maps a domain address to an API DTO, returning null when the address has no customer-entered data.
    /// </summary>
    AddressDto? MapAddressToDto(Address? address);

    /// <summary>
    /// Enriches an order confirmation DTO in its locked invoice currency with tax-inclusive display amounts
    /// and formatted strings, returning the resolved currency decimal places.
    /// </summary>
    int EnrichOrderConfirmationDisplay(
        OrderConfirmationDto confirmation,
        StorefrontDisplayContext displayContext,
        string storeCurrencyCode);
}
