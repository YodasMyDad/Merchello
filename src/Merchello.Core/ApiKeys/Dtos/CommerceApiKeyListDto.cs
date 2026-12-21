namespace Merchello.Core.ApiKeys.Dtos;

public class CommerceApiKeyListDto
{
    public List<CommerceApiKeyDto> Items { get; set; } = [];
    public int TotalCount { get; set; }
}
