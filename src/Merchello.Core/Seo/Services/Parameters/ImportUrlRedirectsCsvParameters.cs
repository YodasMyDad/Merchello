namespace Merchello.Core.Seo.Services.Parameters;

public class ImportUrlRedirectsCsvParameters
{
    public required Stream CsvStream { get; init; }
    public bool OverwriteExisting { get; init; }
    public string? ActorName { get; init; }
}
