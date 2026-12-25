namespace Merchello.Authorization;

/// <summary>
/// Marks an action that changes an entity without a store column and does not ask
/// <see cref="GlobalResourceAuthorizationHelper"/>, so analyzer MERCH042 accepts it. Give the reason: the analyzer
/// ignores the mark when the reason is empty.
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
internal sealed class WithoutGlobalAuthorizationAttribute(string reason) : Attribute
{
    public string Reason => reason;
}
