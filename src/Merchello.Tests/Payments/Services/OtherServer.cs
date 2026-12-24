using System.Collections.Immutable;
using System.Reflection;
using Merchello.Core.Payments.Services;

namespace Merchello.Tests.Payments.Services;

/// <summary>Runs work as another server would: outside the scope and the locks of this process.</summary>
internal static class OtherServer
{
    internal static Task RunAsync(Func<Task> work) => RunAsync(async () => { await work(); return true; });

    internal static Task<T> RunAsync<T>(Func<Task<T>> work)
    {
        using (ExecutionContext.SuppressFlow())
        {
            return Task.Run(() =>
            {
                var held = typeof(InvoicePaymentLocks).GetField("HeldStripes", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
                ((AsyncLocal<ImmutableHashSet<int>?>)held).Value = [.. Enumerable.Range(0, 256)];
                return work();
            });
        }
    }
}
