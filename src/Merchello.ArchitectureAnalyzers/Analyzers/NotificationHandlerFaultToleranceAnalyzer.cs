using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Merchello.ArchitectureAnalyzers.Diagnostics;
using Merchello.ArchitectureAnalyzers.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Merchello.ArchitectureAnalyzers.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class NotificationHandlerFaultToleranceAnalyzer : DiagnosticAnalyzer
{
    // Notification types that are system-level (startup/migration/cache) where throwing is appropriate
    private static readonly string[] SystemNotificationTypes =
    [
        "UmbracoApplicationStartedNotification",
        "UmbracoApplicationStartingNotification",
        "MerchelloCacheRefresherNotification"
    ];

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.NotificationHandlerFaultTolerance];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSyntaxNodeAction(AnalyzeClassDeclaration, SyntaxKind.ClassDeclaration);
    }

    private static void AnalyzeClassDeclaration(SyntaxNodeAnalysisContext context)
    {
        if (context.Node is not ClassDeclarationSyntax classDecl)
        {
            return;
        }

        var classSymbol = context.SemanticModel.GetDeclaredSymbol(classDecl, context.CancellationToken);
        if (classSymbol is null)
        {
            return;
        }

        if (AnalyzerUtilities.IsTestAssembly(context.Compilation))
        {
            return;
        }

        // Collect all implemented INotificationAsyncHandler<T> and INotificationHandler<T> interfaces
        var asyncHandlerInterfaces = classSymbol.AllInterfaces
            .Where(i => i.Name == "INotificationAsyncHandler" && i.IsGenericType && i.TypeArguments.Length == 1)
            .ToList();

        var syncHandlerInterfaces = classSymbol.AllInterfaces
            .Where(i => i.Name == "INotificationHandler" && i.IsGenericType && i.TypeArguments.Length == 1)
            .ToList();

        if (asyncHandlerInterfaces.Count == 0 && syncHandlerInterfaces.Count == 0)
        {
            return;
        }

        var cancelableInterface = AnalyzerUtilities.GetType(
            context.Compilation,
            "Umbraco.Cms.Core.Notifications.ICancelableNotification");
        var systemExceptionType = AnalyzerUtilities.GetType(
            context.Compilation,
            "System.Exception");
        var operationCanceledExceptionType = AnalyzerUtilities.GetType(
            context.Compilation,
            "System.OperationCanceledException");

        // Find all HandleAsync / Handle methods (a handler may implement multiple notification interfaces)
        var handleMethods = classDecl.Members
            .OfType<MethodDeclarationSyntax>()
            .Where(m => m.Identifier.Text is "HandleAsync" or "Handle")
            .ToList();

        if (handleMethods.Count == 0)
        {
            return;
        }

        foreach (var handleMethod in handleMethods)
        {
            if (handleMethod.Body is null && handleMethod.ExpressionBody is null)
            {
                continue;
            }

            var methodSymbol = context.SemanticModel.GetDeclaredSymbol(handleMethod, context.CancellationToken);
            if (methodSymbol is null || methodSymbol.Parameters.Length == 0)
            {
                continue;
            }

            var notificationType = methodSymbol.Parameters[0].Type;
            var targetInterfaces = handleMethod.Identifier.Text == "HandleAsync"
                ? asyncHandlerInterfaces
                : syncHandlerInterfaces;
            var matchesImplementedInterface = targetInterfaces.Any(i =>
                SymbolEqualityComparer.Default.Equals(i.TypeArguments[0], notificationType));

            if (!matchesImplementedInterface)
            {
                continue;
            }

            // Skip cancelable (before-event) notifications — handlers for these are allowed to throw/cancel
            if (IsCancelableNotification(notificationType, cancelableInterface))
            {
                continue;
            }

            // Skip system/startup notification handlers where throwing is appropriate
            if (IsSystemNotification(notificationType))
            {
                continue;
            }

            var visited = new HashSet<MethodDeclarationSyntax> { handleMethod };
            if (IsMethodFaultTolerant(
                    handleMethod,
                    classSymbol,
                    methodSymbol,
                    context.SemanticModel,
                    context.Compilation,
                    systemExceptionType,
                    operationCanceledExceptionType,
                    visited,
                    context.CancellationToken))
            {
                continue;
            }

            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.NotificationHandlerFaultTolerance,
                handleMethod.Identifier.GetLocation(),
                classSymbol.Name,
                handleMethod.Identifier.Text));
        }
    }

    private static bool IsCancelableNotification(ITypeSymbol notificationType, INamedTypeSymbol? cancelableInterface)
    {
        if (cancelableInterface is not null
            && AnalyzerUtilities.InheritsFromOrEquals(notificationType, cancelableInterface))
        {
            return true;
        }

        if (notificationType is INamedTypeSymbol namedType)
        {
            if (namedType.Name == "ICancelableNotification")
            {
                return true;
            }

            if (namedType.AllInterfaces.Any(i => i.Name == "ICancelableNotification"))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSystemNotification(ITypeSymbol notificationType)
    {
        var typeName = notificationType.Name;
        return SystemNotificationTypes.Contains(typeName, StringComparer.Ordinal);
    }

    private static bool IsMethodFaultTolerant(
        MethodDeclarationSyntax method,
        INamedTypeSymbol handlerClassSymbol,
        IMethodSymbol? currentMethodSymbol,
        SemanticModel? semanticModel,
        Compilation compilation,
        INamedTypeSymbol? systemExceptionType,
        INamedTypeSymbol? operationCanceledExceptionType,
        HashSet<MethodDeclarationSyntax> visitedMethods,
        CancellationToken cancellationToken)
    {
        if (method.ExpressionBody is not null)
        {
            var expr = method.ExpressionBody.Expression;
            if (IsCompletedTaskExpression(expr))
            {
                return true;
            }

            return IsFaultTolerantHelperExpression(
                expr,
                handlerClassSymbol,
                currentMethodSymbol,
                semanticModel,
                compilation,
                systemExceptionType,
                operationCanceledExceptionType,
                visitedMethods,
                cancellationToken);
        }

        if (method.Body is null)
        {
            return false;
        }

        var containsFaultTolerance = false;
        if (!AreAllStatementsFaultTolerant(
                method.Body.Statements,
                handlerClassSymbol,
                currentMethodSymbol,
                semanticModel,
                compilation,
                systemExceptionType,
                operationCanceledExceptionType,
                visitedMethods,
                cancellationToken,
                ref containsFaultTolerance))
        {
            return false;
        }

        if (containsFaultTolerance)
        {
            return true;
        }

        // Allow trivial no-op methods (e.g., empty body or `return Task.CompletedTask;`)
        return !method.Body.DescendantNodes().OfType<InvocationExpressionSyntax>().Any()
            && !method.Body.DescendantNodes().OfType<AwaitExpressionSyntax>().Any();
    }

    private static bool AreAllStatementsFaultTolerant(
        SyntaxList<StatementSyntax> statements,
        INamedTypeSymbol handlerClassSymbol,
        IMethodSymbol? currentMethodSymbol,
        SemanticModel? semanticModel,
        Compilation compilation,
        INamedTypeSymbol? systemExceptionType,
        INamedTypeSymbol? operationCanceledExceptionType,
        HashSet<MethodDeclarationSyntax> visitedMethods,
        CancellationToken cancellationToken,
        ref bool containsFaultTolerance)
    {
        foreach (var statement in statements)
        {
            if (!IsStatementFaultTolerant(
                    statement,
                    handlerClassSymbol,
                    currentMethodSymbol,
                    semanticModel,
                    compilation,
                    systemExceptionType,
                    operationCanceledExceptionType,
                    visitedMethods,
                    cancellationToken,
                    ref containsFaultTolerance))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsStatementFaultTolerant(
        StatementSyntax statement,
        INamedTypeSymbol handlerClassSymbol,
        IMethodSymbol? currentMethodSymbol,
        SemanticModel? semanticModel,
        Compilation compilation,
        INamedTypeSymbol? systemExceptionType,
        INamedTypeSymbol? operationCanceledExceptionType,
        HashSet<MethodDeclarationSyntax> visitedMethods,
        CancellationToken cancellationToken,
        ref bool containsFaultTolerance)
    {
        switch (statement)
        {
            case TryStatementSyntax trySyntax:
                if (trySyntax.Catches.Any(c => IsFaultTolerantCatchClause(
                        c,
                        semanticModel,
                        systemExceptionType,
                        operationCanceledExceptionType,
                        cancellationToken)))
                {
                    containsFaultTolerance = true;
                    return true;
                }

                return AreAllStatementsFaultTolerant(
                    trySyntax.Block.Statements,
                    handlerClassSymbol,
                    currentMethodSymbol,
                    semanticModel,
                    compilation,
                    systemExceptionType,
                    operationCanceledExceptionType,
                    visitedMethods,
                    cancellationToken,
                    ref containsFaultTolerance);

            case BlockSyntax blockSyntax:
                return AreAllStatementsFaultTolerant(
                    blockSyntax.Statements,
                    handlerClassSymbol,
                    currentMethodSymbol,
                    semanticModel,
                    compilation,
                    systemExceptionType,
                    operationCanceledExceptionType,
                    visitedMethods,
                    cancellationToken,
                    ref containsFaultTolerance);

            case IfStatementSyntax ifSyntax:
                if (ContainsAwait(ifSyntax.Condition))
                {
                    return false;
                }

                if (!IsSimpleEarlyReturnBranch(ifSyntax.Statement, semanticModel, cancellationToken)
                    && !IsStatementFaultTolerant(
                        ifSyntax.Statement,
                        handlerClassSymbol,
                        currentMethodSymbol,
                        semanticModel,
                        compilation,
                        systemExceptionType,
                        operationCanceledExceptionType,
                        visitedMethods,
                        cancellationToken,
                        ref containsFaultTolerance))
                {
                    return false;
                }

                if (ifSyntax.Else is not null
                    && !IsSimpleEarlyReturnBranch(ifSyntax.Else.Statement, semanticModel, cancellationToken)
                    && !IsStatementFaultTolerant(
                        ifSyntax.Else.Statement,
                        handlerClassSymbol,
                        currentMethodSymbol,
                        semanticModel,
                        compilation,
                        systemExceptionType,
                        operationCanceledExceptionType,
                        visitedMethods,
                        cancellationToken,
                        ref containsFaultTolerance))
                {
                    return false;
                }

                return true;

            case LocalDeclarationStatementSyntax localDecl:
                if (!localDecl.UsingKeyword.IsKind(SyntaxKind.None))
                {
                    return false;
                }

                return !ContainsAwait(localDecl)
                    && !ContainsUnguardedInvocation(localDecl, semanticModel, cancellationToken);

            case ReturnStatementSyntax returnSyntax:
                if (returnSyntax.Expression is null || IsCompletedTaskExpression(returnSyntax.Expression))
                {
                    return true;
                }

                if (IsFaultTolerantHelperExpression(
                        returnSyntax.Expression,
                        handlerClassSymbol,
                        currentMethodSymbol,
                        semanticModel,
                        compilation,
                        systemExceptionType,
                        operationCanceledExceptionType,
                        visitedMethods,
                        cancellationToken))
                {
                    containsFaultTolerance = true;
                    return true;
                }

                return !ContainsAwait(returnSyntax.Expression)
                    && !ContainsUnguardedInvocation(returnSyntax.Expression, semanticModel, cancellationToken);

            case ExpressionStatementSyntax exprStmt:
                if (IsFaultTolerantHelperExpression(
                        exprStmt.Expression,
                        handlerClassSymbol,
                        currentMethodSymbol,
                        semanticModel,
                        compilation,
                        systemExceptionType,
                        operationCanceledExceptionType,
                        visitedMethods,
                        cancellationToken))
                {
                    containsFaultTolerance = true;
                    return true;
                }

                if (exprStmt.Expression is AssignmentExpressionSyntax
                    && !ContainsAwait(exprStmt.Expression)
                    && !ContainsUnguardedInvocation(exprStmt.Expression, semanticModel, cancellationToken))
                {
                    return true;
                }

                return false;

            case EmptyStatementSyntax:
                return true;

            default:
                return false;
        }
    }

    private static bool IsFaultTolerantCatchClause(
        CatchClauseSyntax catchClause,
        SemanticModel? semanticModel,
        INamedTypeSymbol? systemExceptionType,
        INamedTypeSymbol? operationCanceledExceptionType,
        CancellationToken cancellationToken)
    {
        if (catchClause.Declaration is not null)
        {
            bool isSystemException;
            if (semanticModel is not null)
            {
                var caughtType = semanticModel.GetTypeInfo(catchClause.Declaration.Type, cancellationToken).Type;
                isSystemException = systemExceptionType is not null
                    ? SymbolEqualityComparer.Default.Equals(caughtType, systemExceptionType)
                    : caughtType?.ToDisplayString() == "System.Exception";
            }
            else
            {
                var typeText = catchClause.Declaration.Type.ToString().Trim();
                isSystemException = typeText is "Exception" or "System.Exception" or "global::System.Exception";
            }

            if (!isSystemException)
            {
                return false;
            }
        }

        if (catchClause.Filter is not null)
        {
            var catchVarName = catchClause.Declaration?.Identifier.Text;
            if (!IsOperationCanceledOnlyExclusionFilter(
                    catchClause.Filter.FilterExpression,
                    catchVarName,
                    semanticModel,
                    operationCanceledExceptionType,
                    cancellationToken))
            {
                return false;
            }
        }

        return !ContainsUnconditionalThrow(catchClause.Block);
    }

    private static bool IsOperationCanceledOnlyExclusionFilter(
        ExpressionSyntax filterExpression,
        string? catchVarName,
        SemanticModel? semanticModel,
        INamedTypeSymbol? operationCanceledExceptionType,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(catchVarName))
        {
            return false;
        }

        var expr = UnwrapParentheses(filterExpression);

        // Pattern: ex is not OperationCanceledException
        if (expr is IsPatternExpressionSyntax isPattern
            && UnwrapParentheses(isPattern.Expression) is IdentifierNameSyntax id
            && id.Identifier.Text == catchVarName
            && isPattern.Pattern is UnaryPatternSyntax unaryPattern
            && unaryPattern.OperatorToken.IsKind(SyntaxKind.NotKeyword))
        {
            var excludedTypeSyntax = ExtractTypeFromPattern(unaryPattern.Pattern);
            return IsOperationCanceledExceptionType(excludedTypeSyntax, semanticModel, operationCanceledExceptionType, cancellationToken);
        }

        // Pattern: !(ex is OperationCanceledException)
        if (expr is PrefixUnaryExpressionSyntax prefixNot
            && prefixNot.IsKind(SyntaxKind.LogicalNotExpression))
        {
            var inner = UnwrapParentheses(prefixNot.Operand);
            if (inner is BinaryExpressionSyntax binaryIs
                && binaryIs.IsKind(SyntaxKind.IsExpression)
                && UnwrapParentheses(binaryIs.Left) is IdentifierNameSyntax binaryId
                && binaryId.Identifier.Text == catchVarName
                && binaryIs.Right is TypeSyntax rightType)
            {
                return IsOperationCanceledExceptionType(rightType, semanticModel, operationCanceledExceptionType, cancellationToken);
            }

            if (inner is IsPatternExpressionSyntax innerIsPattern
                && UnwrapParentheses(innerIsPattern.Expression) is IdentifierNameSyntax innerId
                && innerId.Identifier.Text == catchVarName)
            {
                var excludedTypeSyntax = ExtractTypeFromPattern(innerIsPattern.Pattern);
                return IsOperationCanceledExceptionType(excludedTypeSyntax, semanticModel, operationCanceledExceptionType, cancellationToken);
            }
        }

        return false;
    }

    private static TypeSyntax? ExtractTypeFromPattern(PatternSyntax pattern)
    {
        while (pattern is ParenthesizedPatternSyntax paren)
        {
            pattern = paren.Pattern;
        }

        return pattern switch
        {
            TypePatternSyntax typePattern => typePattern.Type,
            DeclarationPatternSyntax declPattern => declPattern.Type,
            ConstantPatternSyntax { Expression: TypeSyntax constantType } => constantType,
            _ => null
        };
    }

    private static bool IsOperationCanceledExceptionType(
        TypeSyntax? typeSyntax,
        SemanticModel? semanticModel,
        INamedTypeSymbol? operationCanceledExceptionType,
        CancellationToken cancellationToken)
    {
        if (typeSyntax is null)
        {
            return false;
        }

        if (semanticModel is null)
        {
            var typeText = typeSyntax.ToString().Trim();
            return typeText is "OperationCanceledException"
                or "System.OperationCanceledException"
                or "global::System.OperationCanceledException";
        }

        var resolvedType = semanticModel.GetSymbolInfo(typeSyntax, cancellationToken).Symbol as ITypeSymbol
            ?? semanticModel.GetTypeInfo(typeSyntax, cancellationToken).Type;
        if (resolvedType is null)
        {
            return false;
        }

        return operationCanceledExceptionType is not null
            ? SymbolEqualityComparer.Default.Equals(resolvedType, operationCanceledExceptionType)
            : resolvedType.ToDisplayString() == "System.OperationCanceledException";
    }

    private static ExpressionSyntax UnwrapParentheses(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax paren)
        {
            expression = paren.Expression;
        }

        return expression;
    }

    private static bool ContainsUnconditionalThrow(BlockSyntax block)
    {
        foreach (var statement in block.Statements)
        {
            if (statement is ThrowStatementSyntax)
            {
                return true;
            }

            if (statement is BlockSyntax nestedBlock && ContainsUnconditionalThrow(nestedBlock))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSimpleEarlyReturnBranch(
        StatementSyntax statement,
        SemanticModel? semanticModel,
        CancellationToken cancellationToken)
    {
        if (statement is ReturnStatementSyntax ret)
        {
            return ret.Expression is null || (!ContainsAwait(ret.Expression) && IsCompletedTaskExpression(ret.Expression));
        }

        if (statement is BlockSyntax block && block.Statements.Count > 0)
        {
            for (var i = 0; i < block.Statements.Count - 1; i++)
            {
                if (block.Statements[i] is LocalDeclarationStatementSyntax localDecl
                    && localDecl.UsingKeyword.IsKind(SyntaxKind.None)
                    && !ContainsAwait(localDecl)
                    && !ContainsUnguardedInvocation(localDecl, semanticModel, cancellationToken))
                {
                    continue;
                }

                if (block.Statements[i] is ExpressionStatementSyntax exprStmt
                    && exprStmt.Expression is AssignmentExpressionSyntax
                    && !ContainsAwait(exprStmt.Expression)
                    && !ContainsUnguardedInvocation(exprStmt.Expression, semanticModel, cancellationToken))
                {
                    continue;
                }

                return false;
            }

            return IsSimpleEarlyReturnBranch(block.Statements[block.Statements.Count - 1], semanticModel, cancellationToken);
        }

        return false;
    }

    private static bool IsFaultTolerantHelperExpression(
        ExpressionSyntax expression,
        INamedTypeSymbol handlerClassSymbol,
        IMethodSymbol? currentMethodSymbol,
        SemanticModel? semanticModel,
        Compilation compilation,
        INamedTypeSymbol? systemExceptionType,
        INamedTypeSymbol? operationCanceledExceptionType,
        HashSet<MethodDeclarationSyntax> visitedMethods,
        CancellationToken cancellationToken)
    {
        if (semanticModel is null)
        {
            return false;
        }

        var inner = expression is AwaitExpressionSyntax awaitExpr ? awaitExpr.Expression : expression;
        if (inner is not InvocationExpressionSyntax invocation)
        {
            return false;
        }

        var symbolInfo = semanticModel.GetSymbolInfo(invocation, cancellationToken);
        var targetMethodSymbol = symbolInfo.Symbol as IMethodSymbol
            ?? symbolInfo.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
        if (targetMethodSymbol is null)
        {
            return false;
        }

        var originalTarget = targetMethodSymbol.OriginalDefinition;
        var resolvedTarget = originalTarget.PartialImplementationPart ?? originalTarget;

        if (currentMethodSymbol is not null
            && SymbolEqualityComparer.Default.Equals(resolvedTarget, currentMethodSymbol.OriginalDefinition))
        {
            return false;
        }

        if (!IsSameOrBaseType(handlerClassSymbol, targetMethodSymbol.ContainingType))
        {
            return false;
        }

        var syntaxReferences = resolvedTarget.DeclaringSyntaxReferences;
        if (syntaxReferences.IsDefaultOrEmpty)
        {
            syntaxReferences = targetMethodSymbol.DeclaringSyntaxReferences;
        }

        foreach (var syntaxRef in syntaxReferences)
        {
            if (syntaxRef.GetSyntax(cancellationToken) is not MethodDeclarationSyntax targetMethod)
            {
                continue;
            }

            if (targetMethod.Body is null && targetMethod.ExpressionBody is null)
            {
                continue;
            }

            if (!visitedMethods.Add(targetMethod))
            {
                continue;
            }

            try
            {
                var targetSemanticModel = targetMethod.SyntaxTree == semanticModel.SyntaxTree
                    ? semanticModel
                    : null;

                if (IsMethodFaultTolerant(
                        targetMethod,
                        handlerClassSymbol,
                        resolvedTarget,
                        targetSemanticModel,
                        compilation,
                        systemExceptionType,
                        operationCanceledExceptionType,
                        visitedMethods,
                        cancellationToken))
                {
                    return true;
                }
            }
            finally
            {
                visitedMethods.Remove(targetMethod);
            }
        }

        return false;
    }

    private static bool IsSameOrBaseType(INamedTypeSymbol derivedType, INamedTypeSymbol? candidateType)
    {
        if (candidateType is null)
        {
            return false;
        }

        var candidateOriginal = candidateType.OriginalDefinition;
        var current = derivedType;
        while (current is not null)
        {
            if (SymbolEqualityComparer.Default.Equals(current, candidateType)
                || SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, candidateOriginal))
            {
                return true;
            }

            current = current.BaseType;
        }

        return false;
    }

    private static bool ContainsUnguardedInvocation(
        SyntaxNode node,
        SemanticModel? semanticModel,
        CancellationToken cancellationToken)
    {
        foreach (var invocation in node.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
        {
            if (!IsSafeGuardInvocation(invocation, semanticModel, cancellationToken))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSafeGuardInvocation(
        InvocationExpressionSyntax invocation,
        SemanticModel? semanticModel,
        CancellationToken cancellationToken)
    {
        if (semanticModel is null)
        {
            if (invocation.Expression is MemberAccessExpressionSyntax memberAccess)
            {
                var name = memberAccess.Name.Identifier.Text;
                return name is "IsNullOrEmpty" or "IsNullOrWhiteSpace" or "Trim" or "TrimStart" or "TrimEnd"
                    or "ToLowerInvariant" or "ToUpperInvariant";
            }

            return false;
        }

        var symbol = semanticModel.GetSymbolInfo(invocation, cancellationToken).Symbol as IMethodSymbol;
        if (symbol is null)
        {
            return false;
        }

        if (symbol.ContainingType?.SpecialType == SpecialType.System_String)
        {
            return symbol.Name is "IsNullOrEmpty" or "IsNullOrWhiteSpace" or "Equals"
                or "Trim" or "TrimStart" or "TrimEnd"
                or "ToLowerInvariant" or "ToUpperInvariant";
        }

        return false;
    }

    private static bool IsCompletedTaskExpression(ExpressionSyntax expression)
        => expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "CompletedTask" };

    private static bool ContainsAwait(SyntaxNode node)
        => node.DescendantNodesAndSelf().OfType<AwaitExpressionSyntax>().Any();
}
