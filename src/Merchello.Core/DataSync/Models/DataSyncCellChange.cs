namespace Merchello.Core.DataSync.Models;

/// <summary>
/// What one cell of an import file asks for, compared with the value the record has now.
/// </summary>
/// <param name="Kind">Keep the current value, set a new one, or clear it.</param>
/// <param name="Value">The new value when <paramref name="Kind"/> is <see cref="DataSyncCellChangeKind.Set"/>.</param>
public readonly record struct DataSyncCellChange<T>(DataSyncCellChangeKind Kind, T? Value)
{
    public bool IsChange => Kind != DataSyncCellChangeKind.Keep;
    public bool IsClear => Kind == DataSyncCellChangeKind.Clear;
    public bool IsSet => Kind == DataSyncCellChangeKind.Set;

    public T? Or(T? current) => Kind == DataSyncCellChangeKind.Keep ? current : Value;
}
