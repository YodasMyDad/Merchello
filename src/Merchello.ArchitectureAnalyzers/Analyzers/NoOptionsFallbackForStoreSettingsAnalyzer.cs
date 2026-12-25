using System;
using System.Collections.Immutable;
using System.Linq;
using Merchello.ArchitectureAnalyzers.Diagnostics;
using Merchello.ArchitectureAnalyzers.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Merchello.ArchitectureAnalyzers.Analyzers;

/// <summary>
/// Finds a failed read of the store's settings that is caught and replaced by appsettings, and cached settings that are
/// used without reading them when there are none.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class NoOptionsFallbackForStoreSettingsAnalyzer : DiagnosticAnalyzer
{
    private const string CachedRead = "TryGetCachedRuntimeSettings";

    private static readonly ImmutableHashSet<string> ReadMethods = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "GetRuntimeSettings",
        "GetRuntimeSettingsAsync",
        "GetStoreConfiguration",
        "GetStoreConfigurationAsync",
        "GetCachedOrReadRuntimeSettings",
        CachedRead);

    /// <summary>The types that appsettings can fill in for the store's own settings.</summary>
    private static readonly ImmutableHashSet<string> SettingsTypes = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "MerchelloSettings",
        "StoreSettings",
        "CheckoutSettings",
        "AbandonedCheckoutSettings",
        "InvoiceReminderSettings",
        "EmailSettings",
        "ProtocolSettings",
        "UcpSettings",
        "MerchelloStoreRuntimeSettings",
        "StoreConfigurationDto");

    private static readonly ImmutableHashSet<string> CaughtTypes = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "Object",
        "Exception",
        "SystemException",
        "InvalidOperationException",
        "StoreSettingsUnavailableException");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.NoOptionsFallbackForStoreSettings];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterOperationAction(AnalyzeInvocation, OperationKind.Invocation);
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context)
    {
        var invocation = (IInvocationOperation)context.Operation;
        if (!ReadMethods.Contains(invocation.TargetMethod.Name) ||
            !IsStoreSettingsRead(invocation.TargetMethod) ||
            AnalyzerUtilities.IsTestAssembly(context.Compilation) ||
            IsStoreSettingsCode(context.ContainingSymbol))
        {
            return;
        }

        if (invocation.TargetMethod.Name == CachedRead && !IsFollowedByARead(invocation))
        {
            Report(context, invocation, "returns null when the settings were never read; use GetCachedOrReadRuntimeSettings");
            return;
        }

        if (FindSwallowingTry(invocation) is not { } swallowingTry)
        {
            return;
        }

        if (ReturnsSettings(invocation, context.ContainingSymbol) || UsesOptionsOutside(swallowingTry))
        {
            Report(context, invocation, "is caught and replaced by settings from appsettings");
        }
        else if (OnlyReadsSettings(swallowingTry) || KeepsOldValue(invocation, swallowingTry))
        {
            Report(context, invocation, "is caught, so the code goes on without the store's own settings");
        }
    }

    private static void Report(OperationAnalysisContext context, IInvocationOperation invocation, string problem) =>
        context.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.NoOptionsFallbackForStoreSettings,
            invocation.Syntax.GetLocation(),
            invocation.TargetMethod.Name,
            problem));

    private static bool IsStoreSettingsRead(IMethodSymbol method)
    {
        var type = method.ContainingType;
        return type.Name == "StoreSettingsReadExtensions" || IsStoreSettingsService(type);
    }

    private static bool IsStoreSettingsService(INamedTypeSymbol type) =>
        type.Name == "IMerchelloStoreSettingsService" ||
        type.AllInterfaces.Any(x => x.Name == "IMerchelloStoreSettingsService");

    private static bool IsStoreSettingsCode(ISymbol symbol) =>
        symbol.ContainingType is { } type &&
        (type.Name == "StoreSettingsReadExtensions" || IsStoreSettingsService(type));

    /// <summary>True for <c>TryGetCachedRuntimeSettings() ?? await GetRuntimeSettingsAsync()</c>.</summary>
    private static bool IsFollowedByARead(IInvocationOperation cachedRead)
    {
        IOperation operation = cachedRead;
        while (operation.Parent is IConversionOperation conversion)
        {
            operation = conversion;
        }

        return operation.Parent is ICoalesceOperation coalesce &&
               coalesce.Value == operation &&
               coalesce.WhenNull.DescendantsAndSelf()
                   .OfType<IInvocationOperation>()
                   .Any(x => x.TargetMethod.Name != CachedRead &&
                             ReadMethods.Contains(x.TargetMethod.Name) &&
                             IsStoreSettingsRead(x.TargetMethod));
    }

    private static ITryOperation? FindSwallowingTry(IOperation read)
    {
        var child = read;
        for (var parent = read.Parent; parent is not null; child = parent, parent = parent.Parent)
        {
            if (parent is ITryOperation tryOperation &&
                tryOperation.Body == child &&
                tryOperation.Catches.FirstOrDefault(CatchesFailedRead) is { } handler)
            {
                if (!AlwaysThrows(handler.Handler))
                {
                    return tryOperation;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// A throw in a branch leaves other branches that go on. <c>if (!IsMissingTable(ex)) throw;</c> is enough, because
    /// only the recognised error goes on.
    /// </summary>
    private static bool AlwaysThrows(IOperation? operation) => operation switch
    {
        IThrowOperation => true,
        IExpressionStatementOperation statement => AlwaysThrows(statement.Operation),
        IBlockOperation block => block.Operations.Any(AlwaysThrows),
        IConditionalOperation condition => AlwaysThrows(condition.WhenTrue) &&
            (AlwaysThrows(condition.WhenFalse) ||
             condition.Condition is IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } not && RecognisesOtherError(not.Operand)),
        _ => false
    };

    /// <summary>
    /// True when a variable from before the try gets its value from the settings, and the code after the try uses it
    /// although the read failed.
    /// </summary>
    private static bool KeepsOldValue(IInvocationOperation read, ITryOperation tryOperation)
    {
        if (tryOperation.Catches.First(CatchesFailedRead).Handler.Descendants()
            .Any(x => x is IReturnOperation or IBranchOperation))
        {
            return false;
        }

        ILocalSymbol? settings = null;
        for (var parent = read.Parent; parent is not null && settings is null && parent != tryOperation.Body; parent = parent.Parent)
        {
            settings = (parent as IVariableDeclaratorOperation)?.Symbol;
        }

        IOperation root = tryOperation;
        while (root.Parent is not null)
        {
            root = root.Parent;
        }

        // A value that another method made of the settings is a result of the work, not the settings
        return tryOperation.Body.Descendants()
            .OfType<ISimpleAssignmentOperation>()
            .Where(x => x.Value.DescendantsAndSelf().Any(value =>
                            value == read ||
                            (settings is not null && value is ILocalReferenceOperation reference &&
                             SymbolEqualityComparer.Default.Equals(reference.Local, settings))) &&
                        x.Value.DescendantsAndSelf().OfType<IInvocationOperation>().All(IsRead))
            .Select(x => (x.Target as ILocalReferenceOperation)?.Local)
            .Any(local => local is not null &&
                          !local.DeclaringSyntaxReferences.Any(x => tryOperation.Syntax.Span.Contains(x.Span)) &&
                          root.Descendants().OfType<ILocalReferenceOperation>().Any(x =>
                              SymbolEqualityComparer.Default.Equals(x.Local, local) &&
                              x.Syntax.SpanStart > tryOperation.Syntax.Span.End));
    }

    private static bool IsRead(IInvocationOperation call) =>
        ReadMethods.Contains(call.TargetMethod.Name) && IsStoreSettingsRead(call.TargetMethod);

    /// <summary>
    /// A try that does nothing but read settings is there to go on without them. When it also covers the work that
    /// needs them, the catch reports a failure of that work.
    /// </summary>
    private static bool OnlyReadsSettings(ITryOperation tryOperation) =>
        tryOperation.Body.Descendants()
            .OfType<IAwaitOperation>()
            .All(x => x.Operation.DescendantsAndSelf()
                .OfType<IInvocationOperation>()
                .Any(IsRead));

    private static bool CatchesFailedRead(ICatchClauseOperation handler)
    {
        if (!CaughtTypes.Contains(handler.ExceptionType?.Name ?? "Object"))
        {
            return false;
        }

        // A filter such as "when (ex is not OperationCanceledException)" still catches a failed read
        return handler.ExceptionType?.Name == "StoreSettingsUnavailableException" || !RecognisesOtherError(handler.Filter);
    }

    /// <summary>
    /// True for a call such as <c>IsMissingTable(ex)</c>. Another method, such as one that writes a log, says nothing
    /// about the error.
    /// </summary>
    private static bool RecognisesOtherError(IOperation? condition) => condition switch
    {
        IInvocationOperation call => call.TargetMethod.Name.StartsWith("Is", StringComparison.Ordinal),
        IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalOr } or =>
            RecognisesOtherError(or.LeftOperand) && RecognisesOtherError(or.RightOperand),
        IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd } and =>
            RecognisesOtherError(and.LeftOperand) || RecognisesOtherError(and.RightOperand),
        _ => false
    };

    private static bool ReturnsSettings(IOperation operation, ISymbol containingSymbol)
    {
        for (var parent = operation.Parent; parent is not null; parent = parent.Parent)
        {
            switch (parent)
            {
                case ILocalFunctionOperation localFunction:
                    return ContainsSettings(localFunction.Symbol.ReturnType);
                case IAnonymousFunctionOperation lambda:
                    return ContainsSettings(lambda.Symbol.ReturnType);
            }
        }

        return containingSymbol is IMethodSymbol method && ContainsSettings(method.ReturnType);
    }

    private static bool ContainsSettings(ITypeSymbol? type) =>
        type is INamedTypeSymbol named &&
        (SettingsTypes.Contains(named.Name) ||
         named.TypeArguments.Any(ContainsSettings) ||
         (named.IsTupleType && named.TupleElements.Any(x => ContainsSettings(x.Type))));

    /// <summary>
    /// Options used inside the try belong to "no settings service is registered", which is not a failed read.
    /// </summary>
    private static bool UsesOptionsOutside(ITryOperation tryOperation)
    {
        IOperation root = tryOperation;
        while (root.Parent is not null)
        {
            root = root.Parent;
        }

        return root.Descendants().Any(x =>
            IsOptionsSettings(x) &&
            !tryOperation.Body.Syntax.Span.Contains(x.Syntax.Span) &&
            (x.Syntax.SpanStart > tryOperation.Syntax.SpanStart || IsKeptForLater(x)));
    }

    /// <summary>Before the try, options only matter when they are put in a variable, such as <c>var fallback</c>.</summary>
    private static bool IsKeptForLater(IOperation operation)
    {
        for (var parent = operation.Parent; parent is not null and not IBlockOperation; parent = parent.Parent)
        {
            if (parent is IVariableDeclaratorOperation or IAssignmentOperation)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsOptionsSettings(IOperation operation) => operation switch
    {
        IFieldReferenceOperation field => SettingsTypes.Contains(field.Field.Type.Name) || IsOptions(field.Field.Type),
        IParameterReferenceOperation parameter => IsOptions(parameter.Parameter.Type),
        IPropertyReferenceOperation property => IsOptions(property.Property.ContainingType),
        _ => false
    };

    private static bool IsOptions(ITypeSymbol? type) =>
        type is INamedTypeSymbol { Name: "IOptions" or "IOptionsMonitor" or "IOptionsSnapshot" } named &&
        named.TypeArguments.Any(ContainsSettings);
}
