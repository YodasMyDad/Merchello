namespace Merchello.Automate.Bridge;

/// <summary>
/// Ambient recursion suppression scope for Merchello Automate actions.
/// Used alongside Umbraco Automate's native <c>IAutomationOriginAccessor</c> cycle tracking so
/// actions that explicitly opt into suppressing re-triggers do not emit recursive bridge notifications.
/// </summary>
public static class MerchelloAutomateRecursionContext
{
    private static readonly AsyncLocal<int> SuppressionDepth = new();

    public static bool IsSuppressed => SuppressionDepth.Value > 0;

    public static IDisposable Suppress()
    {
        SuppressionDepth.Value++;
        return new SuppressionScope();
    }

    private sealed class SuppressionScope : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (SuppressionDepth.Value > 0)
            {
                SuppressionDepth.Value--;
            }
        }
    }
}
