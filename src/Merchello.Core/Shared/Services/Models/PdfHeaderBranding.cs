namespace Merchello.Core.Shared.Services.Models;

/// <summary>
/// Optional branding metadata drawn in a PDF header (logo, tax registration ID, status stamp).
/// </summary>
public sealed record PdfHeaderBranding(
    byte[]? LogoBytes = null,
    string? TaxRegistrationNumber = null,
    PdfStatusStamp? StatusStamp = null);
