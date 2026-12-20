using System;
using System.Collections.Generic;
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
        "IMerchelloPermissionEvaluator",
        "MerchelloPermissionEvaluator",
        "IRefundAuthorizationService",
        "RefundAuthorizationService",
        "IAuthorizationService",
        "ICustomerService",
        "IMerchelloMultiStoreService",
        "StorefrontCsrfValidator",
        "ICommerceApiKeyService",
        "ICheckoutGuardService",
        "CheckoutGuardService");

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
        context.RegisterOperationAction(AnalyzeBlock, OperationKind.Block);
        context.RegisterOperationAction(AnalyzeReturn, OperationKind.Return);
        context.RegisterOperationAction(AnalyzeNotFalseComparison, OperationKind.Binary, OperationKind.IsPattern);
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

        var isAuthHandler = IsAuthorizationHandlerMethod(method);
        if (!IsBooleanReturningMethod(method) && !isAuthHandler)
        {
            return;
        }

        var isAuthMethod = isAuthHandler || IsAuthorizationMethodName(method.Name);

        // A returned ternary (`=> svc == null ? true : svc.HasPermission(...)`) fails open through its value
        // branches; statement-form `if` branches fail open through their return statements.
        var isReturnedTernary = IsReturnedValueOfContainingMethod(conditional);

        // 1. Direct null check (including inside `||` or `&&`, e.g., `if (multiStoreService == null || isAdmin) return true;`)
        if (conditional.WhenTrue is not null && BranchFailsOpen(conditional.WhenTrue, isAuthHandler, isReturnedTernary))
        {
            var nullCheckedSymbols = new List<(string Name, ITypeSymbol Type)>();
            CollectNullCheckedSymbols(conditional.Condition, nullCheckedSymbols);

            foreach (var nullChecked in nullCheckedSymbols)
            {
                if (IsRelevantSecurityDependency(nullChecked.Type, isAuthMethod))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.NoFailOpenNullServiceAuthorization,
                        conditional.Syntax.GetLocation(),
                        $"{method.ContainingType?.Name}.{method.Name}",
                        nullChecked.Name));
                    return;
                }
            }
        }

        // 2. Inverted not-null check with fail-open `else` branch: `if (service is not null) return ...; else return true;`
        if (conditional.WhenFalse is not null && BranchFailsOpen(conditional.WhenFalse, isAuthHandler, isReturnedTernary))
        {
            var notNullChecked = ExtractNotNullCheckedSymbol(conditional.Condition);
            if (notNullChecked is not null && IsRelevantSecurityDependency(notNullChecked.Value.Type, isAuthMethod))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.NoFailOpenNullServiceAuthorization,
                    conditional.Syntax.GetLocation(),
                    $"{method.ContainingType?.Name}.{method.Name}",
                    notNullChecked.Value.Name));
            }
        }
    }

    private static void AnalyzeBlock(OperationAnalysisContext context)
    {
        if (AnalyzerUtilities.IsTestAssembly(context.Compilation))
        {
            return;
        }

        if (context.Operation is not IBlockOperation block ||
            context.ContainingSymbol is not IMethodSymbol method)
        {
            return;
        }

        var isAuthHandler = IsAuthorizationHandlerMethod(method);
        if (!IsBooleanReturningMethod(method) && !isAuthHandler)
        {
            return;
        }

        var isAuthMethod = isAuthHandler || IsAuthorizationMethodName(method.Name);
        var statements = block.Operations;

        // Catch inverted guard fallthrough:
        // `if (service is not null) { return service.HasPermission(...); } return true;`
        for (var i = 0; i < statements.Length - 1; i++)
        {
            if (statements[i] is not IConditionalOperation conditional ||
                conditional.WhenFalse is not null ||
                conditional.WhenTrue is null ||
                !BranchAlwaysExits(conditional.WhenTrue))
            {
                continue;
            }

            var notNullChecked = ExtractNotNullCheckedSymbol(conditional.Condition);
            if (notNullChecked is null || !IsRelevantSecurityDependency(notNullChecked.Value.Type, isAuthMethod))
            {
                continue;
            }

            if (RemainingStatementsFailOpen(statements, i + 1, isAuthHandler))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.NoFailOpenNullServiceAuthorization,
                    conditional.Syntax.GetLocation(),
                    $"{method.ContainingType?.Name}.{method.Name}",
                    notNullChecked.Value.Name));
            }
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
        // AND async forms: `permissionService?.HasPermissionAsync(...) ?? Task.FromResult(true)` / `ValueTask.FromResult(true)` / `new ValueTask<bool>(true)`
        if (!IsTrueReturnValue(coalesce.WhenNull))
        {
            return;
        }

        var conditionalAccess = AnalyzerUtilities.UnwrapConversions(coalesce.Value) as IConditionalAccessOperation;
        if (conditionalAccess is null || !IsFailOpenConditionalAccessTarget(conditionalAccess, method))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.NoFailOpenNullServiceAuthorization,
            coalesce.Syntax.GetLocation(),
            $"{method.ContainingType?.Name}.{method.Name}",
            conditionalAccess.Operation.Syntax.ToString()));
    }

    private static void AnalyzeReturn(OperationAnalysisContext context)
    {
        if (AnalyzerUtilities.IsTestAssembly(context.Compilation))
        {
            return;
        }

        if (context.Operation is not IReturnOperation { ReturnedValue: not null } ret ||
            context.ContainingSymbol is not IMethodSymbol method ||
            !IsBooleanReturningMethod(method) ||
            !BelongsToContainingMethod(ret))
        {
            return;
        }

        // Catch `=> svc is null || svc.HasPermission(...)`: a null check on any `||` operand of the returned
        // value makes the method return true when the security dependency is missing.
        var returned = AnalyzerUtilities.UnwrapConversions(ret.ReturnedValue);
        if (returned is not IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalOr })
        {
            return;
        }

        var nullCheckedSymbols = new List<(string Name, ITypeSymbol Type)>();
        CollectDisjunctionNullCheckedSymbols(returned, nullCheckedSymbols);

        var isAuthMethod = IsAuthorizationMethodName(method.Name);
        foreach (var nullChecked in nullCheckedSymbols)
        {
            if (IsRelevantSecurityDependency(nullChecked.Type, isAuthMethod))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.NoFailOpenNullServiceAuthorization,
                    returned.Syntax.GetLocation(),
                    $"{method.ContainingType?.Name}.{method.Name}",
                    nullChecked.Name));
                return;
            }
        }
    }

    private static void AnalyzeNotFalseComparison(OperationAnalysisContext context)
    {
        if (AnalyzerUtilities.IsTestAssembly(context.Compilation) ||
            context.ContainingSymbol is not IMethodSymbol method)
        {
            return;
        }

        // Catch `svc?.HasPermission(...) != false` and `svc?.HasPermission(...) is not false`: both evaluate to
        // true when `svc` is null.
        var compared = context.Operation switch
        {
            IBinaryOperation { OperatorKind: BinaryOperatorKind.NotEquals } binary when IsFalseLiteral(binary.RightOperand)
                => binary.LeftOperand,
            IBinaryOperation { OperatorKind: BinaryOperatorKind.NotEquals } binary when IsFalseLiteral(binary.LeftOperand)
                => binary.RightOperand,
            IIsPatternOperation { Pattern: INegatedPatternOperation { Pattern: IConstantPatternOperation constant } } isPattern
                when IsFalseLiteral(constant.Value)
                => isPattern.Value,
            _ => null
        };

        if (compared is null ||
            AnalyzerUtilities.UnwrapConversions(compared) is not IConditionalAccessOperation conditionalAccess ||
            !IsFailOpenConditionalAccessTarget(conditionalAccess, method))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.NoFailOpenNullServiceAuthorization,
            context.Operation.Syntax.GetLocation(),
            $"{method.ContainingType?.Name}.{method.Name}",
            conditionalAccess.Operation.Syntax.ToString()));
    }

    private static bool IsFailOpenConditionalAccessTarget(IConditionalAccessOperation conditionalAccess, IMethodSymbol method)
    {
        if (conditionalAccess.WhenNotNull is not IInvocationOperation)
        {
            return false;
        }

        var targetType = conditionalAccess.Operation.Type;
        return IsSecurityServiceType(targetType) ||
               (IsAuthorizationMethodName(method.Name) && LooksLikeServiceType(targetType));
    }

    private static bool IsFalseLiteral(IOperation op)
        => AnalyzerUtilities.UnwrapConversions(op).ConstantValue is { HasValue: true, Value: false };

    private static bool IsReturnedValueOfContainingMethod(IOperation operation)
    {
        var parent = operation.Parent;
        while (parent is IConversionOperation or IParenthesizedOperation)
        {
            parent = parent.Parent;
        }

        return parent is IReturnOperation ret && BelongsToContainingMethod(ret);
    }

    private static bool BelongsToContainingMethod(IOperation operation)
    {
        for (var current = operation.Parent; current is not null; current = current.Parent)
        {
            if (current is IAnonymousFunctionOperation or ILocalFunctionOperation)
            {
                return false;
            }
        }

        return true;
    }

    private static void CollectDisjunctionNullCheckedSymbols(IOperation operand, List<(string Name, ITypeSymbol Type)> results)
    {
        var unwrapped = AnalyzerUtilities.UnwrapConversions(operand);
        if (unwrapped is IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalOr } disjunction)
        {
            CollectDisjunctionNullCheckedSymbols(disjunction.LeftOperand, results);
            CollectDisjunctionNullCheckedSymbols(disjunction.RightOperand, results);
            return;
        }

        var single = ExtractNullCheckedSymbol(unwrapped);
        if (single is not null)
        {
            results.Add(single.Value);
        }
    }

    private static bool IsRelevantSecurityDependency(ITypeSymbol type, bool isAuthMethod)
    {
        if (IsSecurityServiceType(type))
        {
            return true;
        }

        return isAuthMethod && LooksLikeServiceType(type);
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

    private static bool IsAuthorizationHandlerMethod(IMethodSymbol method)
    {
        if (method.Name is not ("HandleRequirementAsync" or "HandleAsync"))
        {
            return false;
        }

        var current = method.ContainingType;
        while (current is not null)
        {
            if (current.Name is "AuthorizationHandler" or "IAuthorizationHandler")
            {
                return true;
            }

            foreach (var iface in current.AllInterfaces)
            {
                if (iface.Name == "IAuthorizationHandler")
                {
                    return true;
                }
            }

            current = current.BaseType;
        }

        return false;
    }

    private static bool IsAuthorizationMethodName(string methodName)
    {
        foreach (var prefix in AuthMethodNamePrefixes)
        {
            // The prefix must end on a word boundary: `CanRefund`/`HasAccess` are authorization checks,
            // `CancelSubscriptionAsync`/`HashMatches` are not.
            if (methodName.StartsWith(prefix, StringComparison.Ordinal) &&
                (methodName.Length == prefix.Length || !char.IsLower(methodName[prefix.Length])))
            {
                return true;
            }
        }

        return false;
    }

    private static void CollectNullCheckedSymbols(IOperation condition, List<(string Name, ITypeSymbol Type)> results)
    {
        var unwrapped = AnalyzerUtilities.UnwrapConversions(condition);

        if (unwrapped is IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalOr or BinaryOperatorKind.ConditionalAnd } logical)
        {
            CollectNullCheckedSymbols(logical.LeftOperand, results);
            CollectNullCheckedSymbols(logical.RightOperand, results);
            return;
        }

        var single = ExtractNullCheckedSymbol(unwrapped);
        if (single is not null)
        {
            results.Add(single.Value);
        }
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

        // `svc is not { } s` / `svc is not IFoo f` (where `svc` is already an IFoo) are null checks.
        if (unwrapped is IIsPatternOperation { Pattern: INegatedPatternOperation negated } negatedIsPattern &&
            MatchesAnyNonNullValue(negated.Pattern))
        {
            return GetReferenceInfo(negatedIsPattern.Value);
        }

        return null;
    }

    private static bool MatchesAnyNonNullValue(IPatternOperation pattern)
        => pattern switch
        {
            IRecursivePatternOperation recursive
                => recursive.PropertySubpatterns.IsEmpty &&
                   recursive.DeconstructionSubpatterns.IsEmpty &&
                   (recursive.MatchedType is null || IsSameType(recursive.MatchedType, recursive.InputType)),
            IDeclarationPatternOperation declaration
                => declaration.MatchedType is not null && IsSameType(declaration.MatchedType, declaration.InputType),
            ITypePatternOperation typePattern
                => IsSameType(typePattern.MatchedType, typePattern.InputType),
            _ => false
        };

    private static bool IsSameType(ITypeSymbol matched, ITypeSymbol input)
        => SymbolEqualityComparer.Default.Equals(matched, input);

    private static (string Name, ITypeSymbol Type)? ExtractNotNullCheckedSymbol(IOperation condition)
    {
        var unwrapped = AnalyzerUtilities.UnwrapConversions(condition);

        if (unwrapped is IBinaryOperation { OperatorKind: BinaryOperatorKind.NotEquals } binary)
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
            isPattern.Pattern is INegatedPatternOperation negatedPattern &&
            negatedPattern.Pattern is IConstantPatternOperation constPattern &&
            IsNullLiteral(constPattern.Value))
        {
            return GetReferenceInfo(isPattern.Value);
        }

        // `svc is { } s` / `svc is IFoo f` (where `svc` is already an IFoo) are not-null checks.
        if (unwrapped is IIsPatternOperation positiveIsPattern &&
            MatchesAnyNonNullValue(positiveIsPattern.Pattern))
        {
            return GetReferenceInfo(positiveIsPattern.Value);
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

    private static bool BranchAlwaysExits(IOperation branch)
    {
        if (branch is IReturnOperation or IThrowOperation)
        {
            return true;
        }

        if (branch is IBlockOperation block && block.Operations.Length > 0)
        {
            var last = block.Operations[block.Operations.Length - 1];
            return last is IReturnOperation or IThrowOperation;
        }

        return false;
    }

    private static bool RemainingStatementsFailOpen(
        ImmutableArray<IOperation> statements,
        int startIndex,
        bool allowSucceed)
    {
        var sawSucceed = false;
        for (var i = startIndex; i < statements.Length; i++)
        {
            var stmt = statements[i];
            if (stmt is IConditionalOperation or ILoopOperation or ISwitchOperation)
            {
                return false;
            }

            if (allowSucceed && IsAuthorizationSucceedStatement(stmt))
            {
                sawSucceed = true;
                continue;
            }

            if (stmt is IReturnOperation ret)
            {
                return IsTrueReturnValue(ret.ReturnedValue) || (allowSucceed && sawSucceed);
            }
        }

        return allowSucceed && sawSucceed;
    }

    private static bool BranchFailsOpen(IOperation branch, bool allowSucceed, bool isValueBranch)
    {
        if (isValueBranch)
        {
            return IsTrueReturnValue(branch);
        }

        if (branch is IReturnOperation ret)
        {
            return IsTrueReturnValue(ret.ReturnedValue);
        }

        if (allowSucceed && IsAuthorizationSucceedStatement(branch))
        {
            return true;
        }

        if (branch is IBlockOperation block && block.Operations.Length > 0)
        {
            var sawSucceed = false;
            for (var i = 0; i < block.Operations.Length; i++)
            {
                var stmt = block.Operations[i];
                if (stmt is IConditionalOperation or ILoopOperation or ISwitchOperation)
                {
                    return false;
                }

                if (allowSucceed && IsAuthorizationSucceedStatement(stmt))
                {
                    sawSucceed = true;
                    continue;
                }

                if (i == block.Operations.Length - 1)
                {
                    if (stmt is IReturnOperation finalRet)
                    {
                        return IsTrueReturnValue(finalRet.ReturnedValue) || (allowSucceed && sawSucceed);
                    }

                    return allowSucceed && sawSucceed;
                }
            }
        }

        return false;
    }

    private static bool IsAuthorizationSucceedStatement(IOperation stmt)
    {
        var unwrapped = stmt is IExpressionStatementOperation exprStmt ? exprStmt.Operation : stmt;
        if (unwrapped is IInvocationOperation invocation &&
            invocation.TargetMethod.Name == "Succeed" &&
            invocation.Instance?.Type?.Name == "AuthorizationHandlerContext")
        {
            return true;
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

        // Catch `Task.FromResult(true)` and `ValueTask.FromResult(true)`
        if (unwrapped is IInvocationOperation invocation &&
            invocation.TargetMethod.Name == "FromResult" &&
            invocation.Arguments.Length == 1 &&
            invocation.Arguments[0].Value.ConstantValue is { HasValue: true, Value: true })
        {
            return true;
        }

        // Catch `new ValueTask<bool>(true)`
        if (unwrapped is IObjectCreationOperation creation &&
            creation.Type is INamedTypeSymbol createdType &&
            createdType.ConstructedFrom.ToDisplayString() == "System.Threading.Tasks.ValueTask<TResult>" &&
            creation.Arguments.Length == 1 &&
            creation.Arguments[0].Value.ConstantValue is { HasValue: true, Value: true })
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
               name.EndsWith("Evaluator", StringComparison.Ordinal) ||
               name.EndsWith("Validator", StringComparison.Ordinal) ||
               name.EndsWith("Guard", StringComparison.Ordinal) ||
               name.EndsWith("Provider", StringComparison.Ordinal) ||
               name.EndsWith("Manager", StringComparison.Ordinal) ||
               name.EndsWith("Limiter", StringComparison.Ordinal);
    }
}
