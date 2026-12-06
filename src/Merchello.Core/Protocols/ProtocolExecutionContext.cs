namespace Merchello.Core.Protocols;

/// <summary>
/// Ambient execution context indicating that the current async flow is executing a stateless
/// commerce protocol operation (e.g., UCP). Allows shared checkout services to bypass cookie-backed
/// HttpContext.Session and persist session state through <see cref="Services.Interfaces.IProtocolSessionStore"/>.
/// </summary>
public static class ProtocolExecutionContext
{
    private static readonly AsyncLocal<bool> IsActiveFlag = new();

    public static bool IsProtocolExecution => IsActiveFlag.Value;

    public static IDisposable BeginScope()
    {
        var previous = IsActiveFlag.Value;
        IsActiveFlag.Value = true;
        return new RestoreScope(previous);
    }

    private sealed class RestoreScope(bool previous) : IDisposable
    {
        public void Dispose() => IsActiveFlag.Value = previous;
    }
}
