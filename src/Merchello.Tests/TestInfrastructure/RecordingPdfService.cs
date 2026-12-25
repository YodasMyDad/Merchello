using System.Reflection;
using Merchello.Core.Shared.Services.Interfaces;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// Draws with the real PDF service and keeps every text and table row, because embedded fonts make a finished PDF unreadable.
/// </summary>
public class RecordingPdfService : DispatchProxy
{
    private IPdfService _inner = null!;

    public List<string> Rows { get; } = [];

    public static (IPdfService Service, List<string> Rows) Create(IPdfService inner)
    {
        var service = Create<IPdfService, RecordingPdfService>();
        var recorder = (RecordingPdfService)(object)service;
        recorder._inner = inner;
        return (service, recorder.Rows);
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        foreach (var argument in args ?? [])
        {
            if (argument is string text)
            {
                Rows.Add(text);
            }
            else if (argument is IEnumerable<string[]> rows)
            {
                Rows.AddRange(rows.Select(row => string.Join(" | ", row)));
            }
        }

        return targetMethod!.Invoke(_inner, args);
    }
}
