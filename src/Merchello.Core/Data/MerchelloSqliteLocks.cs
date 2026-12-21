namespace Merchello.Core.Data;

/// <summary>
/// Dedicated lock identifiers registered in Umbraco's <c>umbracoLock</c> table for SQLite write-scope promotion.
/// Uses IDs well outside Umbraco's built-in lock range (-1000, -331..-348) to prevent collisions.
/// </summary>
public static class MerchelloSqliteLocks
{
    /// <summary>
    /// Dedicated <c>umbracoLock.id</c> row updated at the start of Merchello SQLite write scopes
    /// to promote Umbraco's <c>BEGIN DEFERRED</c> transaction to a <c>RESERVED</c> write lock before any <c>SELECT</c>.
    /// </summary>
    public const int WriteLockId = -9001;

    /// <summary>
    /// Dedicated <c>umbracoLock.name</c> value for <see cref="WriteLockId"/>.
    /// </summary>
    public const string WriteLockName = "Merchello.SqliteWrite";
}
