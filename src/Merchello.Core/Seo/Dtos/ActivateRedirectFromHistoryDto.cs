namespace Merchello.Core.Seo.Dtos;

public class ActivateRedirectFromHistoryDto
{
    public int StatusCode { get; set; } = 301;
    public string? TargetPath { get; set; }
}
