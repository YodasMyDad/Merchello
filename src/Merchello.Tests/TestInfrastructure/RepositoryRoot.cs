namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// Finds the repository folder, for tests that read source files.
/// </summary>
internal static class RepositoryRoot
{
    public static string Path { get; } = Find();

    private static string Find()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder != null; folder = folder.Parent)
        {
            if (File.Exists(System.IO.Path.Combine(folder.FullName, "src", "Merchello.sln")))
            {
                return folder.FullName;
            }
        }

        throw new InvalidOperationException("Could not find the folder that contains src/Merchello.sln.");
    }
}
