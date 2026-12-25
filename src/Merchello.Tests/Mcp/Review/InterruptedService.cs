using System.Reflection;
using System.Runtime.ExceptionServices;

namespace Merchello.Tests.Mcp.Review;

/// <summary>
/// A real service, with something that happens just before one of its methods runs for the first time.
/// </summary>
public class InterruptedService<T> : DispatchProxy where T : class
{
    private T _inner = null!;
    private string _methodName = null!;
    private Action? _before;

    public static T Create(T inner, string methodName, Action before)
    {
        var proxy = Create<T, InterruptedService<T>>();
        var service = (InterruptedService<T>)(object)proxy;
        (service._inner, service._methodName, service._before) = (inner, methodName, before);
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name == _methodName && _before is { } before)
        {
            _before = null;
            before();
        }

        try
        {
            return targetMethod.Invoke(_inner, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            ExceptionDispatchInfo.Throw(ex.InnerException);
            throw;
        }
    }
}
