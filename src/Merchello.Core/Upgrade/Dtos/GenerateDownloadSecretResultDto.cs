namespace Merchello.Core.Upgrade.Dtos;

/// <summary>
/// Cryptographically strong DownloadTokenSecret plus copy-paste setup snippets.
/// </summary>
public class GenerateDownloadSecretResultDto
{
    public string Secret { get; set; } = string.Empty;
    public string EnvironmentVariableName { get; set; } = "Merchello__DownloadTokenSecret";
    public string UserSecretsCommand { get; set; } = string.Empty;
    public string AppSettingsSnippet { get; set; } = string.Empty;
}
