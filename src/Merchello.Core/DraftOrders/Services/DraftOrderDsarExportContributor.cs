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
            // When another customer owns this draft order, disclose ONLY the field(s) matching the requesting
            // data subject's own email (never third-party shipping or billing PII).
            if (d.CustomerId.HasValue && d.CustomerId.Value != customerId)
            {
                var matchesShipping = !string.IsNullOrWhiteSpace(d.ShippingAddress.Email) &&
                                      string.Equals(d.ShippingAddress.Email.Trim(), normalizedEmail, StringComparison.OrdinalIgnoreCase);
                var matchesBilling = !string.IsNullOrWhiteSpace(d.BillingAddress.Email) &&
                                     string.Equals(d.BillingAddress.Email.Trim(), normalizedEmail, StringComparison.OrdinalIgnoreCase);
                var matchesCustomerEmail = !string.IsNullOrWhiteSpace(d.CustomerEmail) &&
                                           string.Equals(d.CustomerEmail.Trim(), normalizedEmail, StringComparison.OrdinalIgnoreCase);

                var role = matchesShipping && !matchesBilling && !matchesCustomerEmail
                    ? "ShippingRecipient"
                    : matchesBilling && !matchesShipping
                        ? "BillingContact"
                        : "ReferencedContact";

                return new
                {
                    id = d.Id,
                    draftNumber = d.DraftNumber,
                    role,
                    customerEmail = matchesCustomerEmail ? d.CustomerEmail : null,
                    billingAddress = matchesBilling ? MapAddress(d.BillingAddress) : null,
                    shippingAddress = matchesShipping ? MapAddress(d.ShippingAddress) : null,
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
                billingAddress = MapAddress(d.BillingAddress),
                shippingAddress = MapAddress(d.ShippingAddress),
                currencyCode = d.CurrencyCode,
                subTotal = d.SubTotal,
                tax = d.Tax,
                total = d.Total,
                dateCreated = d.DateCreated,
                lineItems = d.LineItems.Select(li => new { li.Name, li.Sku, li.Quantity, li.UnitPrice }).ToList()
            };
        }).ToList();
    }

    private static object MapAddress(Core.Locality.Models.Address address) => new
    {
        address.Name,
        address.Company,
        address.AddressOne,
        address.AddressTwo,
        address.TownCity,
        countyState = address.CountyState?.Name,
        regionCode = address.CountyState?.RegionCode,
        address.PostalCode,
        address.Country,
        address.CountryCode,
        address.Email,
        address.Phone
    };
}
