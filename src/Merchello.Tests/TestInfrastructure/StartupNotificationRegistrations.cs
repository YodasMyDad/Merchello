using System.Text.RegularExpressions;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// The notification handler registrations a real site makes at startup, read from source.
/// </summary>
internal static class StartupNotificationRegistrations
{
    private static readonly Regex RegistrationPattern = new(
        @"AddNotification(?<kind>Async)?Handler<\s*(?<notif>[^,>]+)\s*,\s*(?<handler>[^>\s]+)\s*>",
        RegexOptions.Compiled);

    // Whole-line comments only, so a commented-out registration does not count and URLs in strings are left alone.
    private static readonly Regex CommentLinePattern = new(@"^\s*//.*$", RegexOptions.Compiled | RegexOptions.Multiline);

    private static readonly Lazy<IReadOnlyList<(bool IsAsync, string Notification, string Handler)>> Registrations =
        new(() => Parse(StartupSourceReader.ReadAllRegistrationSources()));

    public static IReadOnlyList<(bool IsAsync, string Notification, string Handler)> All => Registrations.Value;

    public static IReadOnlyList<(bool IsAsync, string Notification, string Handler)> Parse(string source) =>
        RegistrationPattern.Matches(CommentLinePattern.Replace(source, string.Empty))
            .Select(m => (
                m.Groups["kind"].Value == "Async",
                SimpleName(m.Groups["notif"].Value),
                SimpleName(m.Groups["handler"].Value)))
            .ToList();

    /// <summary>
    /// Fails when a test host registers an async handler that a real site would not run.
    /// </summary>
    public static void EnsureRegistered(Type handlerType, Type notificationType)
    {
        if (!All.Contains((true, notificationType.Name, handlerType.Name)))
        {
            throw new InvalidOperationException(
                $"{handlerType.Name} is registered for {notificationType.Name} in the test fixture but not at startup. " +
                "Add it to src/Merchello/DependencyInjection/MerchelloBuilderExtensions.Notifications.cs.");
        }
    }

    private static string SimpleName(string typeName) => typeName.Trim().Split('.')[^1];
}
