namespace Merchello.Core.Shared.Services.Models;

/// <summary>
/// Semantic color tone for a PDF status stamp badge (e.g., PAID, UNPAID, PARTIALLY PAID).
/// </summary>
public enum PdfStatusStampTone
{
    Neutral = 0,
    Positive = 1,
    Warning = 2,
    Danger = 3
}
