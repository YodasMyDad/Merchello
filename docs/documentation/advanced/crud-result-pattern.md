---
description: How Merchello services return business validation errors and warnings without exceptions using CrudResult<T> and CrudResultExtensions.
---

# CrudResult Pattern

Merchello uses `CrudResult<T>` for service mutations that can fail for business reasons (duplicate codes, invalid date ranges, missing references), reserving exceptions for unexpected failures.

## Core Types

```csharp
public interface IResult
{
    bool Success { get; }
}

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

- **`Success` is computed** — `true` whenever `Messages` contains zero `ResultMessageType.Error` items.
- **`ResultObject`** holds the created/updated entity on success, or `null` on failure.
- **`Messages`** can carry errors, warnings, and success messages together.

## When to Use CrudResult

| Operation | Return Type |
| --- | --- |
| Mutations that can fail (Create, Update, Delete, state transitions) | `Task<CrudResult<T>>` |
| Queries (Get, List, Exists) | `Task<T?>`, `Task<List<T>>`, `Task<bool>`, etc. |

## Extension Methods (`CrudResultExtensions`)

Located in `Merchello.Core.Shared.Extensions`:

| Method | Target | Behavior |
| --- | --- | --- |
| `AddErrorMessage(message)` | `CrudResult<T>` | Appends an `Error` message (flips `Success` to `false`). |
| `AddWarningMessage(message)` | `CrudResult<T>` | Appends a `Warning` message (does not affect `Success`). |
| `AddSuccessMessage(message)` | `CrudResult<T>` | Appends a `Success` message (does not affect `Success`). |
| `ErrorMessages()` | `List<ResultMessage>` | Returns `Error` messages only. |
| `WarningMessages()` | `List<ResultMessage>` | Returns `Warning` messages only. |
| `LogBadMessages(logger)` | `CrudResult<T>` | Logs both errors and warnings to `ILogger<TR>`. |
| `LogErrorMessages(logger)` | `CrudResult<T>` | Logs errors only to `ILogger<TR>`. |
| `LogWarningMessages(logger)` | `CrudResult<T>` | Logs warnings only to `ILogger<TR>`. |

## Usage Examples

### Returning Results from a Service

```csharp
public async Task<CrudResult<Discount>> CreateAsync(
    CreateDiscountParameters parameters,
    CancellationToken ct)
{
    var result = new CrudResult<Discount>();

    if (string.IsNullOrWhiteSpace(parameters.Name))
    {
        result.AddErrorMessage("Discount name is required.");
        return result;
    }

    if (parameters.EndsAt < DateTime.UtcNow.AddDays(1))
        result.AddWarningMessage("This discount expires within 24 hours.");

    var discount = discountFactory.Create(parameters);
    await SaveDiscountAsync(discount, ct);

    result.AddSuccessMessage("Discount created successfully.");
    result.ResultObject = discount;
    return result;
}
```

### Checking Results in Services and Controllers

```csharp
// Service-to-service: log and propagate
var result = await discountService.CreateAsync(parameters, ct);
if (!result.Success)
{
    result.LogErrorMessages(logger);
    return result;
}
var discount = result.ResultObject!;
```

```csharp
// Controller: return 400 with error messages
[HttpPost]
public async Task<IActionResult> Create(CreateDiscountDto dto, CancellationToken ct)
{
    var result = await discountService.CreateAsync(MapParameters(dto), ct);
    if (!result.Success)
    {
        var errors = result.Messages.ErrorMessages().Select(m => m.Message);
        return BadRequest(new { errors });
    }

    return Ok(MapToDto(result.ResultObject!));
}
```

### Common Patterns

**Propagating failures across different result types:**

```csharp
var invoiceResult = await invoiceService.CreateOrderFromBasketAsync(basket, session, cancellationToken: ct);
if (!invoiceResult.Success)
{
    var orderResult = new CrudResult<Order>();
    orderResult.Messages.AddRange(invoiceResult.Messages);
    return orderResult;
}
```

**Accumulating multiple validation errors before returning:**

```csharp
var result = new CrudResult<Product>();

if (string.IsNullOrWhiteSpace(parameters.Name)) result.AddErrorMessage("Product name is required.");
if (parameters.Price < 0) result.AddErrorMessage("Price cannot be negative.");
if (string.IsNullOrWhiteSpace(parameters.Sku)) result.AddErrorMessage("SKU is required.");

if (!result.Success)
    return result;
```

## Key Files

| File | Description |
| --- | --- |
| `src/Merchello.Core/Shared/Models/IResult.cs` | `IResult` interface |
| `src/Merchello.Core/Shared/Models/CrudResult.cs` | `CrudResult<T>` class |
| `src/Merchello.Core/Shared/Models/ResultMessage.cs` | `ResultMessage` class |
| `src/Merchello.Core/Shared/Models/Enums/ResultMessageType.cs` | `ResultMessageType` enum |
| `src/Merchello.Core/Shared/Extensions/CrudResultExtensions.cs` | Message, filter, and logging extensions |

## Related Guides

- [Factories Reference](factories.md)
- [Umbraco EF Core Notes](umbraco-ef-core.md)
- [Admin API Overview](../api/admin-api.md)
