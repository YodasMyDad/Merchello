using System;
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
public sealed class NotificationHandlerPriorityRangeAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.NotificationHandlerPriorityRange];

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

        // Check if implements INotificationAsyncHandler<T> or INotificationHandler<T> for a Merchello notification
        var handlerInterfaces = classSymbol.AllInterfaces
            .Where(i => (i.Name == "INotificationAsyncHandler" || i.Name == "INotificationHandler") && i.IsGenericType)
            .ToList();

        if (handlerInterfaces.Count == 0)
        {
            return;
        }

        var handlesMerchelloNotification = handlerInterfaces.Any(i =>
            i.TypeArguments.Length == 1 &&
            IsMerchelloNotificationType(i.TypeArguments[0]));

        // Find NotificationHandlerPriority attribute (default priority is 1000 when omitted)
        var priorityAttr = classSymbol.GetAttributes()
            .FirstOrDefault(a => a.AttributeClass?.Name is "NotificationHandlerPriorityAttribute" or "NotificationHandlerPriority");

        int priority;
        if (priorityAttr is null || priorityAttr.ConstructorArguments.Length == 0)
        {
            if (!handlesMerchelloNotification)
            {
                return;
            }

            priority = 1000;
        }
        else if (priorityAttr.ConstructorArguments[0].Value is int explicitPriority)
        {
            priority = explicitPriority;
        }
        else
        {
            return;
        }

        var className = classSymbol.Name;
        var (expectedCategory, expectedRange) = InferExpectedRange(className);

        if (expectedCategory is null)
        {
            return;
        }

        if (!IsInExpectedRange(priority, expectedCategory))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.NotificationHandlerPriorityRange,
                classDecl.Identifier.GetLocation(),
                className,
                priority,
                expectedCategory,
                expectedRange));
        }
    }

    private static bool IsMerchelloNotificationType(ITypeSymbol notificationType)
    {
        var ns = notificationType.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        return ns.StartsWith("Merchello.", StringComparison.Ordinal);
    }

    private static (string? category, string? range) InferExpectedRange(string className)
    {
        if (className.IndexOf("Email", StringComparison.Ordinal) >= 0)
        {
            if (className.IndexOf("Enrichment", StringComparison.Ordinal) >= 0)
            {
                return ("email enrichment", "2050");
            }

            return ("email dispatch", "2100");
        }

        if (className.IndexOf("Search", StringComparison.Ordinal) >= 0)
        {
            return ("search indexing", "2150");
        }

        if (className.IndexOf("Automate", StringComparison.Ordinal) >= 0)
        {
            return ("automate bridge", "2250-2300");
        }

        if (className.IndexOf("AutoAddUpsell", StringComparison.Ordinal) >= 0)
        {
            return ("auto-add upsell", "2250-2300");
        }

        if (className.IndexOf("Upsell", StringComparison.Ordinal) >= 0
            && className.IndexOf("Conversion", StringComparison.Ordinal) >= 0)
        {
            return ("conversion tracking", "2200");
        }

        if (className.IndexOf("Webhook", StringComparison.Ordinal) >= 0
            && className.IndexOf("Ucp", StringComparison.Ordinal) < 0)
        {
            return ("webhook dispatch", "2200");
        }

        if (className.IndexOf("Timeline", StringComparison.Ordinal) >= 0
            || className.IndexOf("Audit", StringComparison.Ordinal) >= 0)
        {
            return ("audit/timeline", "2000");
        }

        if (className.IndexOf("Ucp", StringComparison.Ordinal) >= 0
            || className.IndexOf("Protocol", StringComparison.Ordinal) >= 0)
        {
            return ("protocol-specific", "3000");
        }

        if (className.IndexOf("Fulfilment", StringComparison.Ordinal) >= 0
            && className.IndexOf("GiftCard", StringComparison.Ordinal) < 0)
        {
            return ("fulfilment post-processing", "1800-1900");
        }

        if (className.IndexOf("Digital", StringComparison.Ordinal) >= 0)
        {
            return ("digital product processing", "1500");
        }

        return (null, null);
    }

    private static bool IsInExpectedRange(int priority, string category)
    {
        return category switch
        {
            "email enrichment" => priority == 2050,
            "email dispatch" => priority == 2100,
            "search indexing" => priority == 2150,
            "webhook dispatch" => priority == 2200,
            "conversion tracking" => priority == 2200,
            "automate bridge" => priority is >= 2250 and <= 2300,
            "auto-add upsell" => priority is >= 2250 and <= 2300,
            "audit/timeline" => priority == 2000,
            "protocol-specific" => priority == 3000,
            "fulfilment post-processing" => priority is >= 1800 and <= 1900,
            "digital product processing" => priority == 1500,
            _ => true
        };
    }
}
