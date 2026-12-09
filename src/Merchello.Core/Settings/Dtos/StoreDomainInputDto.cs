using System.ComponentModel.DataAnnotations;

namespace Merchello.Core.Settings.Dtos;

public class StoreDomainInputDto
{
    public Guid? UmbracoRootKey { get; set; }

    [MaxLength(255)]
    public string? Hostname { get; set; }

    [MaxLength(128)]
    public string? PathPrefix { get; set; }

    [MaxLength(20)]
    public string? Culture { get; set; }

    public bool IsPrimary { get; set; }
}
