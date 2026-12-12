namespace Merchello.Core.Email;

/// <summary>
/// Ambient <see cref="AsyncLocal{T}"/> carrier for outbound SMTP headers (such as RFC 8058
/// <c>List-Unsubscribe</c> and <c>List-Unsubscribe-Post</c>) that Umbraco's <c>EmailMessage</c>
/// model does not expose directly.
/// </summary>
public static class MerchelloEmailHeadersContext
{
    private static readonly AsyncLocal<IReadOnlyDictionary<string, string>?> AmbientHeaders = new();

    /// <summary>
    /// Gets the outbound custom headers active for the current async execution flow, if any.
    /// </summary>
    public static IReadOnlyDictionary<string, string>? CurrentHeaders => AmbientHeaders.Value;

    /// <summary>
    /// Establishes a scoped set of outbound headers for the current async execution flow.
    /// Restores the previous header scope upon disposal.
    /// </summary>
    public static IDisposable BeginScope(IReadOnlyDictionary<string, string>? headers)
    {
        var previous = AmbientHeaders.Value;
        AmbientHeaders.Value = headers is { Count: > 0 } ? headers : null;
        return new HeaderScope(previous);
    }

    private sealed class HeaderScope(IReadOnlyDictionary<string, string>? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            AmbientHeaders.Value = previous;
        }
    }
}
