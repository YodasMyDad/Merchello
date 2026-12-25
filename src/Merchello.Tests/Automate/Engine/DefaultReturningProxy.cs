using System.Reflection;

namespace Merchello.Tests.Automate.Engine;

/// <summary>
/// Implements an interface that tests cannot name because it is internal to Umbraco Automate. Every call
/// completes and returns the default value.
/// </summary>
public class DefaultReturningProxy : DispatchProxy
{
    private static readonly MethodInfo FromResultMethod = typeof(Task).GetMethod(nameof(Task.FromResult))!;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var returnType = targetMethod!.ReturnType;
        if (returnType == typeof(Task))
        {
            return Task.CompletedTask;
        }

        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var resultType = returnType.GetGenericArguments()[0];
            var result = resultType.IsValueType ? Activator.CreateInstance(resultType) : null;
            return FromResultMethod.MakeGenericMethod(resultType).Invoke(null, [result]);
        }

        return returnType.IsValueType && returnType != typeof(void) ? Activator.CreateInstance(returnType) : null;
    }
}
