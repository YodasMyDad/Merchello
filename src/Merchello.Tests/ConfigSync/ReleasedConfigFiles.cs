using Merchello.Tests.TestInfrastructure;

namespace Merchello.Tests.ConfigSync;

/// <summary>
/// Files that the released packages of Merchello 2.14.2 exported on Windows and on Linux (the .NET SDK container), from
/// a site with the stores <c>uk</c> and <c>de</c>.
/// </summary>
internal static class ReleasedConfigFiles
{
    public static readonly Guid UkStoreId = new("11111111-1111-4111-8111-111111111111");
    public static readonly Guid DeStoreId = new("22222222-2222-4222-8222-222222222222");

    /// <param name="exportedOn"><c>windows</c> or <c>linux</c>.</param>
    public static string GetFolder(string exportedOn) =>
        Path.Combine(RepositoryRoot.Path, "src", "Merchello.Tests", "ConfigSync", "Released-2.14.2", exportedOn);

    public static string ReadDeployPackage(string exportedOn) =>
        File.ReadAllText(Path.Combine(GetFolder(exportedOn), "deploy-package.json"));
}
