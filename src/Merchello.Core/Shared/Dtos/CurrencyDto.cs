namespace Merchello.Core.Shared.Dtos;

/// <summary>
/// Represents an ISO 4217 currency option for backoffice configuration.
/// </summary>
public class CurrencyDto
{
    public string Code { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Symbol { get; set; } = string.Empty;

    public int DecimalPlaces { get; set; } = 2;
}
