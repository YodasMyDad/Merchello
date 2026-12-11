using System;
using System.Collections.Immutable;
using Merchello.ArchitectureAnalyzers.Diagnostics;
using Merchello.ArchitectureAnalyzers.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Merchello.ArchitectureAnalyzers.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class NoFailOpenNullServiceAuthorizationAnalyzer : DiagnosticAnalyzer
{
    private static readonly ImmutableHashSet<string> SecurityServiceNames = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "IMerchelloCurrentUserPermissionService",
        "MerchelloCurrentUserPermissionService",
        "IRefundAuthorizationService",
        "RefundAuthorizationService",
        "IAuthorizationService",
        "ICustomerService",
        "IMerchelloMultiStoreService");

    private static readonly string[] AuthMethodNamePrefixes =
    [
        "Can",
        "Has",
        "IsAuthorized",
        "Authorize",
        "ValidateWebhook",
        "VerifyOwnership",
        "CheckPermission",
        "EnsureAuthorized"
    ];

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.NoFailOpenNullServiceAuthorization];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterOperationAction(AnalyzeConditional, OperationKind.Conditional);
        context.RegisterOperationAction(AnalyzeCoalesce, OperationKind.Coalesce);
    }

    private static void AnalyzeConditional(OperationAnalysisContext context)
    {
        if (AnalyzerUtilities.IsTestAssembly(context.Compilation))
        {
            return;
        }

        if (context.Operation is not IConditionalOperation conditional ||
            context.ContainingSymbol is not IMethodSymbol method)
        {
            return;
        }

        if (!IsBooleanReturningMethod(method))
        {
            return;
        }

        var nullChecked = ExtractNullCheckedSymbol(conditional.Condition);
        if (nullChecked is null)
        {
            return;
        }

        var isAuthMethod = IsAuthorizationMethodName(method.Name);
        var isSecurityService = IsSecurityServiceType(nullChecked.Value.Type);
        if (!isSecurityService && !isAuthMethod)
        {
            return;
        }

        // Only flag when a security service or an auth method checks a dependency/service for null
        if (!isSecurityService && !LooksLikeServiceType(nullChecked.Value.Type))
        {
            return;
        }

        if (conditional.WhenTrue is not null && BranchImmediatelyReturnsTrue(conditional.WhenTrue))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.NoFailOpenNullServiceAuthorization,
                conditional.Syntax.GetLocation(),
                $"{method.ContainingType?.Name}.{method.Name}",
                nullChecked.Value.Name));
        }
    }

    private static void AnalyzeCoalesce(OperationAnalysisContext context)
    {
        if (AnalyzerUtilities.IsTestAssembly(context.Compilation))
        {
            return;
        }

        if (context.Operation is not ICoalesceOperation coalesce ||
            context.ContainingSymbol is not IMethodSymbol method)
        {
            return;
        }

        // Catch `permissionService?.HasPermission(...) ?? true`
        if (coalesce.WhenNull.ConstantValue is not { HasValue: true, Value: true })
        {
            return;
        }

        var conditionalAccess = AnalyzerUtilities.UnwrapConversions(coalesce.Value) as IConditionalAccessOperation;
        if (conditionalAccess is null || conditionalAccess.WhenNotNull is not IInvocationOperation)
        {
            return;
        }

        var targetType = conditionalAccess.Operation.Type;
        if (!IsSecurityServiceType(targetType) &&
            !(IsAuthorizationMethodName(method.Name) && LooksLikeServiceType(targetType)))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.NoFailOpenNullServiceAuthorization,
            coalesce.Syntax.GetLocation(),
            $"{method.ContainingType?.Name}.{method.Name}",
            conditionalAccess.Operation.Syntax.ToString()));
    }

    private static bool IsBooleanReturningMethod(IMethodSymbol method)
    {
        if (method.ReturnType.SpecialType == SpecialType.System_Boolean)
        {
            return true;
        }

        if (method.ReturnType is INamedTypeSymbol named &&
            named.IsGenericType &&
            named.TypeArguments.Length == 1 &&
            named.TypeArguments[0].SpecialType == SpecialType.System_Boolean)
        {
            var constructed = named.ConstructedFrom.ToDisplayString();
            return constructed is "System.Threading.Tasks.Task<TResult>" or "System.Threading.Tasks.ValueTask<TResult>";
        }

        return false;
    }

    private static bool IsAuthorizationMethodName(string methodName)
    {
        foreach (var prefix in AuthMethodNamePrefixes)
        {
            if (methodName.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static (string Name, ITypeSymbol Type)? ExtractNullCheckedSymbol(IOperation condition)
    {
        var unwrapped = AnalyzerUtilities.UnwrapConversions(condition);

        if (unwrapped is IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals } binary)
        {
            if (IsNullLiteral(binary.RightOperand))
            {
                return GetReferenceInfo(binary.LeftOperand);
            }

            if (IsNullLiteral(binary.LeftOperand))
            {
                return GetReferenceInfo(binary.RightOperand);
            }
        }

        if (unwrapped is IIsPatternOperation isPattern &&
            isPattern.Pattern is IConstantPatternOperation constPattern &&
            IsNullLiteral(constPattern.Value))
        {
            return GetReferenceInfo(isPattern.Value);
        }

        return null;
    }

    private static bool IsNullLiteral(IOperation op)
    {
        var unwrapped = AnalyzerUtilities.UnwrapConversions(op);
        return unwrapped.ConstantValue is { HasValue: true, Value: null };
    }

    private static (string Name, ITypeSymbol Type)? GetReferenceInfo(IOperation op)
    {
        var unwrapped = AnalyzerUtilities.UnwrapConversions(op);
        return unwrapped switch
        {
            IParameterReferenceOperation paramRef when paramRef.Type is not null => (paramRef.Parameter.Name, paramRef.Type),
            IFieldReferenceOperation fieldRef when fieldRef.Type is not null => (fieldRef.Field.Name, fieldRef.Type),
            IPropertyReferenceOperation propRef when propRef.Type is not null => (propRef.Property.Name, propRef.Type),
            ILocalReferenceOperation localRef when localRef.Type is not null => (localRef.Local.Name, localRef.Type),
            _ => null
        };
    }

    private static bool BranchImmediatelyReturnsTrue(IOperation branch)
    {
        if (branch is IReturnOperation ret)
        {
            return IsTrueReturnValue(ret.ReturnedValue);
        }

        if (branch is IBlockOperation block && block.Operations.Length == 1 &&
            block.Operations[0] is IReturnOperation singleRet)
        {
            return IsTrueReturnValue(singleRet.ReturnedValue);
        }

        return false;
    }

    private static bool IsTrueReturnValue(IOperation? value)
    {
        if (value is null)
        {
            return false;
        }

        var unwrapped = AnalyzerUtilities.UnwrapConversions(value);
        if (unwrapped.ConstantValue is { HasValue: true, Value: true })
        {
            return true;
        }

        // Also catch `Task.FromResult(true)`
        if (unwrapped is IInvocationOperation invocation &&
            invocation.TargetMethod.Name == "FromResult" &&
            invocation.Arguments.Length == 1 &&
            invocation.Arguments[0].Value.ConstantValue is { HasValue: true, Value: true })
        {
            return true;
        }

        return false;
    }

    private static bool IsSecurityServiceType(ITypeSymbol? type)
    {
        if (type is null)
        {
            return false;
        }

        if (SecurityServiceNames.Contains(type.Name))
        {
            return true;
        }

        if (type is INamedTypeSymbol named)
        {
            foreach (var iface in named.AllInterfaces)
            {
                if (SecurityServiceNames.Contains(iface.Name))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool LooksLikeServiceType(ITypeSymbol? type)
    {
        if (type is null || type.IsValueType || type.SpecialType == SpecialType.System_String)
        {
            return false;
        }

        var name = type.Name;
        return name.EndsWith("Service", StringComparison.Ordinal) ||
               name.EndsWith("Authorizer", StringComparison.Ordinal) ||
               name.EndsWith("Provider", StringComparison.Ordinal) ||
               name.EndsWith("Manager", StringComparison.Ordinal) ||
               name.EndsWith("Limiter", StringComparison.Ordinal);
    }
}
