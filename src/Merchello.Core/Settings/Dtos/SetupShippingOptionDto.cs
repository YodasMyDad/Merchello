namespace Merchello.Core.Settings.Dtos;

/// <summary>
/// Starter flat-rate shipping option created during store setup.
/// </summary>
public class SetupShippingOptionDto
{
    public string Name { get; set; } = "Standard Shipping";

    public decimal Cost { get; set; }

    public int DaysFrom { get; set; } = 3;

    public int DaysTo { get; set; } = 5;

    public bool IsNextDay { get; set; }
}
