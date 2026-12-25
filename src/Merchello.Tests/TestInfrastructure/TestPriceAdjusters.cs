using Merchello.Core.Accounting.Providers.Interfaces;
using Merchello.Core.Accounting.Providers.Models;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// What a shop's own code adds to or takes off a sale. Nothing, unless the running test sets it. Add this assembly with
/// <c>AssemblyManager.AddAssembly</c> first, so it is found.
/// </summary>
public static class TestPriceAdjusters
{
    private static readonly AsyncLocal<Func<PriceAdjusterContext, PriceAdjustment[]>?> PriceValue = new();
    private static readonly AsyncLocal<Func<PriceAdjusterContext, PriceAdjustment[]>?> AmountValue = new();

    /// <summary>Before tax.</summary>
    public static Func<PriceAdjusterContext, PriceAdjustment[]>? Price
    {
        get => PriceValue.Value;
        set => PriceValue.Value = value;
    }

    /// <summary>After tax.</summary>
    public static Func<PriceAdjusterContext, PriceAdjustment[]>? Amount
    {
        get => AmountValue.Value;
        set => AmountValue.Value = value;
    }

    public static PriceAdjustment Create(decimal amount, bool isTaxable = false, string alias = "test-handling") =>
        new() { AdjusterAlias = alias, Name = "Handling", Amount = amount, IsTaxable = isTaxable };
}

public sealed class TestPriceAdjuster : IPriceAdjuster
{
    public string Alias => "test-price";

    public Task ApplyPriceAdjustmentsAsync(PriceAdjusterContext context, CancellationToken cancellationToken = default)
    {
        context.Adjustments.AddRange(TestPriceAdjusters.Price?.Invoke(context) ?? []);
        return Task.CompletedTask;
    }
}

public sealed class TestAmountAdjuster : IAmountAdjuster
{
    public string Alias => "test-amount";

    public Task ApplyAmountAdjustmentsAsync(PriceAdjusterContext context, CancellationToken cancellationToken = default)
    {
        context.Adjustments.AddRange(TestPriceAdjusters.Amount?.Invoke(context) ?? []);
        return Task.CompletedTask;
    }
}
