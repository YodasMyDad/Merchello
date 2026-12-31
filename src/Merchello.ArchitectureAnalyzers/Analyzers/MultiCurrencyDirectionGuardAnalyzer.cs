using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Merchello.ArchitectureAnalyzers.Diagnostics;
using Merchello.ArchitectureAnalyzers.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Merchello.ArchitectureAnalyzers.Analyzers;

/// <summary>
/// Checks in every class that an amount is multiplied or divided by an exchange rate in the right direction. The kind
/// of rate decides, not the class:
/// <list type="bullet">
/// <item>a pricing rate goes from presentment to store currency: multiply to get a store amount, otherwise divide;</item>
/// <item>a display rate goes from store to presentment currency: divide to get a store amount, otherwise multiply;</item>
/// <item>any other rate "from, to" multiplies.</item>
/// </list>
/// The kind comes from the name of the rate, the type that holds it, or the lookup that a local was set to. The currency of
/// the result comes from the names of the target, the currency argument, the method, and the other operand.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class MultiCurrencyDirectionGuardAnalyzer : DiagnosticAnalyzer
{
    private const int MaxTraceDepth = 5;

    private enum RateKind { Unclear, Pricing, Display, FromTo }

    private enum Currency { Unknown, Store, Presentment, NotAnAmount }

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.MultiCurrencyDirectionGuard];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSymbolStartAction(AnalyzeType, SymbolKind.NamedType);
    }

    private static void AnalyzeType(SymbolStartAnalysisContext context)
    {
        var typeName = context.Symbol.Name;
        var usesPricingRates = 0;
        var unclearMultiplications = new ConcurrentBag<Location>();

        context.RegisterOperationAction(operation =>
        {
            var member = ((IPropertyReferenceOperation)operation.Operation).Property;
            if (GetMemberKind(member) == RateKind.Pricing)
            {
                Interlocked.Exchange(ref usesPricingRates, 1);
            }
        }, OperationKind.PropertyReference);

        context.RegisterOperationAction(operation =>
        {
            var (kind, left, right) = operation.Operation switch
            {
                IBinaryOperation binary => (binary.OperatorKind, binary.LeftOperand, binary.RightOperand),
                ICompoundAssignmentOperation compound => (compound.OperatorKind, compound.Target, compound.Value),
                // `decimal.Multiply(amount, rate)`
                IInvocationOperation { TargetMethod: { Name: "Multiply" or "Divide", ContainingType.SpecialType: SpecialType.System_Decimal } } call =>
                    (call.TargetMethod.Name == "Multiply" ? BinaryOperatorKind.Multiply : BinaryOperatorKind.Divide, GetArgument(call, 0)!, GetArgument(call, 1)!),
                _ => default
            };
            if (kind is not (BinaryOperatorKind.Multiply or BinaryOperatorKind.Divide))
            {
                return;
            }

            // `amount * (1m / rate)` is a division.
            if (GetInverted(right) is { } inverted)
            {
                (kind, right) = (kind == BinaryOperatorKind.Multiply ? BinaryOperatorKind.Divide : BinaryOperatorKind.Multiply, inverted);
            }

            var methodName = operation.ContainingSymbol.Name;
            var (rate, amount) = GetRateKind(right, methodName, 0) is { } rightKind ? (rightKind, left)
                : kind == BinaryOperatorKind.Multiply && GetRateKind(left, methodName, 0) is { } leftKind ? (leftKind, right)
                : (default(RateKind?), left);
            if (rate is null || amount.ConstantValue.HasValue)
            {
                return;
            }

            var isMultiply = kind == BinaryOperatorKind.Multiply;
            var result = GetResultCurrency(operation.Operation, amount, methodName);
            if (result == Currency.NotAnAmount)
            {
                return;
            }

            if (rate == RateKind.Unclear)
            {
                // Dividing by an unnamed rate is only clear when a store amount visibly becomes a presentment amount.
                // Multiplying is the normal direction, but not in a class that also works with pricing rates.
                if (isMultiply && result != Currency.Store)
                {
                    unclearMultiplications.Add(operation.Operation.Syntax.GetLocation());
                }
                else if (!isMultiply && !(result == Currency.Presentment && GetCurrency(GetName(amount)) == Currency.Store))
                {
                    operation.ReportDiagnostic(CreateDiagnostic(operation.Operation.Syntax.GetLocation(), typeName));
                }

                return;
            }

            var mustMultiply = rate switch
            {
                RateKind.Pricing => result == Currency.Store,
                RateKind.Display => result != Currency.Store,
                _ => true
            };
            if (isMultiply != mustMultiply)
            {
                operation.ReportDiagnostic(CreateDiagnostic(operation.Operation.Syntax.GetLocation(), typeName));
            }
        }, OperationKind.Binary, OperationKind.CompoundAssignment, OperationKind.Invocation);

        context.RegisterSymbolEndAction(end =>
        {
            if (usesPricingRates == 1)
            {
                foreach (var location in unclearMultiplications)
                {
                    end.ReportDiagnostic(CreateDiagnostic(location, typeName));
                }
            }
        });
    }

    private static Diagnostic CreateDiagnostic(Location location, string typeName) =>
        Diagnostic.Create(DiagnosticDescriptors.MultiCurrencyDirectionGuard, location, typeName);

    /// <summary>The kind of exchange rate an operand is, or null when it is not an exchange rate.</summary>
    private static RateKind? GetRateKind(IOperation? operand, string methodName, int depth)
    {
        if (depth > MaxTraceDepth)
        {
            return null;
        }

        switch (operand)
        {
            case IConversionOperation conversion:
                return GetRateKind(conversion.Operand, methodName, depth);

            case IParenthesizedOperation parenthesized:
                return GetRateKind(parenthesized.Operand, methodName, depth);

            case IAwaitOperation awaited:
                return GetRateKind(awaited.Operation, methodName, depth);

            case ICoalesceOperation coalesce:
                return GetRateKind(coalesce.Value, methodName, depth);

            case IConditionalOperation conditional:
                return GetRateKind(conditional.WhenTrue, methodName, depth) ?? GetRateKind(conditional.WhenFalse, methodName, depth);

            case IConditionalAccessOperation access:
                return GetRateKind(access.WhenNotNull, methodName, depth);

            case IPropertyReferenceOperation { Property.Name: "Value", Instance: { } nullable }
                when nullable.Type?.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T:
                return GetRateKind(nullable, methodName, depth);

            case IPropertyReferenceOperation property:
                return GetMemberKind(property.Property);

            case IFieldReferenceOperation field:
                return GetMemberKind(field.Field);

            case IParameterReferenceOperation parameter:
                return GetNameKind(parameter.Parameter.Name, methodName);

            // IExchangeRateCache.GetRateAsync(from, to)
            case IInvocationOperation { TargetMethod: { Name: "GetRate" or "GetRateAsync", Parameters.Length: >= 2 } method } lookup
                when Has(method.ContainingType.Name, "ExchangeRate"):
                return GetCurrency(GetName(GetArgument(lookup, 0))) == Currency.Store ? RateKind.Display
                    : GetCurrency(GetName(GetArgument(lookup, 1))) == Currency.Store ? RateKind.Pricing
                    : RateKind.FromTo;

            // `GetDisplayRate()`
            case IInvocationOperation invocation:
                return GetNameKind(invocation.TargetMethod.Name, methodName) is { } called and not RateKind.Unclear ? called : null;

            case ILocalReferenceOperation local:
                var named = GetNameKind(local.Local.Name, methodName);
                return named is null or RateKind.Unclear
                    ? GetValues(local).Select(x => GetRateKind(x, methodName, depth + 1)).FirstOrDefault(x => x is not null) ?? named
                    : named;

            default:
                return null;
        }
    }

    private static IOperation? GetArgument(IInvocationOperation invocation, int ordinal) =>
        invocation.Arguments.FirstOrDefault(x => x.Parameter?.Ordinal == ordinal)?.Value;

    private static RateKind? GetMemberKind(ISymbol member)
    {
        var owner = member.ContainingType?.Name ?? string.Empty;
        if (member.Name == "Rate")
        {
            // A quote is asked for "presentment to store".
            return owner == "ExchangeRateQuote" ? RateKind.Pricing : null;
        }

        return member.Name == "ExchangeRate" && (Has(owner, "Display") || Has(owner, "CurrencyContext"))
            ? RateKind.Display
            : GetNameKind(member.Name, methodName: string.Empty);
    }

    private static RateKind? GetNameKind(string name, string methodName)
    {
        if (!name.EndsWith("Rate", StringComparison.OrdinalIgnoreCase) || Has(name, "Tax") || Has(name, "Vat"))
        {
            return null;
        }

        if (Has(name, "Pricing") || Has(name, "Locked"))
        {
            return RateKind.Pricing;
        }

        if (Has(name, "Display"))
        {
            return RateKind.Display;
        }

        if (Has(name, "Conversion") || Has(name, "Settlement"))
        {
            return RateKind.FromTo;
        }

        var isExchangeRate = Has(name, "Exchange") || Has(name, "Currency") || Has(name, "Fx") ||
                             name.Equals("rate", StringComparison.OrdinalIgnoreCase) &&
                             (Has(methodName, "Currency") || Has(methodName, "Exchange") || Has(methodName, "Presentment") || Has(methodName, "Fx"));
        return isExchangeRate ? RateKind.Unclear : null;
    }

    /// <summary>What a local is set to: its first value and every later one.</summary>
    private static IEnumerable<IOperation?> GetValues(ILocalReferenceOperation local) => GetRoot(local).Descendants().Select(x => x switch
    {
        IVariableDeclaratorOperation declarator when SymbolEqualityComparer.Default.Equals(declarator.Symbol, local.Local) => declarator.GetVariableInitializer()?.Value,
        ISimpleAssignmentOperation { Target: ILocalReferenceOperation target } assignment when SymbolEqualityComparer.Default.Equals(target.Local, local.Local) => assignment.Value,
        _ => null
    }).Where(x => x is not null);

    /// <summary>The <c>x</c> of <c>1 / x</c>, directly or through a local.</summary>
    private static IOperation? GetInverted(IOperation operand)
    {
        operand = AnalyzerUtilities.UnwrapConversions(operand);
        if (operand is ILocalReferenceOperation local && GetValues(local).ToList() is { Count: 1 } values && values[0] is { } value)
        {
            operand = AnalyzerUtilities.UnwrapConversions(value);
        }

        return operand is IBinaryOperation { OperatorKind: BinaryOperatorKind.Divide, LeftOperand: var one } division &&
               one.ConstantValue is { HasValue: true, Value: 1m or 1 or 1d }
            ? division.RightOperand
            : null;
    }

    private static IOperation GetRoot(IOperation operation)
    {
        while (operation.Parent is not null)
        {
            operation = operation.Parent;
        }

        return operation;
    }

    private static Currency GetResultCurrency(IOperation operation, IOperation amount, string methodName)
    {
        var amountName = GetName(amount);
        for (var (child, parent) = (operation, operation.Parent); parent is not null; (child, parent) = (parent, parent.Parent))
        {
            var currency = parent switch
            {
                ISimpleAssignmentOperation assignment => GetTargetCurrency(GetName(assignment.Target)),
                ICompoundAssignmentOperation compound => GetTargetCurrency(GetName(compound.Target)),
                IVariableDeclaratorOperation declarator => GetTargetCurrency(declarator.Symbol.Name) is var named and not Currency.Unknown
                    ? named
                    : GetCurrencyItIsRoundedTo(declarator),
                IInvocationOperation invocation when child is IArgumentOperation => GetCurrencyArgument(invocation),
                ICoalesceOperation coalesce when child == coalesce.WhenNull => GetCurrency(GetName(coalesce.Value)),
                IConditionalOperation conditional when child == conditional.WhenTrue => GetAlternativeCurrency(conditional.WhenFalse, amountName),
                IConditionalOperation conditional when child == conditional.WhenFalse => GetAlternativeCurrency(conditional.WhenTrue, amountName),
                _ => Currency.Unknown
            };
            if (currency != Currency.Unknown)
            {
                return currency;
            }

            if (parent is IBlockOperation or IExpressionStatementOperation or IAnonymousFunctionOperation)
            {
                break;
            }
        }

        var source = GetCurrency(amountName);
        if (operation is not ICompoundAssignmentOperation && source != Currency.Unknown)
        {
            return source == Currency.Store ? Currency.Presentment : Currency.Store;
        }

        return Has(methodName, "ToStore") || Has(methodName, "InStoreCurrency") ? Currency.Store : Currency.Unknown;
    }

    /// <summary>
    /// The other branch has the same currency as the result, except in <c>isForeign ? amount * rate : amount</c>, where
    /// the other branch is the amount that needs no conversion.
    /// </summary>
    private static Currency GetAlternativeCurrency(IOperation? alternative, string? amountName) =>
        GetName(alternative) is { } name && name != amountName ? GetCurrency(name) : Currency.Unknown;

    /// <summary><c>Round(amount, storeCurrency)</c></summary>
    private static Currency GetCurrencyArgument(IInvocationOperation invocation) => invocation.Arguments
        .Where(x => x.Value.Type?.SpecialType == SpecialType.System_String)
        .Select(x => GetCurrency(GetName(x.Value)))
        .FirstOrDefault(x => x != Currency.Unknown);

    /// <summary><c>var converted = amount * rate; return Round(converted, storeCurrency);</c></summary>
    private static Currency GetCurrencyItIsRoundedTo(IVariableDeclaratorOperation local) => GetRoot(local).Descendants()
        .OfType<ILocalReferenceOperation>()
        .Where(x => SymbolEqualityComparer.Default.Equals(x.Local, local.Symbol))
        .Select(x => x.Parent is IArgumentOperation { Parent: IInvocationOperation invocation } ? GetCurrencyArgument(invocation) : Currency.Unknown)
        .FirstOrDefault(x => x != Currency.Unknown);

    /// <summary>The sum of weighted rates and a rate derived from two rates are not amounts.</summary>
    private static Currency GetTargetCurrency(string? name) =>
        name is not null && Has(name, "Rate") ? Currency.NotAnAmount : GetCurrency(name);

    private static Currency GetCurrency(string? name) => name switch
    {
        null => Currency.Unknown,
        _ when HasStoreWord(name) => Currency.Store,
        _ when Has(name, "Display") || Has(name, "Presentment") => Currency.Presentment,
        _ => Currency.Unknown
    };

    /// <summary>True for <c>storeAmount</c> and <c>TotalInStoreCurrency</c>, but not for <c>StorefrontDisplayContext</c>.</summary>
    private static bool HasStoreWord(string name)
    {
        for (var index = name.IndexOf("store", StringComparison.OrdinalIgnoreCase); index >= 0; index = name.IndexOf("store", index + 1, StringComparison.OrdinalIgnoreCase))
        {
            var end = index + 5;
            if (end == name.Length || !char.IsLower(name[end]))
            {
                return true;
            }
        }

        return false;
    }

    private static string? GetName(IOperation? operation) => operation switch
    {
        IConversionOperation conversion => GetName(conversion.Operand),
        IParenthesizedOperation parenthesized => GetName(parenthesized.Operand),
        IPropertyReferenceOperation { Property.Name: "Value", Instance: { } nullable }
            when nullable.Type?.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T => GetName(nullable),
        IPropertyReferenceOperation { Property.Name: "CurrencyCode", Instance.Type.Name: { } owner } => owner,
        IMemberReferenceOperation member => member.Member.Name,
        ILocalReferenceOperation local => local.Local.Name,
        IParameterReferenceOperation parameter => parameter.Parameter.Name,
        _ => null
    };

    private static bool Has(string value, string word) => value.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0;
}
