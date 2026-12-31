namespace Merchello.Core.Settings.Dtos;

/// <summary>
/// Changes single domain bindings of a store. Bindings that are not named stay as they are.
/// </summary>
public class ChangeStoreDomainsDto
{
    public List<StoreDomainChangeDto> Changes { get; set; } = [];
}
