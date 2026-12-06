using System.Text;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// Reads <c>src/Merchello/Startup.cs</c> together with all modular registration files under
/// <c>src/Merchello/DependencyInjection/</c> for startup registration drift tests.
/// </summary>
internal static class StartupSourceReader
{
    public static string ReadAllRegistrationSources()
    {
        var merchelloDir = ResolveMerchelloProjectDirectory();
        var startupPath = Path.Combine(merchelloDir, "Startup.cs");
        if (!File.Exists(startupPath))
        {
            throw new FileNotFoundException($"Unable to locate Startup.cs at {startupPath}");
        }

        var sb = new StringBuilder();
        sb.AppendLine(File.ReadAllText(startupPath));

        var diDir = Path.Combine(merchelloDir, "DependencyInjection");
        if (Directory.Exists(diDir))
        {
            foreach (var file in Directory.GetFiles(diDir, "*.cs").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                sb.AppendLine();
                sb.AppendLine(File.ReadAllText(file));
            }
        }

        return sb.ToString();
    }

    private static string ResolveMerchelloProjectDirectory()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            var merchelloDir = Path.Combine(current.FullName, "src", "Merchello");
            if (File.Exists(Path.Combine(merchelloDir, "Startup.cs")))
            {
                return merchelloDir;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Unable to locate src/Merchello from test base directory.");
    }
}
