using Merchello.Tests.TestInfrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Merchello.Tests.Customers;

/// <summary>
/// Reads the product source and lists every place that puts a value in an ExtendedData dictionary. A dictionary counts
/// as ExtendedData when the code calls it that, passes it to a parameter called that, or assigns it to something called
/// that. A key that a method receives as a parameter is looked up in the callers of that method.
/// </summary>
internal sealed class ExtendedDataWriteScanner
{
    private static readonly string[] ProductFolders =
        ["Merchello.Core", "Merchello", "Merchello.AI", "Merchello.Automate", "Merchello.Search", "Merchello.uSync", "Merchello.Deploy"];

    private const string ImplicitUsings = """
        global using System;
        global using System.Collections.Generic;
        global using System.IO;
        global using System.Linq;
        global using System.Net.Http;
        global using System.Threading;
        global using System.Threading.Tasks;
        """;

    private static readonly Lazy<IReadOnlyList<MetadataReference>> References = new(() =>
        [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(path => !Path.GetFileName(path).StartsWith("Merchello", StringComparison.Ordinal))
            .Select(path => MetadataReference.CreateFromFile(path))]);

    private readonly CSharpCompilation _compilation;
    private readonly IReadOnlyList<SyntaxTree> _trees;

    private ExtendedDataWriteScanner(IEnumerable<(string Path, string Source)> files)
    {
        _trees = [.. files.Select(file => CSharpSyntaxTree.ParseText(file.Source, path: file.Path))];
        _compilation = CSharpCompilation.Create(
            "Merchello.ProductSource",
            [CSharpSyntaxTree.ParseText(ImplicitUsings), .. _trees],
            References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
    }

    public static IReadOnlyList<ExtendedDataWrite> ScanProduct() =>
        Scan(ProductFiles().Select(file => (RelativePath(file), File.ReadAllText(file))));

    public static IReadOnlyList<ExtendedDataWrite> Scan(IEnumerable<(string Path, string Source)> files) =>
        new ExtendedDataWriteScanner(files).Scan();

    /// <summary>Every C# file of the packages, without generated files.</summary>
    public static IEnumerable<string> ProductFiles() =>
        ProductFolders
            .Select(folder => Path.Combine(RepositoryRoot.Path, "src", folder))
            .SelectMany(folder => Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories))
            .Where(file => !RelativePath(file).Split('/').Any(part => part is "obj" or "bin" or "node_modules"));

    public static string RelativePath(string file) =>
        Path.GetRelativePath(Path.Combine(RepositoryRoot.Path, "src"), file).Replace('\\', '/');

    private IReadOnlyList<ExtendedDataWrite> Scan()
    {
        var writes = _trees
            .Where(tree => tree.ToString().Contains("ExtendedData", StringComparison.OrdinalIgnoreCase))
            .AsParallel().AsOrdered()
            .SelectMany(FindWrites)
            .ToList();
        List<ExtendedDataWrite> found = [];
        HashSet<string> followed = [];
        while (writes.Count > 0)
        {
            found.AddRange(writes.Where(write => write.KeyParameter == null).Select(write => write.Write));
            var parameters = writes
                .Select(write => write.KeyParameter)
                .OfType<IParameterSymbol>()
                .Where(parameter => followed.Add($"{parameter.ContainingSymbol.ToDisplayString()}|{parameter.Name}"))
                .ToList();
            writes = [.. FindCallers(parameters)];
        }

        return found;
    }

    private sealed record Candidate(ExtendedDataWrite Write, IParameterSymbol? KeyParameter);

    private List<Candidate> FindCallers(List<IParameterSymbol> parameters)
    {
        var byMethod = parameters.ToLookup(p => p.ContainingSymbol.Name);
        if (parameters.Count == 0)
        {
            return [];
        }

        return [.. _trees
            .Where(tree => byMethod.Any(method => tree.ToString().Contains(method.Key, StringComparison.Ordinal)))
            .AsParallel().AsOrdered()
            .SelectMany(tree =>
            {
                var model = _compilation.GetSemanticModel(tree);
                return tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
                    .Where(call => byMethod.Contains(CalledName(call)))
                    .SelectMany(call => byMethod[CalledName(call)]
                        .Where(parameter => call.ArgumentList.Arguments.Count > 0 && Calls(call, parameter, model))
                        .Select(parameter => call.ArgumentList.Arguments.FirstOrDefault(a => ParameterName(a, model) == parameter.Name))
                        .OfType<ArgumentSyntax>()
                        .Select(argument => CreateCandidate(argument.Expression, CalledName(call), model)));
            })];
    }

    private static string CalledName(InvocationExpressionSyntax call) => call.Expression switch
    {
        MemberAccessExpressionSyntax member => member.Name.Identifier.Text,
        MemberBindingExpressionSyntax binding => binding.Name.Identifier.Text,
        SimpleNameSyntax name => name.Identifier.Text,
        _ => string.Empty
    };

    private static bool Calls(InvocationExpressionSyntax call, IParameterSymbol parameter, SemanticModel model) =>
        CalledMethod(call, model) is { } method &&
        (method.ReducedFrom ?? method).OriginalDefinition.Parameters.Any(p => p.Name == parameter.Name) &&
        method.ContainingType.Name.TrimStart('I') == parameter.ContainingType.Name.TrimStart('I');

    private static IMethodSymbol? CalledMethod(SyntaxNode call, SemanticModel model)
    {
        var info = model.GetSymbolInfo(call);
        return (info.Symbol ?? info.CandidateSymbols.FirstOrDefault()) as IMethodSymbol;
    }

    private List<Candidate> FindWrites(SyntaxTree tree)
    {
        var model = _compilation.GetSemanticModel(tree);
        var aliases = FindAliases(tree.GetRoot(), model);
        return [.. FindDictionaryWrites(tree.GetRoot(), model)
            .Where(write => IsExtended(write.Target) || aliases.Contains(write.Target))
            .Select(write => CreateCandidate(write.Key, write.Target, model))];
    }

    private static Candidate CreateCandidate(ExpressionSyntax key, string target, SemanticModel model)
    {
        var constant = model.GetConstantValue(key);
        return new Candidate(
            new ExtendedDataWrite(
                key.SyntaxTree.FilePath,
                key.GetLocation().GetLineSpan().StartLinePosition.Line + 1,
                target,
                constant is { HasValue: true, Value: string text } ? text : key.ToString(),
                constant.HasValue),
            constant.HasValue ? null : FindKeyParameter(key, model));
    }

    /// <summary>The parameter a key comes from, also through a variable such as <c>var name = key.Trim()</c>.</summary>
    private static IParameterSymbol? FindKeyParameter(ExpressionSyntax key, SemanticModel model) => model.GetSymbolInfo(key).Symbol switch
    {
        IParameterSymbol parameter => parameter,
        ILocalSymbol { DeclaringSyntaxReferences: [var reference] } when reference.GetSyntax() is VariableDeclaratorSyntax { Initializer.Value: { } value } =>
            value.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
                .Select(name => model.GetSymbolInfo(name).Symbol)
                .OfType<IParameterSymbol>()
                .FirstOrDefault(parameter => parameter.Type.SpecialType == SpecialType.System_String),
        _ => null
    };

    /// <summary>Names of variables that end up in something called ExtendedData.</summary>
    private static HashSet<string> FindAliases(SyntaxNode root, SemanticModel model)
    {
        HashSet<string> aliases = [];
        foreach (var node in root.DescendantNodes())
        {
            var value = node switch
            {
                AssignmentExpressionSyntax assignment when IsExtended(assignment.Left.ToString()) => assignment.Right,
                ArgumentSyntax { Expression: IdentifierNameSyntax } argument when IsExtended(ParameterName(argument, model)) => argument.Expression,
                ReturnStatementSyntax { Expression: { } returned }
                    when returned.FirstAncestorOrSelf<MethodDeclarationSyntax>() is { } method && IsExtended(method.Identifier.Text) => returned,
                _ => null
            };
            aliases.UnionWith(value?.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Select(x => x.Identifier.Text) ?? []);
        }

        return aliases;
    }

    private static IEnumerable<(ExpressionSyntax Key, string Target)> FindDictionaryWrites(SyntaxNode root, SemanticModel model)
    {
        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case AssignmentExpressionSyntax { Left: ElementAccessExpressionSyntax { ArgumentList.Arguments: [var index] } access }
                    when IsStringDictionary(model.GetTypeInfo(access.Expression).Type):
                    yield return (index.Expression, access.Expression.ToString());
                    break;

                case InvocationExpressionSyntax
                {
                    Expression: MemberAccessExpressionSyntax { Name.Identifier.Text: "Add" or "TryAdd" } member,
                    ArgumentList.Arguments: [var key, _]
                } when IsStringDictionary(model.GetTypeInfo(member.Expression).Type):
                    yield return (key.Expression, member.Expression.ToString());
                    break;

                case BaseObjectCreationExpressionSyntax { Initializer: { } initializer } creation
                    when IsStringDictionary(model.GetTypeInfo(creation).Type ?? model.GetTypeInfo(creation).ConvertedType):
                    foreach (var item in initializer.Expressions)
                    {
                        if (item is AssignmentExpressionSyntax { Left: ImplicitElementAccessSyntax { ArgumentList.Arguments: [var name] } })
                        {
                            yield return (name.Expression, Target(creation, model));
                        }
                        else if (item is InitializerExpressionSyntax { Expressions: [var first, _] })
                        {
                            yield return (first, Target(creation, model));
                        }
                    }

                    break;
            }
        }
    }

    private static bool IsExtended(string name) => name.Contains("xtended", StringComparison.Ordinal);

    private static string ParameterName(ArgumentSyntax argument, SemanticModel model) =>
        argument.NameColon?.Name.Identifier.Text ??
        (argument.Parent is ArgumentListSyntax { Parent: { } call } list &&
         CalledMethod(call, model) is { } method &&
         list.Arguments.IndexOf(argument) is var index && index < method.Parameters.Length
            ? method.Parameters[index].Name
            : string.Empty);

    private static string Target(SyntaxNode creation, SemanticModel model) => creation.Parent switch
    {
        AssignmentExpressionSyntax assignment => assignment.Left.ToString(),
        EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax variable } => variable.Identifier.Text,
        ArgumentSyntax argument => ParameterName(argument, model),
        ParenthesizedExpressionSyntax or ConditionalExpressionSyntax or BinaryExpressionSyntax => Target(creation.Parent, model),
        _ => string.Empty
    };

    private static bool IsStringDictionary(ITypeSymbol? type) =>
        type is INamedTypeSymbol { Name: "Dictionary" or "IDictionary", TypeArguments: [var key, var value] } &&
        key.SpecialType == SpecialType.System_String &&
        value.SpecialType is SpecialType.System_Object or SpecialType.System_String;
}
