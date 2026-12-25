using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Shouldly;

namespace Merchello.Tests.Analyzers.Infrastructure;

/// <summary>
/// Runs an analyzer on a snippet that is compiled against the real Merchello assemblies. The snippet uses the real
/// entities, services and base classes, so a test cannot pass on a stub that product code does not look like.
/// </summary>
internal static class ProductCodeAnalyzer
{
    private static readonly Lazy<ImmutableArray<MetadataReference>> References = new(() =>
        [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(path => MetadataReference.CreateFromFile(path))]);

    public static async Task<IReadOnlyList<string>> GetMessagesAsync(DiagnosticAnalyzer analyzer, string source)
    {
        var compilation = CSharpCompilation.Create(
            "Merchello.AnalyzerSubject",
            [CSharpSyntaxTree.ParseText(source, path: "Subject.cs")],
            References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        compilation.GetDiagnostics().Where(x => x.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

        var diagnostics = await compilation
            .WithAnalyzers([analyzer], new CompilationWithAnalyzersOptions(new AnalyzerOptions([]), onAnalyzerException: null, concurrentAnalysis: true, logAnalyzerExecutionTime: false))
            .GetAnalyzerDiagnosticsAsync();
        diagnostics.ShouldNotContain(x => x.Id == "AD0001", "The analyzer threw an exception.");
        return [.. diagnostics.OrderBy(x => x.Location.SourceSpan.Start).Select(x => x.GetMessage())];
    }
}
