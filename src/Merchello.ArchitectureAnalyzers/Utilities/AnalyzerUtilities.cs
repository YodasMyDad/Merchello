using System;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Merchello.ArchitectureAnalyzers.Utilities;

internal static class AnalyzerUtilities
{
    private static readonly ImmutableHashSet<string> ScalarTypeDisplayNames = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "bool",
        "byte",
        "char",
        "decimal",
        "double",
        "float",
        "int",
        "long",
        "short",
        "string",
        "uint",
        "ulong",
        "ushort",
        "System.Guid",
        "System.DateTime",
        "System.DateTimeOffset",
        "System.TimeSpan");

    public static INamedTypeSymbol? GetType(Compilation compilation, string metadataName)
        => compilation.GetTypeByMetadataName(metadataName);

    public static bool InheritsFromOrEquals(ITypeSymbol? symbol, ITypeSymbol? baseType)
    {
        if (symbol is null || baseType is null)
        {
            return false;
        }

        if (SymbolEqualityComparer.Default.Equals(symbol, baseType))
        {
            return true;
        }

        if (symbol is INamedTypeSymbol namedType)
        {
            var current = namedType.BaseType;
            while (current is not null)
            {
                if (SymbolEqualityComparer.Default.Equals(current, baseType))
                {
                    return true;
                }

                current = current.BaseType;
            }

            foreach (var @interface in namedType.AllInterfaces)
            {
                if (SymbolEqualityComparer.Default.Equals(@interface, baseType))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static bool IsControllerType(INamedTypeSymbol type, INamedTypeSymbol? controllerBaseType)
    {
        if (type.TypeKind != TypeKind.Class)
        {
            return false;
        }

        if (type.Name.EndsWith("Controller", StringComparison.Ordinal))
        {
            return true;
        }

        return InheritsFromOrEquals(type, controllerBaseType);
    }

    public static bool IsServiceType(INamedTypeSymbol type)
    {
        if (type.TypeKind != TypeKind.Class)
        {
            return false;
        }

        if (!type.Name.EndsWith("Service", StringComparison.Ordinal))
        {
            return false;
        }

        var ns = type.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        return ns.Contains(".Services", StringComparison.Ordinal);
    }

    public static bool IsServiceOrController(INamedTypeSymbol type, INamedTypeSymbol? controllerBaseType)
        => IsControllerType(type, controllerBaseType) || IsServiceType(type);

    public static bool IsTaskLike(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol namedType)
        {
            return false;
        }

        var fullName = namedType.ConstructedFrom.ToDisplayString();
        return fullName == "System.Threading.Tasks.Task"
            || fullName == "System.Threading.Tasks.Task<TResult>"
            || fullName == "System.Threading.Tasks.ValueTask"
            || fullName == "System.Threading.Tasks.ValueTask<TResult>";
    }

    public static bool HasCancellationTokenParameter(IMethodSymbol method)
        => method.Parameters.Any(p => p.Type.ToDisplayString() == "System.Threading.CancellationToken");

    public static bool IsCrudResultReturnType(ITypeSymbol returnType)
    {
        if (returnType is INamedTypeSymbol namedReturnType)
        {
            if (IsCrudResultNamedType(namedReturnType))
            {
                return true;
            }

            var constructed = namedReturnType.ConstructedFrom.ToDisplayString();
            if (constructed is "System.Threading.Tasks.Task<TResult>" or "System.Threading.Tasks.ValueTask<TResult>")
            {
                return namedReturnType.TypeArguments.Any(t => t is INamedTypeSymbol arg && IsCrudResultNamedType(arg));
            }
        }

        return false;
    }

    private static bool IsCrudResultNamedType(INamedTypeSymbol type)
        => type.Name == "CrudResult"
           && type.Arity == 1
           && type.ContainingNamespace.ToDisplayString().EndsWith(".Shared.Models", StringComparison.Ordinal);

    public static bool IsScalarLike(ITypeSymbol type)
    {
        if (type.TypeKind == TypeKind.Enum)
        {
            return true;
        }

        if (type is INamedTypeSymbol named && named.IsGenericType)
        {
            var genericDef = named.ConstructedFrom.ToDisplayString();
            if (genericDef is "System.Nullable<T>")
            {
                return IsScalarLike(named.TypeArguments[0]);
            }
        }

        return ScalarTypeDisplayNames.Contains(type.ToDisplayString());
    }

    /// <summary>
    /// True when <paramref name="type"/> is Merchello's <c>IStoreContext</c> interface or implements it.
    /// </summary>
    public static bool IsStoreContextType(ITypeSymbol? type)
        => type is not null && (IsStoreContextInterface(type) || type.AllInterfaces.Any(IsStoreContextInterface));

    /// <summary>
    /// True when <paramref name="invocation"/> calls a member on an <c>IStoreContext</c> receiver: an instance member
    /// invoked on a store context, or an extension method whose <c>this</c> parameter is a store context.
    /// </summary>
    public static bool HasStoreContextReceiver(IInvocationOperation invocation)
    {
        var method = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
        if (method.IsExtensionMethod)
        {
            return method.Parameters.Length > 0 && IsStoreContextType(method.Parameters[0].Type);
        }

        return !method.IsStatic && IsStoreContextType(invocation.Instance?.Type ?? method.ContainingType);
    }

    private static bool IsStoreContextInterface(ITypeSymbol type)
        => type.TypeKind == TypeKind.Interface &&
           type.Name == "IStoreContext" &&
           (type.ContainingNamespace?.ToDisplayString() ?? string.Empty).StartsWith("Merchello", StringComparison.Ordinal);

    /// <summary>True when the method carries this attribute and says why. An empty reason does not count.</summary>
    public static bool HasAttributeWithReason(IMethodSymbol method, string attributeName) =>
        method.GetAttributes().Any(x =>
            x.AttributeClass?.Name == attributeName &&
            x.ConstructorArguments.Length > 0 &&
            x.ConstructorArguments[0].Value is string reason &&
            !string.IsNullOrWhiteSpace(reason));

    public static bool IsTestAssembly(Compilation compilation)
        => compilation.AssemblyName?.EndsWith(".Tests", StringComparison.Ordinal) == true;

    public static IOperation UnwrapConversions(IOperation operation)
    {
        var current = operation;
        while (current is IConversionOperation or IParenthesizedOperation)
        {
            current = current switch
            {
                IConversionOperation conversion => conversion.Operand,
                IParenthesizedOperation parenthesized => parenthesized.Operand,
                _ => current
            };
        }

        return current;
    }

    public static IArgumentOperation? FindEnclosingArgument(IAnonymousFunctionOperation lambdaOperation)
    {
        var parent = lambdaOperation.Parent;
        while (parent is IDelegateCreationOperation or IConversionOperation or IParenthesizedOperation)
        {
            parent = parent.Parent;
        }

        return parent as IArgumentOperation;
    }
}
