using System;
using System.Collections.Immutable;
using System.Linq;
using Merchello.ArchitectureAnalyzers.Diagnostics;
using Merchello.ArchitectureAnalyzers.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Merchello.ArchitectureAnalyzers.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class RequireStoreIdQueryFilterOrScopeAnalyzer : DiagnosticAnalyzer
{
    private static readonly ImmutableHashSet<string> StoreScopedDbSetNames = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "Invoices",
        "Payments",
        "DraftOrders",
        "GiftCards",
        "Subscriptions",
        "ProductFeeds",
        "McpActionProposals",
        "DataSyncSessions",
        "DataSyncRuns",
        "ProductSyncRuns",
        "ProtocolSessions");

    private static readonly ImmutableHashSet<string> TerminalQueryMethods = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "ToListAsync",
        "CountAsync");

    private static readonly string[] ListQueryMethodPrefixes =
    [
        "Query",
        "GetPaged",
        "GetAll",
        "Search",
        "List"
    ];

    private static readonly ImmutableHashSet<string> StoreScopeHelpers = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "ApplyStoreScope",
        "MatchesStoreScope",
        "ApplyStoreScopeFilter",
        "HasStoreAccess");

    // System-wide maintenance / GDPR / migration / seed services that legitimately scan across all stores
    private static readonly ImmutableHashSet<string> ExemptSystemTypes = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "CustomerPrivacyService",
        "CustomerService",
        "UpgradeAssistantService",
        "MerchelloMultiStoreService",
        "SeedDataService",
        "McpOAuthService",
        "StoreConfigSyncService");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.RequireStoreIdQueryFilterOrScope];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterOperationBlockAction(AnalyzeOperationBlock);
    }

    private static void AnalyzeOperationBlock(OperationBlockAnalysisContext context)
    {
        if (AnalyzerUtilities.IsTestAssembly(context.Compilation))
        {
            return;
        }

        if (context.OwningSymbol is not IMethodSymbol owningMethod ||
            owningMethod.ContainingType is not INamedTypeSymbol containingType)
        {
            return;
        }

        if (ExemptSystemTypes.Contains(containingType.Name) ||
            containingType.Name.EndsWith("BackgroundService", StringComparison.Ordinal) ||
            containingType.Name.EndsWith("Job", StringComparison.Ordinal) ||
            containingType.Name.EndsWith("Handler", StringComparison.Ordinal))
        {
            return;
        }

        // Only check store-aware public list/query methods on services/controllers that inject IStoreContext
        if (owningMethod.DeclaredAccessibility != Accessibility.Public ||
            !IsListQueryMethodName(owningMethod.Name) ||
            !TypeInjectsStoreContext(containingType))
        {
            return;
        }

        // If the method already calls MatchesStoreScope / ApplyStoreScope / HasStoreAccess or checks StoreId anywhere,
        // treat the method as store-scoped (avoid false positives on post-load ownership checks or multi-query methods)
        var methodChecksStoreScope = false;
        foreach (var root in context.OperationBlocks)
        {
            foreach (var op in root.DescendantsAndSelf())
            {
                if (op is IInvocationOperation inv && StoreScopeHelpers.Contains(inv.TargetMethod.Name))
                {
                    methodChecksStoreScope = true;
                    break;
                }

                if (op is IPropertyReferenceOperation propRef && propRef.Property.Name == "StoreId")
                {
                    methodChecksStoreScope = true;
                    break;
                }
            }

            if (methodChecksStoreScope)
            {
                break;
            }
        }

        if (methodChecksStoreScope)
        {
            return;
        }

        foreach (var root in context.OperationBlocks)
        {
            foreach (var op in root.DescendantsAndSelf())
            {
                if (op is not IInvocationOperation invocation)
                {
                    continue;
                }

                var method = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
                if (!TerminalQueryMethods.Contains(method.Name))
                {
                    continue;
                }

                var dbSetName = FindSourceStoreScopedDbSetName(invocation);
                if (dbSetName is null)
                {
                    continue;
                }

                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.RequireStoreIdQueryFilterOrScope,
                    invocation.Syntax.GetLocation(),
                    dbSetName,
                    $"{containingType.Name}.{owningMethod.Name}"));
            }
        }
    }

    private static string? FindSourceStoreScopedDbSetName(IInvocationOperation terminalInvocation)
    {
        IOperation? current = GetQueryReceiver(terminalInvocation);
        while (current is not null)
        {
            current = AnalyzerUtilities.UnwrapConversions(current);

            if (current is IPropertyReferenceOperation propRef &&
                StoreScopedDbSetNames.Contains(propRef.Property.Name) &&
                IsDbSetType(propRef.Type))
            {
                return propRef.Property.Name;
            }

            if (current is IInvocationOperation chained)
            {
                current = GetQueryReceiver(chained);
                continue;
            }

            break;
        }

        return null;
    }

    private static IOperation? GetQueryReceiver(IInvocationOperation invocation)
    {
        if (invocation.Instance is not null)
        {
            return invocation.Instance;
        }

        return invocation.Arguments.Length > 0 ? invocation.Arguments[0].Value : null;
    }

    private static bool IsDbSetType(ITypeSymbol? type)
        => type is INamedTypeSymbol named && named.Name == "DbSet";

    private static bool IsListQueryMethodName(string methodName)
    {
        foreach (var prefix in ListQueryMethodPrefixes)
        {
            if (methodName.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TypeInjectsStoreContext(INamedTypeSymbol type)
    {
        foreach (var ctor in type.InstanceConstructors)
        {
            if (ctor.Parameters.Any(p => p.Type.Name is "IStoreContext" or "StoreContext"))
            {
                return true;
            }
        }

        return false;
    }
}
