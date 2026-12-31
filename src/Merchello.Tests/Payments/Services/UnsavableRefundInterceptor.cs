using Merchello.Core.Accounting.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Merchello.Tests.Payments.Services;

/// <summary>The database takes everything but new refunds.</summary>
internal sealed class UnsavableRefundInterceptor : SaveChangesInterceptor
{
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default) =>
        eventData.Context!.ChangeTracker.Entries<Payment>().Any(e => e.State == EntityState.Added)
            ? throw new InvalidOperationException("The refund cannot be saved.")
            : base.SavingChangesAsync(eventData, result, cancellationToken);
}
