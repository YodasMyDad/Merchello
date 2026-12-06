namespace Merchello.Core.Settings.Dtos;

/// <summary>
/// Request payload for dismissing or restoring the Getting Started checklist.
/// </summary>
public class DismissGettingStartedDto
{
    public bool Dismissed { get; set; } = true;
}
