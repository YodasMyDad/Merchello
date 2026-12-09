using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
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
            if (IsMethodFaultTolerant(handleMethod, classDecl, visited))
            {
                continue;
            }

            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.NotificationHandlerFaultTolerance,
                handleMethod.Identifier.GetLocation(),
                classSymbol.Name));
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
        ClassDeclarationSyntax classDecl,
        HashSet<MethodDeclarationSyntax> visitedMethods)
    {
        if (method.ExpressionBody is not null)
        {
            var expr = method.ExpressionBody.Expression;
            if (IsCompletedTaskExpression(expr))
            {
                return true;
            }

            return IsFaultTolerantHelperExpression(expr, classDecl, method, visitedMethods);
        }

        if (method.Body is null)
        {
            return false;
        }

        var containsFaultTolerance = false;
        if (!AreAllStatementsFaultTolerant(method.Body.Statements, classDecl, method, visitedMethods, ref containsFaultTolerance))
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
        ClassDeclarationSyntax classDecl,
        MethodDeclarationSyntax currentMethod,
        HashSet<MethodDeclarationSyntax> visitedMethods,
        ref bool containsFaultTolerance)
    {
        foreach (var statement in statements)
        {
            if (!IsStatementFaultTolerant(statement, classDecl, currentMethod, visitedMethods, ref containsFaultTolerance))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsStatementFaultTolerant(
        StatementSyntax statement,
        ClassDeclarationSyntax classDecl,
        MethodDeclarationSyntax currentMethod,
        HashSet<MethodDeclarationSyntax> visitedMethods,
        ref bool containsFaultTolerance)
    {
        switch (statement)
        {
            case TryStatementSyntax trySyntax:
                if (trySyntax.Catches.Count > 0)
                {
                    containsFaultTolerance = true;
                    return true;
                }

                return AreAllStatementsFaultTolerant(
                    trySyntax.Block.Statements,
                    classDecl,
                    currentMethod,
                    visitedMethods,
                    ref containsFaultTolerance);

            case BlockSyntax blockSyntax:
                return AreAllStatementsFaultTolerant(
                    blockSyntax.Statements,
                    classDecl,
                    currentMethod,
                    visitedMethods,
                    ref containsFaultTolerance);

            case IfStatementSyntax ifSyntax:
                if (ContainsAwait(ifSyntax.Condition))
                {
                    return false;
                }

                if (!IsSimpleEarlyReturnBranch(ifSyntax.Statement)
                    && !IsStatementFaultTolerant(ifSyntax.Statement, classDecl, currentMethod, visitedMethods, ref containsFaultTolerance))
                {
                    return false;
                }

                if (ifSyntax.Else is not null
                    && !IsSimpleEarlyReturnBranch(ifSyntax.Else.Statement)
                    && !IsStatementFaultTolerant(ifSyntax.Else.Statement, classDecl, currentMethod, visitedMethods, ref containsFaultTolerance))
                {
                    return false;
                }

                return true;

            case LocalDeclarationStatementSyntax localDecl:
                if (!localDecl.UsingKeyword.IsKind(SyntaxKind.None))
                {
                    return false;
                }

                return !ContainsAwait(localDecl);

            case ReturnStatementSyntax returnSyntax:
                if (returnSyntax.Expression is null || IsCompletedTaskExpression(returnSyntax.Expression))
                {
                    return true;
                }

                if (IsFaultTolerantHelperExpression(returnSyntax.Expression, classDecl, currentMethod, visitedMethods))
                {
                    containsFaultTolerance = true;
                    return true;
                }

                return !ContainsAwait(returnSyntax.Expression);

            case ExpressionStatementSyntax exprStmt:
                if (IsFaultTolerantHelperExpression(exprStmt.Expression, classDecl, currentMethod, visitedMethods))
                {
                    containsFaultTolerance = true;
                    return true;
                }

                if (exprStmt.Expression is AssignmentExpressionSyntax && !ContainsAwait(exprStmt.Expression))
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

    private static bool IsSimpleEarlyReturnBranch(StatementSyntax statement)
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
                    && !ContainsAwait(localDecl))
                {
                    continue;
                }

                if (block.Statements[i] is ExpressionStatementSyntax exprStmt
                    && exprStmt.Expression is AssignmentExpressionSyntax
                    && !ContainsAwait(exprStmt.Expression))
                {
                    continue;
                }

                return false;
            }

            return IsSimpleEarlyReturnBranch(block.Statements[block.Statements.Count - 1]);
        }

        return false;
    }

    private static bool IsFaultTolerantHelperExpression(
        ExpressionSyntax expression,
        ClassDeclarationSyntax classDecl,
        MethodDeclarationSyntax currentMethod,
        HashSet<MethodDeclarationSyntax> visitedMethods)
    {
        var inner = expression is AwaitExpressionSyntax awaitExpr ? awaitExpr.Expression : expression;
        if (inner is not InvocationExpressionSyntax invocation)
        {
            return false;
        }

        var methodName = invocation.Expression switch
        {
            IdentifierNameSyntax id => id.Identifier.Text,
            MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } member => member.Name.Identifier.Text,
            _ => null
        };

        if (methodName is null)
        {
            return false;
        }

        var argCount = invocation.ArgumentList.Arguments.Count;
        var candidateMethods = classDecl.Members
            .OfType<MethodDeclarationSyntax>()
            .Where(m => m.Identifier.Text == methodName && m != currentMethod)
            .ToList();

        foreach (var targetMethod in candidateMethods)
        {
            if (targetMethod.ParameterList.Parameters.Count < argCount)
            {
                continue;
            }

            if (!visitedMethods.Add(targetMethod))
            {
                continue;
            }

            try
            {
                if (IsMethodFaultTolerant(targetMethod, classDecl, visitedMethods))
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

    private static bool IsCompletedTaskExpression(ExpressionSyntax expression)
        => expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "CompletedTask" };

    private static bool ContainsAwait(SyntaxNode node)
        => node.DescendantNodesAndSelf().OfType<AwaitExpressionSyntax>().Any();
}
