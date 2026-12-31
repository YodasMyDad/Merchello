namespace Merchello.Core.ConfigSync.Dtos;

/// <summary>A part of a config file that knows which settings the file has.</summary>
public abstract class ConfigSyncSectionDto
{
    /// <summary>
    /// Paths of the settings in the file, such as <c>checkout.primaryColor</c>. An import leaves every other setting of an
    /// existing item alone: the version that wrote the file did not know it. It is <c>null</c> for a section that was made
    /// in code, which counts as complete.
    /// </summary>
    internal IReadOnlySet<string>? FieldsInFile { get; set; }

    internal bool IsInFile(string field) => FieldsInFile?.Contains(field) != false;

    internal ConfigSyncSectionDto Copy() => (ConfigSyncSectionDto)MemberwiseClone();
}
