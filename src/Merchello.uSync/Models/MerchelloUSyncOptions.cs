namespace Merchello.uSync.Models;

/// <summary>
/// Configuration options for <c>Umbraco.Community.Merchello.uSync</c> bound from <c>Merchello:uSync</c> (P6.1).
/// </summary>
public class MerchelloUSyncOptions
{
    public const string SectionName = "Merchello:uSync";

    /// <summary>When true, uSync's export, report and import include Merchello's store configuration.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// When true, uSync's own <c>ImportAtStartup</c> imports Merchello's files as well. The files then overwrite the changes
    /// that were made in the Backoffice, at every start. It does nothing when uSync's setting is off.
    /// </summary>
    public bool ImportAtStartup { get; set; }

    /// <summary>Relative folder under the site content root where Merchello config files are written.</summary>
    public string FolderPath { get; set; } = "uSync/v18/Merchello";
}
