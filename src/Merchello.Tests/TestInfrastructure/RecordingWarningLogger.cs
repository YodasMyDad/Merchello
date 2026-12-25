using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// Keeps the warnings and errors of a service.
/// </summary>
public sealed class RecordingWarningLogger<T>(ConcurrentQueue<string> lines) : ILogger<T>
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel level) => level >= LogLevel.Warning;
    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> format)
    {
        if (level >= LogLevel.Warning) lines.Enqueue($"{level}: {format(state, ex)} {ex?.GetBaseException().Message}");
    }
}
