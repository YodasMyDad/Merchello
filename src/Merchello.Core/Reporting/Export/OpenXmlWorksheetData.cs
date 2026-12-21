namespace Merchello.Core.Reporting.Export;

internal sealed class OpenXmlWorksheetData(
    string name,
    IReadOnlyList<string> headers,
    IReadOnlyList<IReadOnlyList<OpenXmlCellValue>> rows)
{
    public string Name { get; } = name;
    public IReadOnlyList<string> Headers { get; } = headers;
    public IReadOnlyList<IReadOnlyList<OpenXmlCellValue>> Rows { get; } = rows;
}
