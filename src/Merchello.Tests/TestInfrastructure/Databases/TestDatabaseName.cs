using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Merchello.Tests.TestInfrastructure.Databases;

/// <summary>
/// The name of a throwaway SQL Server database. It says which process made it: process space, process id and start time.
/// So a later test run can tell a database that is in use from one whose owner was killed.
/// </summary>
internal static partial class TestDatabaseName
{
    public const string Prefix = "MerchelloAudit_Tests_";

    // For a database of another process space: its processes cannot be seen from here.
    private static readonly TimeSpan AbandonedAfter = TimeSpan.FromHours(6);

    private static readonly string Space =
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(DescribeProcessSpace())))[..8];

    /// <summary>A new unique name that belongs to <paramref name="owner"/>.</summary>
    public static string Create(Process owner) => Create(owner.Id, owner.StartTime);

    public static string Create(int processId, DateTime processStart) =>
        $"{Prefix}{Space}_{processId}_{new DateTimeOffset(processStart).ToUnixTimeSeconds()}_{Guid.NewGuid():N}";

    /// <summary>Whether this class made the name. No other database may ever be dropped.</summary>
    public static bool IsValid(string name) => Pattern().IsMatch(name);

    /// <summary>
    /// Whether the process that made the database is gone. <see cref="SqlServerTestServer"/> also asks the server, which
    /// refuses to drop a database that has a connection.
    /// </summary>
    /// <param name="age">How long ago the database was created.</param>
    public static bool IsAbandoned(string name, TimeSpan age)
    {
        var match = Pattern().Match(name);
        if (!match.Success)
        {
            return false;
        }

        return match.Groups["space"].Value == Space
            ? !IsRunning(int.Parse(match.Groups["pid"].Value, CultureInfo.InvariantCulture), long.Parse(match.Groups["start"].Value, CultureInfo.InvariantCulture))
            : age > AbandonedAfter;
    }

    /// <summary>
    /// The group of processes this process can see. A computer name is not enough: containers can share one, and WSL has
    /// the name of the Windows computer it runs on. On Linux the boot id is the kernel and the namespace is the container.
    /// </summary>
    private static string DescribeProcessSpace() => OperatingSystem.IsLinux()
        ? $"{File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim()}|{new FileInfo("/proc/self/ns/pid").LinkTarget}"
        : $"{Environment.OSVersion.Platform}|{Environment.MachineName}";

    private static bool IsRunning(int processId, long start)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            // The system may have given the id to a newer process. Linux works out the start time with a small error.
            return Math.Abs(new DateTimeOffset(process.StartTime).ToUnixTimeSeconds() - start) <= 2;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
        catch (Win32Exception)
        {
            // A process of another user. It may be the owner, so its database stays.
            return true;
        }
    }

    [GeneratedRegex("^" + Prefix + "(?<space>[0-9a-f]{8})_(?<pid>[0-9]{1,9})_(?<start>[0-9]{1,12})_[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
