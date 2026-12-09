using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.DraftOrders.Services;

/// <summary>
/// Contributes customer draft orders / quotes to GDPR Art. 15/20 DSAR exports.
/// </summary>
public class DraftOrderDsarExportContributor(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider) : IDsarExportContributor
{
    public string SectionKey => "draftOrders";

    public async Task<object?> CollectAsync(Guid customerId, string customerEmail, CancellationToken ct = default)
    {
        var normalizedEmail = customerEmail.Trim().ToLowerInvariant();
        using var scope = efCoreScopeProvider.CreateScope();
        var drafts = await scope.ExecuteWithContextAsync(async db =>
            await db.DraftOrders
                .AsNoTracking()
                .Include(d => d.LineItems)
                .AsSplitQuery()
                .Where(d =>
                    d.CustomerId == customerId ||
                    (d.CustomerEmail != null && d.CustomerEmail.ToLower() == normalizedEmail) ||
                    (d.BillingAddress.Email != null && d.BillingAddress.Email.ToLower() == normalizedEmail) ||
                    (d.ShippingAddress.Email != null && d.ShippingAddress.Email.ToLower() == normalizedEmail))
                .OrderByDescending(d => d.DateCreated)
                .ToListAsync(ct));
        scope.Complete();

        if (drafts.Count == 0)
        {
            return null;
        }

        return drafts.Select<Models.DraftOrder, object>(d =>
        {
            // When another customer owns this draft order and the requesting customer only appears on the shipping address,
            // disclose ONLY the requesting customer's own recipient shipping details (never the owner's billing/order PII).
            if (d.CustomerId.HasValue && d.CustomerId.Value != customerId)
            {
                return new
                {
                    id = d.Id,
                    draftNumber = d.DraftNumber,
                    role = "ShippingRecipient",
                    shippingAddress = new
                    {
                        d.ShippingAddress.Name,
                        d.ShippingAddress.Company,
                        d.ShippingAddress.AddressOne,
                        d.ShippingAddress.AddressTwo,
                        d.ShippingAddress.TownCity,
                        countyState = d.ShippingAddress.CountyState?.Name,
                        regionCode = d.ShippingAddress.CountyState?.RegionCode,
                        d.ShippingAddress.PostalCode,
                        d.ShippingAddress.Country,
                        d.ShippingAddress.CountryCode,
                        d.ShippingAddress.Email,
                        d.ShippingAddress.Phone
                    },
                    dateCreated = d.DateCreated
                };
            }

            return new
            {
                id = d.Id,
                draftNumber = d.DraftNumber,
                role = "Owner",
                status = d.Status.ToString(),
                customerEmail = d.CustomerEmail,
                purchaseOrder = d.PurchaseOrder,
                notes = d.Notes,
                billingAddress = new
                {
                    d.BillingAddress.Name,
                    d.BillingAddress.Company,
                    d.BillingAddress.AddressOne,
                    d.BillingAddress.AddressTwo,
                    d.BillingAddress.TownCity,
                    countyState = d.BillingAddress.CountyState?.Name,
                    regionCode = d.BillingAddress.CountyState?.RegionCode,
                    d.BillingAddress.PostalCode,
                    d.BillingAddress.Country,
                    d.BillingAddress.CountryCode,
                    d.BillingAddress.Email,
                    d.BillingAddress.Phone
                },
                shippingAddress = new
                {
                    d.ShippingAddress.Name,
                    d.ShippingAddress.Company,
                    d.ShippingAddress.AddressOne,
                    d.ShippingAddress.AddressTwo,
                    d.ShippingAddress.TownCity,
                    countyState = d.ShippingAddress.CountyState?.Name,
                    regionCode = d.ShippingAddress.CountyState?.RegionCode,
                    d.ShippingAddress.PostalCode,
                    d.ShippingAddress.Country,
                    d.ShippingAddress.CountryCode,
                    d.ShippingAddress.Email,
                    d.ShippingAddress.Phone
                },
                currencyCode = d.CurrencyCode,
                subTotal = d.SubTotal,
                tax = d.Tax,
                total = d.Total,
                dateCreated = d.DateCreated,
                lineItems = d.LineItems.Select(li => new { li.Name, li.Sku, li.Quantity, li.UnitPrice }).ToList()
            };
        }).ToList();
    }
}
