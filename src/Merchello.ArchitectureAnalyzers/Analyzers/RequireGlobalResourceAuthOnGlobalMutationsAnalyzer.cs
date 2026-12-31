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

/// <summary>
/// A mutating Backoffice action that changes something every store shares must ask
/// <c>GlobalResourceAuthorizationHelper</c> first. There is no list of controllers. An action changes a shared resource when
/// <list type="bullet">
/// <item>it calls a Core service method that is not a read (see <c>ReadVerbs</c>) and is about an entity no store owns (see <see cref="EntityModel"/>);</item>
/// <item>it is on a provider controller (<c>*ProvidersApiController</c>); or</item>
/// <item>it is on a controller for the system as a whole, such as the Upgrade Assistant: the controller asks the helper elsewhere, takes no <c>IStoreContext</c>, changes something that is not an entity, and uses no service named after an entity.</item>
/// </list>
/// Mark an action that needs no such check with <c>[WithoutGlobalAuthorization("reason")]</c>. An empty reason does not count.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class RequireGlobalResourceAuthOnGlobalMutationsAnalyzer : DiagnosticAnalyzer
{
    private const int MaxHelperDepth = 4;

    private static readonly ImmutableHashSet<string> MutatingHttpAttributeNames = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "HttpPostAttribute",
        "HttpPutAttribute",
        "HttpDeleteAttribute",
        "HttpPatchAttribute");

    private static readonly ImmutableHashSet<string> GlobalAuthHelperMethods = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "CanMutateGlobalResourceAsync",
        "IsAdministrator",
        "RequiresGlobalMutationAuthorization",
        "RequiresGlobalProviderAuthorization");

    // Every other verb counts as a change, whatever the method returns, so a new verb is covered from the start.
    private static readonly string[] ReadVerbs =
    [
        "Get", "Find", "Search", "List", "Query", "Count", "Has", "Is", "Can", "Exists", "Validate", "Preview", "Calculate"
    ];

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.RequireGlobalResourceAuthOnGlobalMutations];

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

        var entities = EntityModel.Create(context.Compilation);
        var methods = new ConcurrentDictionary<IMethodSymbol, MethodFacts>(SymbolEqualityComparer.Default);
        var actions = new ConcurrentBag<IMethodSymbol>();

        context.RegisterOperationBlockAction(blockContext =>
        {
            if (blockContext.OwningSymbol is not IMethodSymbol { ContainingType: { } containingType } method ||
                !InheritsFromMerchelloApiControllerBase(containingType))
            {
                return;
            }

            var facts = methods.GetOrAdd(method.OriginalDefinition, static _ => new MethodFacts());
            foreach (var invocation in blockContext.OperationBlocks.SelectMany(root => root.DescendantsAndSelf()).OfType<IInvocationOperation>())
            {
                var target = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
                if (target.ContainingType?.Name == "GlobalResourceAuthorizationHelper" && GlobalAuthHelperMethods.Contains(target.Name))
                {
                    facts.ChecksAuthorization = true;
                }
                else if (SymbolEqualityComparer.Default.Equals(target.ContainingType, containingType))
                {
                    facts.Callees.Add(target.OriginalDefinition);
                }
                else if (IsServiceMutation(target))
                {
                    var subject = FindSubject(target, entities);
                    facts.Mutation ??= $"what {target.ContainingType!.Name}.{target.Name} manages";
                    facts.HasUnknownSubject |= subject is null;
                    facts.UsesEntityService |= entities.FindEntityNamedIn(target.ContainingType!.Name) is not null;
                    if (subject is not null && entities.IsGlobalEntity(subject))
                    {
                        facts.GlobalResource ??= subject.Name;
                    }
                }
            }

            if (method.DeclaredAccessibility == Accessibility.Public && IsMutatingAction(method))
            {
                actions.Add(method.OriginalDefinition);
            }
        });

        context.RegisterCompilationEndAction(endContext =>
        {
            var systemControllers = new HashSet<ISymbol>(
                methods.GroupBy<KeyValuePair<IMethodSymbol, MethodFacts>, INamedTypeSymbol>(x => x.Key.ContainingType, SymbolEqualityComparer.Default)
                    .Where(x => !TakesStoreContext(x.Key) && x.Any(y => y.Value.ChecksAuthorization) && x.Any(y => y.Value.HasUnknownSubject) && !x.Any(y => y.Value.UsesEntityService))
                    .Select(x => x.Key),
                SymbolEqualityComparer.Default);
            foreach (var action in actions)
            {
                var reached = GetReachedMethods(action, methods);
                if (reached.Any(facts => facts.ChecksAuthorization))
                {
                    continue;
                }

                var controller = action.ContainingType;
                var resource = reached.Select(facts => facts.GlobalResource).FirstOrDefault(name => name is not null);
                if (resource is null && controller.Name.EndsWith("ProvidersApiController", StringComparison.Ordinal))
                {
                    resource = "provider settings";
                }

                if (resource is null && systemControllers.Contains(controller))
                {
                    resource = reached.Select(facts => facts.Mutation).FirstOrDefault(name => name is not null);
                }

                if (resource is null)
                {
                    continue;
                }

                endContext.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.RequireGlobalResourceAuthOnGlobalMutations,
                    action.Locations.FirstOrDefault() ?? Location.None,
                    action.Name,
                    controller.Name,
                    resource));
            }
        });
    }

    private static bool IsServiceMutation(IMethodSymbol method) =>
        method.ContainingType is { TypeKind: TypeKind.Interface } service &&
        service.ContainingNamespace?.ToDisplayString().StartsWith("Merchello.Core.", StringComparison.Ordinal) == true &&
        !ReadVerbs.Any(verb => method.Name.StartsWith(verb, StringComparison.Ordinal) && (method.Name.Length == verb.Length || !char.IsLower(method.Name[verb.Length])));

    /// <summary>The entity a service method changes: the one it returns, else the one it names, else the one its service manages.</summary>
    private static INamedTypeSymbol? FindSubject(IMethodSymbol method, EntityModel entities)
    {
        if (entities.FindEntityOf(GetResultType(method)) is { } returned)
        {
            return returned;
        }

        if (entities.FindEntityNamedIn(method.Name) is { } named)
        {
            return named;
        }

        // `DeleteAsync` returns a bool and names nothing. A store's own entity wins: the rule must not guess that a row is shared.
        return method.ContainingType.GetMembers().OfType<IMethodSymbol>()
                   .Select(x => entities.FindEntityOf(GetResultType(x))).OfType<INamedTypeSymbol>()
                   .OrderBy(entities.IsGlobalEntity)
                   .FirstOrDefault()
               ?? entities.FindEntityNamedIn(method.ContainingType.Name);
    }

    /// <summary>The <c>T</c> of <c>T</c>, <c>Task&lt;T&gt;</c>, <c>CrudResult&lt;T&gt;</c> and <c>Task&lt;CrudResult&lt;T&gt;&gt;</c>.</summary>
    private static ITypeSymbol GetResultType(IMethodSymbol method)
    {
        var type = method.ReturnType;
        while (type is INamedTypeSymbol { Name: "Task" or "ValueTask" or "CrudResult", TypeArguments.Length: 1 } wrapper)
        {
            type = wrapper.TypeArguments[0];
        }

        return type;
    }

    /// <summary>The facts of a method and of the methods of the same controller that it calls.</summary>
    private static List<MethodFacts> GetReachedMethods(IMethodSymbol start, ConcurrentDictionary<IMethodSymbol, MethodFacts> methods)
    {
        var visited = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default) { start };
        var reached = new List<MethodFacts>();
        IEnumerable<IMethodSymbol> level = [start];
        for (var depth = 0; depth <= MaxHelperDepth; depth++)
        {
            var facts = level.Where(methods.ContainsKey).Select(method => methods[method]).ToList();
            reached.AddRange(facts);
            level = facts.SelectMany(x => x.Callees).Where(visited.Add).ToList();
        }

        return reached;
    }

    private static bool TakesStoreContext(INamedTypeSymbol controller) =>
        controller.InstanceConstructors.SelectMany(x => x.Parameters).Any(x => x.Type.Name == "IStoreContext");

    private static bool InheritsFromMerchelloApiControllerBase(INamedTypeSymbol type)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current.Name == "MerchelloApiControllerBase")
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsMutatingAction(IMethodSymbol method)
    {
        var attributes = method.GetAttributes();
        var routes = attributes.Where(x => x.AttributeClass is { } type && MutatingHttpAttributeNames.Contains(type.Name)).ToList();
        return routes.Count > 0 &&
               !AnalyzerUtilities.HasAttributeWithReason(method, "WithoutGlobalAuthorizationAttribute") &&
               !method.Name.StartsWith("Preview", StringComparison.Ordinal) &&
               !method.Name.StartsWith("Validate", StringComparison.Ordinal) &&
               !routes.Any(IsTestRoute);
    }

    private static bool IsTestRoute(AttributeData route) =>
        route.ConstructorArguments.Length > 0 &&
        route.ConstructorArguments[0].Value is string template &&
        (template.EndsWith("/test", StringComparison.OrdinalIgnoreCase) || template.IndexOf("/test/", StringComparison.OrdinalIgnoreCase) >= 0);

    private sealed class MethodFacts
    {
        public bool ChecksAuthorization { get; set; }
        public string? GlobalResource { get; set; }
        public string? Mutation { get; set; }
        public bool HasUnknownSubject { get; set; }
        public bool UsesEntityService { get; set; }
        public ConcurrentBag<IMethodSymbol> Callees { get; } = [];
    }
}
