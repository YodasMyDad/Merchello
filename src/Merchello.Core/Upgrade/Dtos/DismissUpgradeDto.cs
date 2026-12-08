namespace Merchello.Core.Upgrade.Dtos;

/// <summary>
/// Request to dismiss or restore the Upgrade Assistant banner/prompt.
/// </summary>
public class DismissUpgradeDto
{
    public bool Dismissed { get; set; } = true;
}
