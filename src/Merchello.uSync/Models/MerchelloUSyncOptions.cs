namespace Merchello.uSync.Models;

/// <summary>
/// Configuration options for <c>Umbraco.Community.Merchello.uSync</c> bound from <c>Merchello:uSync</c> (P6.1).
/// </summary>
public class MerchelloUSyncOptions
{
    public const string SectionName = "Merchello:uSync";

    /// <summary>When true, hooks uSync Export and Import lifecycle notifications automatically.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Relative folder under the site content root where Merchello config files are written.</summary>
    public string FolderPath { get; set; } = "uSync/v19/Merchello";
}
