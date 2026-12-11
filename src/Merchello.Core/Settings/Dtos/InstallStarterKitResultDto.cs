namespace Merchello.Core.Settings.Dtos;

/// <summary>
/// Result returned after installing a detected starter storefront kit.
/// </summary>
public class InstallStarterKitResultDto
{
    public bool Success { get; set; }

    public string Message { get; set; } = string.Empty;

    public string? Warning { get; set; }

    public bool AlreadyInstalled { get; set; }

    public int ItemsImported { get; set; }

    public string? StorefrontUrl { get; set; }
}
