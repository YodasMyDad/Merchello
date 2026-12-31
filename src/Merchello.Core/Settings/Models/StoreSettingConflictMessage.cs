using Merchello.Core.Settings.Dtos;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Settings.Models;

/// <summary>
/// An error message that also says which setting was refused, so callers need not read the text.
/// </summary>
public class StoreSettingConflictMessage : ResultMessage
{
    public required StoreSettingConflictDto Conflict { get; init; }
}
