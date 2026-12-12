using System;
using System.Collections.Immutable;
using Merchello.ArchitectureAnalyzers.Diagnostics;
using Merchello.ArchitectureAnalyzers.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Merchello.ArchitectureAnalyzers.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class NoRootRelativeUriAgainstBaseUriAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.NoRootRelativeUriAgainstBaseUri];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterOperationAction(AnalyzeObjectCreation, OperationKind.ObjectCreation);
        context.RegisterOperationAction(AnalyzeTryCreate, OperationKind.Invocation);
    }

    // `Uri.TryCreate(baseUri, "/path", out var uri)` combines a base and a relative URI exactly like `new Uri(baseUri, "/path")`.
    private static void AnalyzeTryCreate(OperationAnalysisContext context)
    {
        if (AnalyzerUtilities.IsTestAssembly(context.Compilation))
        {
            return;
        }

        if (context.Operation is not IInvocationOperation { TargetMethod.Name: "TryCreate" } invocation ||
            invocation.TargetMethod.ContainingType?.ToDisplayString() != "System.Uri" ||
            invocation.TargetMethod.Parameters.Length != 3 ||
            invocation.TargetMethod.Parameters[0].Type.ToDisplayString().TrimEnd('?') != "System.Uri")
        {
            return;
        }

        foreach (var argument in invocation.Arguments)
        {
            if (argument.Parameter?.Ordinal != 1)
            {
                continue;
            }

            var relativeArg = AnalyzerUtilities.UnwrapConversions(argument.Value);
            if (StartsWithForwardSlash(relativeArg))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.NoRootRelativeUriAgainstBaseUri,
                    invocation.Syntax.GetLocation(),
                    relativeArg.Syntax.ToString()));
            }
        }
    }

    private static void AnalyzeObjectCreation(OperationAnalysisContext context)
    {
        if (AnalyzerUtilities.IsTestAssembly(context.Compilation))
        {
            return;
        }

        if (context.Operation is not IObjectCreationOperation creation ||
            creation.Type?.ToDisplayString() != "System.Uri" ||
            creation.Arguments.Length < 2)
        {
            return;
        }

        // First argument must be System.Uri (baseUri)
        if (creation.Arguments[0].Value.Type?.ToDisplayString() != "System.Uri")
        {
            return;
        }

        var relativeArg = AnalyzerUtilities.UnwrapConversions(creation.Arguments[1].Value);
        if (!StartsWithForwardSlash(relativeArg))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.NoRootRelativeUriAgainstBaseUri,
            creation.Syntax.GetLocation(),
            relativeArg.Syntax.ToString()));
    }

    private static bool StartsWithForwardSlash(IOperation operation)
    {
        var unwrapped = AnalyzerUtilities.UnwrapConversions(operation);

        if (unwrapped.ConstantValue is { HasValue: true, Value: string constantText })
        {
            return constantText.StartsWith("/", StringComparison.Ordinal);
        }

        if (unwrapped is IInterpolatedStringOperation interpolated && interpolated.Parts.Length > 0)
        {
            if (interpolated.Parts[0] is IInterpolatedStringTextOperation textPart &&
                textPart.Text.ConstantValue is { HasValue: true, Value: string leadingText })
            {
                return leadingText.StartsWith("/", StringComparison.Ordinal);
            }

            return false;
        }

        if (unwrapped is IBinaryOperation { OperatorKind: BinaryOperatorKind.Add } binary)
        {
            return StartsWithForwardSlash(binary.LeftOperand);
        }

        if (unwrapped is IConditionalOperation ternary)
        {
            return (ternary.WhenTrue is not null && StartsWithForwardSlash(ternary.WhenTrue))
                || (ternary.WhenFalse is not null && StartsWithForwardSlash(ternary.WhenFalse));
        }

        return false;
    }
}
