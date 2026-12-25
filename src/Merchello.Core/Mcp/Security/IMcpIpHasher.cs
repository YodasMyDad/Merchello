namespace Merchello.Core.Mcp.Security;

/// <summary>
/// Turns the IP address of an MCP client into a keyed value. The same address gives the same value, so staff can see that
/// two records came from one place, but the address cannot be found by hashing every possible address.
/// </summary>
public interface IMcpIpHasher
{
    string? Hash(string? ipAddress);

    /// <summary>
    /// Turns a value stored by an earlier version, a hash without a key, into the value <see cref="Hash"/> gives for the
    /// same address. Null when the text is not such a value.
    /// </summary>
    string? UpgradeUnkeyedHash(string? storedValue);
}
