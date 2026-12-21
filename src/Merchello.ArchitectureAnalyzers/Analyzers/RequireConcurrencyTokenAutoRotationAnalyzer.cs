using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Merchello.ArchitectureAnalyzers.Diagnostics;
using Merchello.ArchitectureAnalyzers.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Merchello.ArchitectureAnalyzers.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class RequireConcurrencyTokenAutoRotationAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.RequireConcurrencyTokenAutoRotation];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(OnCompilationStart);
    }

    private static void OnCompilationStart(CompilationStartAnalysisContext context)
    {
        if (AnalyzerUtilities.IsTestAssembly(context.Compilation))
        {
            return;
        }

        var dbContextType = FindMerchelloDbContextType(context.Compilation);
        if (dbContextType is null)
        {
            return;
        }

        var rotatedEntityNames = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var concurrencyTokenConfigs = new ConcurrentBag<(Location Location, string EntityName, string MappingTypeName)>();

        context.RegisterOperationBlockAction(blockContext =>
        {
            if (blockContext.OwningSymbol is not IMethodSymbol method ||
                method.Name != "UpdateConcurrencyTokens" ||
                !SymbolEqualityComparer.Default.Equals(method.ContainingType, dbContextType))
            {
                return;
            }

            foreach (var root in blockContext.OperationBlocks)
            {
                foreach (var op in root.DescendantsAndSelf())
                {
                    if (op is IInvocationOperation inv &&
                        inv.TargetMethod.Name == "Entries" &&
                        inv.TargetMethod.IsGenericMethod &&
                        inv.TargetMethod.TypeArguments.Length == 1)
                    {
                        rotatedEntityNames.TryAdd(inv.TargetMethod.TypeArguments[0].Name, 0);
                    }
                }
            }
        });

        context.RegisterOperationAction(opContext =>
        {
            if (opContext.Operation is not IInvocationOperation invocation)
            {
                return;
            }

            var targetMethod = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
            if (targetMethod.Name != "IsConcurrencyToken")
            {
                return;
            }

            if (invocation.Arguments.Length > 0 &&
                AnalyzerUtilities.UnwrapConversions(invocation.Arguments[invocation.Arguments.Length - 1].Value).ConstantValue is { HasValue: true, Value: false })
            {
                return;
            }

            var containingType = opContext.ContainingSymbol?.ContainingType;
            if (containingType is null)
            {
                return;
            }

            var entityType = ResolveConfiguredEntityType(containingType);
            if (entityType is null)
            {
                return;
            }

            concurrencyTokenConfigs.Add((invocation.Syntax.GetLocation(), entityType.Name, containingType.Name));
        }, OperationKind.Invocation);

        context.RegisterCompilationEndAction(endContext =>
        {
            foreach (var (location, entityName, mappingTypeName) in concurrencyTokenConfigs)
            {
                if (!rotatedEntityNames.ContainsKey(entityName))
                {
                    endContext.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.RequireConcurrencyTokenAutoRotation,
                        location,
                        entityName,
                        mappingTypeName));
                }
            }
        });
    }

    private static INamedTypeSymbol? FindMerchelloDbContextType(Compilation compilation)
    {
        var canonical = compilation.GetTypeByMetadataName("Merchello.Core.Data.Context.MerchelloDbContext");
        if (canonical is not null)
        {
            return canonical;
        }

        return FindTypeByName(compilation.Assembly.GlobalNamespace, "MerchelloDbContext");
    }

    private static INamedTypeSymbol? FindTypeByName(INamespaceSymbol ns, string typeName)
    {
        foreach (var type in ns.GetTypeMembers(typeName))
        {
            return type;
        }

        foreach (var childNs in ns.GetNamespaceMembers())
        {
            var found = FindTypeByName(childNs, typeName);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static ITypeSymbol? ResolveConfiguredEntityType(INamedTypeSymbol mappingType)
    {
        foreach (var iface in mappingType.AllInterfaces)
        {
            if (iface.Name == "IEntityTypeConfiguration" &&
                iface.IsGenericType &&
                iface.TypeArguments.Length == 1)
            {
                return iface.TypeArguments[0];
            }
        }

        return null;
    }
}
