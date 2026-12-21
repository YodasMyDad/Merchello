namespace Merchello.Core.Shared.Services.Models;

/// <summary>
/// Status stamp badge rendered in a PDF document header (e.g., PAID, UNPAID).
/// </summary>
public sealed record PdfStatusStamp(string Label, PdfStatusStampTone Tone);
