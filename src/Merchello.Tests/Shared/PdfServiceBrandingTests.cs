using System.Text;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shared.Services.Models;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Shared;

public class PdfServiceBrandingTests
{
    // Minimal valid 1x1 red RGB PNG (67 bytes)
    private static readonly byte[] ValidPngLogoBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC");

    private readonly IPdfService _pdfService = new PdfService();

    [Fact]
    public void DrawHeader_WithPngLogoTaxNumberStatusStampAndFooterNotes_SavesValidPdf()
    {
        var doc = _pdfService.CreateDocument("Branded Invoice");
        var (page, graphics) = _pdfService.AddPage(doc);

        var branding = new PdfHeaderBranding(
            LogoBytes: ValidPngLogoBytes,
            TaxRegistrationNumber: "GB 123 4567 89",
            StatusStamp: new PdfStatusStamp("PAID", PdfStatusStampTone.Positive));

        var y = _pdfService.DrawHeader(
            graphics,
            page,
            "Invoice INV-2026-001",
            "Merchello Store Ltd",
            "123 Commerce Street\nLondon EC1A 1BB",
            branding);

        y.ShouldBeGreaterThan(70);
        _pdfService.DrawText(graphics, "Line items body", 40, y, _pdfService.Fonts.Body);
        _pdfService.DrawFooter(
            graphics,
            page,
            1,
            1,
            DateTime.UtcNow,
            "Payment due within 30 days. Please quote invoice number on all bank transfers.\nCompany Reg No. 12345678 — VAT Reg GB 123 4567 89.");

        var bytes = _pdfService.SaveToBytes(doc);

        bytes.ShouldNotBeNull();
        bytes.Length.ShouldBeGreaterThan(5000);
        Encoding.ASCII.GetString(bytes, 0, 8).ShouldStartWith("%PDF-");
    }

    [Fact]
    public void DrawHeader_WithCorruptLogoBytes_FallsBackGracefullyWithoutThrowing()
    {
        var doc = _pdfService.CreateDocument("Corrupt Logo Fallback");
        var (page, graphics) = _pdfService.AddPage(doc);

        var branding = new PdfHeaderBranding(
            LogoBytes: [0x01, 0x02, 0x03, 0x04, 0x05],
            TaxRegistrationNumber: "VAT-999",
            StatusStamp: new PdfStatusStamp("UNPAID", PdfStatusStampTone.Danger));

        var y = _pdfService.DrawHeader(
            graphics,
            page,
            "Invoice INV-FALLBACK",
            "Merchello Store",
            "1 High St",
            branding);

        y.ShouldBeGreaterThan(70);
        var bytes = _pdfService.SaveToBytes(doc);
        Encoding.ASCII.GetString(bytes, 0, 8).ShouldStartWith("%PDF-");
    }

    [Theory]
    [InlineData("PAID", PdfStatusStampTone.Positive)]
    [InlineData("PARTIALLY PAID", PdfStatusStampTone.Warning)]
    [InlineData("UNPAID", PdfStatusStampTone.Danger)]
    [InlineData("CANCELLED", PdfStatusStampTone.Neutral)]
    public void DrawHeader_SupportsAllStatusStampTones(string label, PdfStatusStampTone tone)
    {
        var doc = _pdfService.CreateDocument($"Stamp {label}");
        var (page, graphics) = _pdfService.AddPage(doc);

        var y = _pdfService.DrawHeader(
            graphics,
            page,
            "Invoice",
            "Acme",
            null,
            new PdfHeaderBranding(StatusStamp: new PdfStatusStamp(label, tone)));

        y.ShouldBeGreaterThan(60);
        var bytes = _pdfService.SaveToBytes(doc);
        Encoding.ASCII.GetString(bytes, 0, 8).ShouldStartWith("%PDF-");
    }
}
