using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Customers.Services;

/// <inheritdoc />
public class CustomerOrderVisibilityService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ICustomerService customerService,
    ICheckoutMemberService? checkoutMemberService = null) : ICustomerOrderVisibilityService
{
    private static readonly IReadOnlySet<Guid> None = new HashSet<Guid>();

    /// <inheritdoc />
    public async Task<IReadOnlySet<Guid>> GetHiddenInvoiceIdsAsync(Guid customerId, CancellationToken ct = default)
    {
        // The key is searched as text first, so an account with many orders does not load the data of all of them.
        List<(Guid Id, Dictionary<string, object> ExtendedData, string? Email)> marked;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var candidates = await scope.ExecuteWithContextAsync(async db =>
                await db.Invoices
                    .FromSqlRaw(
                        "SELECT * FROM merchelloInvoices WHERE ExtendedData LIKE {0}",
                        $"%{Constants.ExtendedDataKeys.PlacedWithoutAccount}%")
                    .AsNoTracking()
                    .Where(i => i.CustomerId == customerId)
                    .Select(i => new { i.Id, i.ExtendedData, i.BillingAddress.Email })
                    .ToListAsync(ct));
            scope.Complete();
            marked = candidates
                .Where(c => OrderPlacedWithoutAccount.IsMarked(c.ExtendedData))
                .Select(c => (c.Id, c.ExtendedData, c.Email))
                .ToList();
        }

        if (marked.Count == 0)
        {
            return None;
        }

        var customer = await customerService.GetByIdAsync(customerId, ct);
        var isConfirmed = await IsEmailConfirmedAsync(customer, ct);
        return marked
            .Where(c => !isConfirmed || !OrderPlacedWithoutAccount.IsForAddress(c.ExtendedData, c.Email, customer!.Email))
            .Select(c => c.Id)
            .ToHashSet();
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<Guid>> GetHiddenSubscriptionIdsAsync(Guid customerId, CancellationToken ct = default)
    {
        var hiddenInvoiceIds = await GetHiddenInvoiceIdsAsync(customerId, ct);
        if (hiddenInvoiceIds.Count == 0)
        {
            return None;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var links = await scope.ExecuteWithContextAsync(async db =>
            await db.SubscriptionInvoices
                .AsNoTracking()
                .Where(si => si.Subscription!.CustomerId == customerId)
                .Select(si => new { si.SubscriptionId, si.InvoiceId })
                .ToListAsync(ct));
        scope.Complete();
        return links.Where(l => hiddenInvoiceIds.Contains(l.InvoiceId)).Select(l => l.SubscriptionId).ToHashSet();
    }

    /// <inheritdoc />
    public async Task<bool> IsHiddenAsync(Invoice invoice, CancellationToken ct = default)
    {
        if (!OrderPlacedWithoutAccount.IsMarked(invoice))
        {
            return false;
        }

        var customer = await customerService.GetByIdAsync(invoice.CustomerId, ct);
        return !await IsEmailConfirmedAsync(customer, ct) ||
               !OrderPlacedWithoutAccount.IsForAddress(invoice.ExtendedData, invoice.BillingAddress?.Email, customer!.Email);
    }

    /// <inheritdoc />
    public async Task<bool> IsEmailConfirmedAsync(Guid customerId, CancellationToken ct = default) =>
        await IsEmailConfirmedAsync(await customerService.GetByIdAsync(customerId, ct), ct);

    private async Task<bool> IsEmailConfirmedAsync(Customer? customer, CancellationToken ct) =>
        customer is { MemberKey: { } memberKey, IsAnonymized: false } &&
        checkoutMemberService != null &&
        await checkoutMemberService.HasConfirmedEmailAsync(memberKey, customer.Email, ct);
}
