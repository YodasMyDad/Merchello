using System.ComponentModel.DataAnnotations;
using Merchello.Core.Settings.Models;

namespace Merchello.Core.Settings.Dtos;

public class UpdateStoreMetadataDto
{
    [Required]
    [MaxLength(200)]
    public string DisplayName { get; set; } = string.Empty;

    public bool IsActive { get; set; } = true;

    public bool IsDefault { get; set; }

    public int SortOrder { get; set; }

    public StoreMode? StoreMode { get; set; }

    public List<Guid>? AllowedUserGroupKeys { get; set; }
}
