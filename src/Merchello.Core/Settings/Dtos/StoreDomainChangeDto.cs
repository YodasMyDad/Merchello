namespace Merchello.Core.Settings.Dtos;

/// <summary>
/// One added, edited or removed domain binding.
/// </summary>
public class StoreDomainChangeDto
{
    /// <summary>
    /// The binding to edit or remove. Leave it out to add one.
    /// </summary>
    public Guid? Id { get; set; }

    /// <summary>
    /// The new binding. Leave it out to remove the binding.
    /// </summary>
    public StoreDomainInputDto? Value { get; set; }

    /// <summary>
    /// The binding the user was looking at. When it is different by now, nothing is saved.
    /// </summary>
    public StoreDomainInputDto? ExpectedValue { get; set; }
}
