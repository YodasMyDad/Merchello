using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.GiftCards.Dtos;
using Merchello.Core.GiftCards.Extensions;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Merchello.Controllers;

[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class GiftCardsApiController(IGiftCardService giftCardService) : MerchelloApiControllerBase
{
    [HttpGet("gift-cards")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsRead)]
    [ProducesResponseType<GiftCardPageDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetGiftCards(
        [FromQuery] GiftCardStatus? status = null,
        [FromQuery] GiftCardType? cardType = null,
        [FromQuery] string? search = null,
        [FromQuery] string? batchNumber = null,
        [FromQuery] Guid? customerId = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25,
        CancellationToken ct = default)
    {
        var paged = await giftCardService.QueryGiftCardsAsync(new GiftCardQueryParameters
        {
            Status = status,
            CardType = cardType,
            Search = search,
            BatchNumber = batchNumber,
            CustomerId = customerId,
            Page = page,
            PageSize = pageSize
        }, ct);

        var items = paged.Items.Select(MapListItem).ToList();
        return Ok(new GiftCardPageDto(items, paged.TotalItems, paged.PageIndex, pageSize));
    }

    [HttpGet("gift-cards/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsRead)]
    [ProducesResponseType<GiftCardDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetGiftCard(Guid id, CancellationToken ct = default)
    {
        var card = await giftCardService.GetGiftCardAsync(id, ct);
        if (card == null)
        {
            return NotFound();
        }

        return Ok(MapDetail(card));
    }

    [HttpGet("gift-cards/by-code/{code}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsRead)]
    [ProducesResponseType<GiftCardDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetGiftCardByCode(string code, CancellationToken ct = default)
    {
        var card = await giftCardService.GetGiftCardByCodeAsync(code, ct);
        if (card == null)
        {
            return NotFound();
        }

        var detail = await giftCardService.GetGiftCardAsync(card.Id, ct);
        return Ok(MapDetail(detail ?? card));
    }

    [HttpPost("gift-cards")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsWrite)]
    [ProducesResponseType<GiftCardDetailDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateGiftCard([FromBody] CreateGiftCardDto dto, CancellationToken ct = default)
    {
        var result = await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = dto.InitialBalance,
            CurrencyCode = dto.CurrencyCode,
            CardType = dto.CardType,
            IsReloadable = dto.IsReloadable,
            ActivateImmediately = dto.ActivateImmediately,
            GeneratePin = dto.GeneratePin,
            CustomCode = dto.CustomCode,
            CodePrefix = dto.CodePrefix,
            Pin = dto.Pin,
            IssuedToCustomerId = dto.IssuedToCustomerId,
            RecipientEmail = dto.RecipientEmail,
            RecipientName = dto.RecipientName,
            PersonalMessage = dto.PersonalMessage,
            ExpirationDate = dto.ExpirationDate,
            PhysicalCardNumber = dto.PhysicalCardNumber,
            BatchNumber = dto.BatchNumber,
            PerformedBy = User?.Identity?.Name ?? "Backoffice"
        }, ct);

        if (CrudErrors(result) is { } err)
        {
            return err;
        }

        var detail = MapDetail(result.ResultObject!);
        if (result.ResultObject!.ExtendedData.TryGetValue("_TransientPin", out var pinObj))
        {
            detail.GeneratedPin = pinObj.UnwrapJsonElement()?.ToString();
        }

        return CreatedAtAction(nameof(GetGiftCard), new { id = detail.Id }, detail);
    }

    [HttpPost("gift-cards/bulk")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsWrite)]
    [ProducesResponseType<BulkGenerateGiftCardsResultDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> BulkGenerateGiftCards([FromBody] BulkGenerateGiftCardsDto dto, CancellationToken ct = default)
    {
        var result = await giftCardService.BulkGenerateAsync(new BulkGenerateGiftCardsParameters
        {
            Count = dto.Count,
            InitialBalance = dto.InitialBalance,
            CurrencyCode = dto.CurrencyCode,
            CardType = dto.CardType,
            IsReloadable = dto.IsReloadable,
            ActivateImmediately = dto.ActivateImmediately,
            GeneratePin = dto.GeneratePin,
            CodePrefix = dto.CodePrefix,
            BatchNumber = dto.BatchNumber,
            ExpirationDate = dto.ExpirationDate,
            PerformedBy = User?.Identity?.Name ?? "Backoffice"
        }, ct);

        if (CrudErrors(result) is { } err)
        {
            return err;
        }

        var cards = result.ResultObject ?? [];
        var mapped = cards.Select(c =>
        {
            var d = MapDetail(c);
            if (c.ExtendedData.TryGetValue("_TransientPin", out var pinObj))
            {
                d.GeneratedPin = pinObj.UnwrapJsonElement()?.ToString();
            }

            return d;
        }).ToList();

        return StatusCode(StatusCodes.Status201Created, new BulkGenerateGiftCardsResultDto
        {
            BatchNumber = cards.FirstOrDefault()?.BatchNumber ?? string.Empty,
            GeneratedCount = mapped.Count,
            GiftCards = mapped
        });
    }

    [HttpPost("gift-cards/{id:guid}/activate")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsWrite)]
    [ProducesResponseType<GiftCardDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ActivateGiftCard(Guid id, CancellationToken ct = default)
    {
        var result = await giftCardService.ActivateGiftCardAsync(id, User?.Identity?.Name ?? "Backoffice", ct);
        if (CrudErrors(result) is { } err)
        {
            return err;
        }

        var refreshed = await giftCardService.GetGiftCardAsync(id, ct);
        return Ok(MapDetail(refreshed ?? result.ResultObject!));
    }

    [HttpPost("gift-cards/{id:guid}/suspend")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsWrite)]
    [ProducesResponseType<GiftCardDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SuspendGiftCard(Guid id, [FromBody] GiftCardReasonDto? dto, CancellationToken ct = default)
    {
        var result = await giftCardService.SuspendGiftCardAsync(id, dto?.Reason, User?.Identity?.Name ?? "Backoffice", ct);
        if (CrudErrors(result) is { } err)
        {
            return err;
        }

        var refreshed = await giftCardService.GetGiftCardAsync(id, ct);
        return Ok(MapDetail(refreshed ?? result.ResultObject!));
    }

    [HttpPost("gift-cards/{id:guid}/cancel")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsWrite)]
    [ProducesResponseType<GiftCardDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CancelGiftCard(Guid id, [FromBody] GiftCardReasonDto? dto, CancellationToken ct = default)
    {
        var result = await giftCardService.CancelGiftCardAsync(id, dto?.Reason, User?.Identity?.Name ?? "Backoffice", ct);
        if (CrudErrors(result) is { } err)
        {
            return err;
        }

        var refreshed = await giftCardService.GetGiftCardAsync(id, ct);
        return Ok(MapDetail(refreshed ?? result.ResultObject!));
    }

    [HttpPost("gift-cards/{id:guid}/reload")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsWrite)]
    [ProducesResponseType<GiftCardDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ReloadGiftCard(Guid id, [FromBody] ReloadGiftCardDto dto, CancellationToken ct = default)
    {
        var result = await giftCardService.ReloadAsync(new ReloadGiftCardParameters
        {
            GiftCardId = id,
            Amount = dto.Amount,
            Description = dto.Description,
            PerformedBy = User?.Identity?.Name ?? "Backoffice"
        }, ct);

        if (CrudErrors(result) is { } err)
        {
            return err;
        }

        var refreshed = await giftCardService.GetGiftCardAsync(id, ct);
        return Ok(MapDetail(refreshed ?? result.ResultObject!));
    }

    [HttpPost("gift-cards/{id:guid}/adjust")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsWrite)]
    [ProducesResponseType<GiftCardDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> AdjustGiftCardBalance(Guid id, [FromBody] AdjustGiftCardBalanceDto dto, CancellationToken ct = default)
    {
        var result = await giftCardService.AdjustBalanceAsync(new AdjustGiftCardBalanceParameters
        {
            GiftCardId = id,
            DeltaAmount = dto.DeltaAmount,
            Reason = dto.Reason,
            PerformedBy = User?.Identity?.Name ?? "Backoffice"
        }, ct);

        if (CrudErrors(result) is { } err)
        {
            return err;
        }

        var refreshed = await giftCardService.GetGiftCardAsync(id, ct);
        return Ok(MapDetail(refreshed ?? result.ResultObject!));
    }

    [HttpGet("gift-cards/{id:guid}/transactions")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsRead)]
    [ProducesResponseType<List<GiftCardTransactionDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetGiftCardTransactions(Guid id, CancellationToken ct = default)
    {
        var txs = await giftCardService.GetTransactionsAsync(id, ct);
        return Ok(txs.Select(MapTransaction).ToList());
    }

    private GiftCardListItemDto MapListItem(GiftCard card) => new()
    {
        Id = card.Id,
        Code = card.Code,
        MaskedCode = giftCardService.MaskCode(card.Code),
        CardType = card.CardType,
        InitialBalance = card.InitialBalance,
        CurrentBalance = card.CurrentBalance,
        CurrencyCode = card.CurrencyCode,
        Status = card.Status,
        StatusLabel = card.Status.GetStatusLabel(),
        StatusCssClass = card.Status.GetStatusCssClass(),
        IsReloadable = card.IsReloadable,
        HasPin = !string.IsNullOrWhiteSpace(card.PinHash) || !string.IsNullOrWhiteSpace(card.Pin),
        RecipientEmail = card.RecipientEmail,
        RecipientName = card.RecipientName,
        BatchNumber = card.BatchNumber,
        ActivationDate = card.ActivationDate,
        ExpirationDate = card.ExpirationDate,
        DateCreated = card.DateCreated
    };

    private GiftCardDetailDto MapDetail(GiftCard card) => new()
    {
        Id = card.Id,
        Code = card.Code,
        MaskedCode = giftCardService.MaskCode(card.Code),
        CardType = card.CardType,
        InitialBalance = card.InitialBalance,
        CurrentBalance = card.CurrentBalance,
        CurrencyCode = card.CurrencyCode,
        Status = card.Status,
        StatusLabel = card.Status.GetStatusLabel(),
        StatusCssClass = card.Status.GetStatusCssClass(),
        IsReloadable = card.IsReloadable,
        HasPin = !string.IsNullOrWhiteSpace(card.PinHash) || !string.IsNullOrWhiteSpace(card.Pin),
        RecipientEmail = card.RecipientEmail,
        RecipientName = card.RecipientName,
        BatchNumber = card.BatchNumber,
        ActivationDate = card.ActivationDate,
        ExpirationDate = card.ExpirationDate,
        DateCreated = card.DateCreated,
        PurchasedByCustomerId = card.PurchasedByCustomerId,
        IssuedToCustomerId = card.IssuedToCustomerId,
        PersonalMessage = card.PersonalMessage,
        SourceInvoiceId = card.SourceInvoiceId,
        SourceLineItemId = card.SourceLineItemId,
        PhysicalCardNumber = card.PhysicalCardNumber,
        DateUpdated = card.DateUpdated,
        Transactions = (card.Transactions ?? [])
            .OrderByDescending(t => t.DateCreated)
            .Select(MapTransaction)
            .ToList()
    };

    private static GiftCardTransactionDto MapTransaction(GiftCardTransaction tx) => new()
    {
        Id = tx.Id,
        GiftCardId = tx.GiftCardId,
        TransactionType = tx.TransactionType,
        TransactionTypeLabel = tx.TransactionType.GetTransactionTypeLabel(),
        Amount = tx.Amount,
        BalanceAfter = tx.BalanceAfter,
        InvoiceId = tx.InvoiceId,
        PaymentId = tx.PaymentId,
        ReturnId = tx.ReturnId,
        Description = tx.Description,
        TransactionReference = tx.TransactionReference,
        PerformedBy = tx.PerformedBy,
        DateCreated = tx.DateCreated
    };
}
