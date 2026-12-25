using System.Reflection;

namespace Merchello.Tests.Protocols;

/// <summary>
/// The real service, but once, right before or after one of the named methods, something else happens: an error, or what
/// other requests and servers do meanwhile.
/// </summary>
internal class InterruptedService<TService> : DispatchProxy where TService : class
{
    private TService _service = null!;
    private string[] _methods = [];
    private Func<Task>? _interruption;
    private bool _isAfter;
    private Func<bool>? _isNow;

    /// <summary>Interrupts right before the first call of one of the methods.</summary>
    public static TService Create(TService service, Func<Task> interruption, params string[] methods) =>
        Create(service, interruption, isAfter: false, methods);

    /// <summary>Interrupts right before the first call of one of the methods for which the condition is true.</summary>
    public static TService CreateWhen(TService service, Func<Task> interruption, Func<bool> isNow, params string[] methods) =>
        Create(service, interruption, isAfter: false, methods, isNow);

    /// <summary>Interrupts right after the first call of an asynchronous method, or after the call that is chosen.</summary>
    public static TService CreateAfter(TService service, Func<Task> interruption, string method, Func<bool>? isNow = null) =>
        Create(service, interruption, isAfter: true, [method], isNow);

    private static TService Create(TService service, Func<Task> interruption, bool isAfter, string[] methods, Func<bool>? isNow = null)
    {
        var proxy = Create<TService, InterruptedService<TService>>();
        var interrupted = (InterruptedService<TService>)(object)proxy;
        interrupted._service = service;
        interrupted._methods = methods;
        interrupted._interruption = interruption;
        interrupted._isAfter = isAfter;
        interrupted._isNow = isNow;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (_interruption is { } interruption && _methods.Contains(targetMethod!.Name) && _isNow?.Invoke() != false)
        {
            _interruption = null;
            object? result = null;
            Task.Run(async () =>
            {
                if (_isAfter)
                {
                    result = targetMethod.Invoke(_service, args);
                    await (Task)result!;
                }

                await interruption();
            }).GetAwaiter().GetResult();
            if (_isAfter)
            {
                return result;
            }
        }

        return targetMethod!.Invoke(_service, args);
    }
}
