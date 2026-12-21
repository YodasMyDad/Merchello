namespace Merchello.Core.BackInStock.Dtos;

public class BackInStockSubscribeResultDto
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public bool AlreadySubscribed { get; set; }
    public bool IsWaitlistEnabled { get; set; } = true;
}
