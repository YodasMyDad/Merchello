---
description: How Merchello services return business validation errors and warnings without exceptions using CrudResult<T> and CrudResultExtensions.
---

# CrudResult Pattern

Merchello uses `CrudResult<T>` for service mutations that can fail for business reasons (duplicate codes, invalid dates, missing references; enforced across core service mutations by Roslyn analyzer `MERCH007` `CrudResultForMutations`), reserving exceptions for unexpected failures. Queries (`Get`, `List`, `Exists`) return `Task<T?>`, `Task<List<T>>`, or `Task<bool>` directly. For lightweight non-CRUD internal operations that only need a single error string (such as upsell/checkout helper actions), Merchello also provides `OperationResult<T>` (`Ok(data)` / `Fail(errorMessage)`, implementing `IResult`).

## Core Types

```csharp
public interface IResult { bool Success { get; } }

public class CrudResult<T> : IResult
{
    public T? ResultObject { get; set; }
    public List<ResultMessage> Messages { get; set; } = [];
    public bool Success => Messages.All(x => x.ResultMessageType != ResultMessageType.Error);
}

public class ResultMessage
{
    public ResultMessageType ResultMessageType { get; set; }
    public string? Message { get; set; }
}

public enum ResultMessageType { Success, Warning, Error }
```

`Success` is computed (`true` when zero `Error` messages exist). `ResultObject` holds the entity on success or `null` on failure.

## Extension Methods (`CrudResultExtensions`)

Namespace: `Merchello.Core.Shared.Extensions`:

| Method | Target | Behavior |
| --- | --- | --- |
| `AddErrorMessage(message)` | `CrudResult<T>` | Appends an `Error` message (flips `Success` to `false`). |
| `AddWarningMessage(message)` / `AddSuccessMessage(message)` | `CrudResult<T>` | Appends a `Warning` or `Success` message without flipping `Success`. |
| `ErrorMessages()` / `WarningMessages()` | `List<ResultMessage>` | Filters messages by type. |
| `LogBadMessages(logger)` / `LogErrorMessages(logger)` / `LogWarningMessages(logger)` | `CrudResult<T>` | Logs errors/warnings to `ILogger<TR>`. |

## Usage Patterns

```csharp
// Service: accumulate errors or warnings without throwing
public async Task<CrudResult<Discount>> CreateAsync(CreateDiscountParameters p, CancellationToken ct)
{
    var result = new CrudResult<Discount>();
    if (string.IsNullOrWhiteSpace(p.Name)) result.AddErrorMessage("Discount name is required.");
    if (!result.Success) return result;

    if (p.EndsAt < DateTime.UtcNow.AddDays(1))
        result.AddWarningMessage("This discount expires within 24 hours.");

    var discount = discountFactory.Create(p);
    await SaveDiscountAsync(discount, ct);
    result.AddSuccessMessage("Discount created successfully.");
    result.ResultObject = discount;
    return result;
}

// Controller (inheriting MerchelloApiControllerBase):
// CrudError(result) returns 404 when an error mentions "not found", else 400 with the first message (or null on success).
// CrudErrors(result) returns 404 when any error mentions "not found", else 400 with { errors: [...] }.
var result = await discountService.CreateAsync(MapParameters(dto), ct);
if (CrudErrors(result) is { } error)
    return error;
return Ok(MapToDto(result.ResultObject!));

// Cross-type propagation between services
if (!invoiceResult.Success)
{
    var orderResult = new CrudResult<Order>();
    orderResult.Messages.AddRange(invoiceResult.Messages);
    return orderResult;
}
```

**Key files:** `src/Merchello.Core/Shared/Models/{IResult,CrudResult,ResultMessage}.cs`, `src/Merchello.Core/Shared/OperationResult.cs`, `Enums/ResultMessageType.cs`, `Extensions/CrudResultExtensions.cs`, `src/Merchello/Controllers/MerchelloApiControllerBase.cs`.

## Related Guides

- [Factories Reference](factories.md) | [Umbraco EF Core Notes](umbraco-ef-core.md) | [Admin API Overview](../api/admin-api.md)
