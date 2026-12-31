namespace Merchello.Core.Data;

/// <summary>
/// Marks a method that reads the rows of every store on purpose, so analyzer MERCH033 accepts it. Give the reason: the
/// analyzer ignores the mark when the reason is empty.
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
internal sealed class CrossStoreQueryAttribute(string reason) : Attribute
{
    public string Reason => reason;
}
