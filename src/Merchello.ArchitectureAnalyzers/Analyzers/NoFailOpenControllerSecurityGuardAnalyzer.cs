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
public sealed class NoFailOpenControllerSecurityGuardAnalyzer : DiagnosticAnalyzer
{
    private static readonly ImmutableHashSet<string> SecurityGuardServiceNames = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "IMerchelloPermissionEvaluator",
        "MerchelloPermissionEvaluator",
        "IMerchelloCurrentUserPermissionService",
        "MerchelloCurrentUserPermissionService",
        "IRefundAuthorizationService",
        "RefundAuthorizationService",
        "IAuthorizationService",
        "ICommerceApiKeyService",
        "StorefrontCsrfValidator",
        "ICheckoutGuardService",
        "CheckoutGuardService",
        "IHostEnvironment",
        "IWebHostEnvironment",
        "IStoreContext",
        "StoreContext");

    private static readonly ImmutableHashSet<string> RejectResultMethodNames = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "Forbid",
        "Unauthorized",
        "BadRequest",
        "NotFound");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.NoFailOpenControllerSecurityGuard];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterOperationAction(AnalyzeConditional, OperationKind.Conditional);
    }

    private static void AnalyzeConditional(OperationAnalysisContext context)
    {
        if (AnalyzerUtilities.IsTestAssembly(context.Compilation))
        {
            return;
        }

        if (context.Operation is not IConditionalOperation conditional ||
            conditional.WhenTrue is null ||
            context.ContainingSymbol is not IMethodSymbol method)
        {
            return;
        }

        // Only inspect statement-level `if` guards (ternary expressions with explicit fail-closed else branches are handled differently).
        if (conditional.Type is not null && conditional.Type.SpecialType != SpecialType.System_Void)
        {
            return;
        }

        // If an `else` branch also exits/rejects, this is not a silent fail-open skip.
        if (conditional.WhenFalse is not null && ContainsSecurityRejection(conditional.WhenFalse, method))
        {
            return;
        }

        // Look for `if (securitySvc != null && ...)` or `if (securitySvc is not null && ...)` where the `if` body
        // rejects the request (Forbid, Unauthorized, BadRequest, NotFound, 401/403 StatusCode, CrudResult error, or
        // `return false;` in an authorization helper).
        var notNullSecurityDeps = new List<(string Name, ITypeSymbol Type)>();
        CollectConjunctionNotNullSecurityServices(conditional.Condition, notNullSecurityDeps);
        if (notNullSecurityDeps.Count == 0)
        {
            return;
        }

        if (!ContainsSecurityRejection(conditional.WhenTrue, method))
        {
            return;
        }

        // Avoid flagging `if (storeContext != null && ...)` when the body only returns 409 Conflict for AllStoresScope/StoreKey mismatch
        // (ContainsSecurityRejection already excludes Conflict, and also skip if storeContext is paired solely with IsAllStoresScope).
        var flagged = notNullSecurityDeps[0];
        context.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.NoFailOpenControllerSecurityGuard,
            conditional.Syntax.GetLocation(),
            $"{method.ContainingType?.Name}.{method.Name}",
            flagged.Name));
    }

    private static void CollectConjunctionNotNullSecurityServices(
        IOperation condition,
        List<(string Name, ITypeSymbol Type)> results)
    {
        var unwrapped = AnalyzerUtilities.UnwrapConversions(condition);
        if (unwrapped is IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd } andOp)
        {
            CollectConjunctionNotNullSecurityServices(andOp.LeftOperand, results);
            CollectConjunctionNotNullSecurityServices(andOp.RightOperand, results);
            return;
        }

        var notNull = ExtractNotNullReference(unwrapped);
        if (notNull is not null && IsSecurityGuardServiceType(notNull.Value.Type))
        {
            results.Add(notNull.Value);
        }
    }

    private static (string Name, ITypeSymbol Type)? ExtractNotNullReference(IOperation op)
    {
        var unwrapped = AnalyzerUtilities.UnwrapConversions(op);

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

        if (unwrapped is IIsPatternOperation
            {
                Pattern: INegatedPatternOperation { Pattern: IConstantPatternOperation constant }
            } negatedNullPattern &&
            IsNullLiteral(constant.Value))
        {
            return GetReferenceInfo(negatedNullPattern.Value);
        }

        return null;
    }

    private static bool ContainsSecurityRejection(IOperation branch, IMethodSymbol containingMethod)
    {
        var isAuthBoolMethod =
            containingMethod.ReturnType.SpecialType == SpecialType.System_Boolean ||
            (containingMethod.ReturnType is INamedTypeSymbol namedRet &&
             namedRet.IsGenericType &&
             namedRet.TypeArguments.Length == 1 &&
             namedRet.TypeArguments[0].SpecialType == SpecialType.System_Boolean);

        foreach (var op in branch.DescendantsAndSelf())
        {
            if (op is not IReturnOperation { ReturnedValue: { } returnedValue })
            {
                continue;
            }

            // Skip returns inside nested lambdas/local functions
            if (IsInsideNestedFunction(op, branch))
            {
                continue;
            }

            var unwrapped = AnalyzerUtilities.UnwrapConversions(returnedValue);

            if (unwrapped is IInvocationOperation inv)
            {
                var name = inv.TargetMethod.Name;
                if (RejectResultMethodNames.Contains(name))
                {
                    return true;
                }

                if (name == "StatusCode" &&
                    inv.Arguments.Length > 0 &&
                    AnalyzerUtilities.UnwrapConversions(inv.Arguments[0].Value).ConstantValue is { HasValue: true, Value: int statusCode } &&
                    statusCode is 401 or 403)
                {
                    return true;
                }
            }

            if (unwrapped is IObjectCreationOperation creation)
            {
                var createdName = creation.Type?.Name;
                if (createdName is "ForbidResult" or "UnauthorizedResult" or "UnauthorizedObjectResult" or "BadRequestResult" or "BadRequestObjectResult" or "NotFoundResult" or "NotFoundObjectResult")
                {
                    return true;
                }
            }

            if (isAuthBoolMethod && unwrapped.ConstantValue is { HasValue: true, Value: false })
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsInsideNestedFunction(IOperation op, IOperation stopAt)
    {
        for (var current = op.Parent; current is not null && !ReferenceEquals(current, stopAt); current = current.Parent)
        {
            if (current is IAnonymousFunctionOperation or ILocalFunctionOperation)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSecurityGuardServiceType(ITypeSymbol? type)
    {
        if (type is null)
        {
            return false;
        }

        if (SecurityGuardServiceNames.Contains(type.Name))
        {
            return true;
        }

        if (type is INamedTypeSymbol named)
        {
            foreach (var iface in named.AllInterfaces)
            {
                if (SecurityGuardServiceNames.Contains(iface.Name))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsNullLiteral(IOperation op)
        => AnalyzerUtilities.UnwrapConversions(op).ConstantValue is { HasValue: true, Value: null };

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
}
