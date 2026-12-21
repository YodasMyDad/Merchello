namespace Merchello.Core.Returns.Services.Parameters;

public class UpdateReturnNotesParameters
{
    public required Guid ReturnId { get; init; }
    public string? StaffNotes { get; init; }
}
