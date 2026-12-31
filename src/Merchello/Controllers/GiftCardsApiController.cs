using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Auditing.Services.Interfaces;
using Merchello.Core.Auditing.Services.Parameters;
using Merchello.Core.GiftCards.Dtos;
using Merchello.Core.GiftCards.Extensions;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Merchello.Controllers;

[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
[method: ActivatorUtilitiesConstructor]
public class GiftCardsApiController(
    IGiftCardService giftCardService,
    IPurchasedGiftCardService? purchasedGiftCardService,
    IAuditTrailService? auditTrailService,
    ILogger<GiftCardsApiController>? logger,
    IMerchelloCurrentUserPermissionService? currentUserPermissionService = null) : MerchelloApiControllerBase
{
    /// <summary>
    /// Gets the other services from the request.
    /// </summary>
    public GiftCardsApiController(IGiftCardService giftCardService)
        : this(giftCardService, null, null, null)
    {
    }

    private IPurchasedGiftCardService PurchasedGiftCards => purchasedGiftCardService ?? GetService<IPurchasedGiftCardService>();

    private IAuditTrailService AuditTrail => auditTrailService ?? GetService<IAuditTrailService>();

    // Who a card is for is customer data; a card itself is not.
    private bool CanViewCustomers => currentUserPermissionService.CanViewCustomers();

    private ILogger Logger => logger ?? GetService<ILogger<GiftCardsApiController>>();

    /// <summary>
    /// Do not put a whole code in <paramref name="search"/>: web servers and proxies write URLs to their logs. Use
    /// <c>POST gift-cards/search</c> for that.
    /// </summary>
    [HttpGet("gift-cards")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsRead)]
    [ProducesResponseType<GiftCardPageDto>(StatusCodes.Status200OK)]
    public Task<IActionResult> GetGiftCards(
        [FromQuery] GiftCardStatus? status = null,
        [FromQuery] GiftCardType? cardType = null,
        [FromQuery] string? search = null,
        [FromQuery] string? batchNumber = null,
        [FromQuery] Guid? customerId = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25,
        CancellationToken ct = default) =>
        SearchGiftCards(new GiftCardQueryDto
        {
            Status = status,
            CardType = cardType,
            Search = search,
            BatchNumber = batchNumber,
            CustomerId = customerId,
            Page = page,
            PageSize = pageSize
        }, ct);

    [HttpPost("gift-cards/search")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsRead)]
    [ProducesResponseType<GiftCardPageDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> SearchGiftCards([FromBody] GiftCardQueryDto query, CancellationToken ct = default)
    {
        var paged = await giftCardService.QueryGiftCardsAsync(new GiftCardQueryParameters
        {
            Status = query.Status,
            CardType = query.CardType,
            Search = query.Search,
            CanSearchCustomerEmail = CanViewCustomers,
            BatchNumber = query.BatchNumber,
            CustomerId = query.CustomerId,
            Page = query.Page,
            PageSize = query.PageSize
        }, ct);

        var items = paged.Items.Select(MapListItem).ToList();
        return Ok(new GiftCardPageDto(items, paged.TotalItems, paged.PageIndex, query.PageSize));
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

    /// <summary>
    /// Returns the full code of a card that was issued earlier. Every call is written to the audit trail first: a code
    /// that cannot be accounted for is not shown.
    /// </summary>
    [HttpPost("gift-cards/{id:guid}/reveal-code")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.GiftCardsViewCodes)]
    [ProducesResponseType<GiftCardCodeDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> RevealGiftCardCode(Guid id, CancellationToken ct = default)
    {
        // Only finds cards of the current store.
        var card = await giftCardService.GetGiftCardAsync(id, ct);
        if (card == null)
        {
            return NotFound();
        }

        var maskedCode = GiftCardCodeMask.Mask(card.Code);
        var logged = await AuditTrail.LogAsync(new LogAuditEntryParameters
        {
            StoreId = card.StoreId,
            EntityType = "GiftCard",
            EntityId = card.Id,
            EntityReference = maskedCode,
            Action = AuditAction.Viewed,
            ActionDescription = $"The full code of gift card {maskedCode} was revealed."
        }, ct);
        if (!logged.Success)
        {
            return Problem(title: "The audit trail could not record this, so the code is not shown.", statusCode: StatusCodes.Status500InternalServerError);
        }

        if (logged.ResultObject == null)
        {
            Logger.LogInformation(
                "The full code of gift card {GiftCardId} was revealed to {User}. The audit trail is switched off for this.",
                card.Id,
                User?.Identity?.Name);
        }

        return Ok(new GiftCardCodeDto { Code = card.Code, PhysicalCardNumber = card.PhysicalCardNumber });
    }

    [HttpPost("gift-cards/by-code")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsRead)]
    [ProducesResponseType<GiftCardDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public Task<IActionResult> FindGiftCardByCode([FromBody] FindGiftCardByCodeDto dto, CancellationToken ct = default) =>
        GetGiftCardByCode(dto.Code, ct);

    /// <summary>
    /// Kept for existing integrations. Use <c>POST gift-cards/by-code</c>: this one puts the code in a URL, and web
    /// servers and proxies write URLs to their logs.
    /// </summary>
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
    [Authorize(Policy = MerchelloAuthorizationPolicies.GiftCardsManage)]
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

        var detail = MapIssued(result.ResultObject!);
        if (result.ResultObject!.ExtendedData.TryGetValue("_TransientPin", out var pinObj))
        {
            detail.GeneratedPin = pinObj.UnwrapJsonElement()?.ToString();
        }

        return CreatedAtAction(nameof(GetGiftCard), new { id = detail.Id }, detail);
    }

    [HttpPost("gift-cards/bulk")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.GiftCardsManage)]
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
            var d = MapIssued(c);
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
    [Authorize(Policy = MerchelloAuthorizationPolicies.GiftCardsManage)]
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
    [Authorize(Policy = MerchelloAuthorizationPolicies.GiftCardsManage)]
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
    [Authorize(Policy = MerchelloAuthorizationPolicies.GiftCardsManage)]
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
    [Authorize(Policy = MerchelloAuthorizationPolicies.GiftCardsManage)]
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
    [Authorize(Policy = MerchelloAuthorizationPolicies.GiftCardsManage)]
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

    /// <summary>
    /// The bought gift cards of an order that staff can issue: a refund may have been for them, or they could not be saved.
    /// </summary>
    [HttpGet("gift-cards/purchased/{invoiceId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.GiftCardsManage)]
    [ProducesResponseType<List<WaitingGiftCardDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetWaitingGiftCards(Guid invoiceId, CancellationToken ct = default)
    {
        var waiting = await PurchasedGiftCards.GetWaitingAsync(invoiceId, ct);
        return Ok(waiting.Select(card => new WaitingGiftCardDto
        {
            LineItemId = card.LineItemId,
            IssuanceIndex = card.IssuanceIndex,
            Name = card.Name,
            Amount = card.Amount,
            CurrencyCode = card.CurrencyCode,
            UnclearRefundAmount = card.UnclearRefundAmount
        }).ToList());
    }

    /// <summary>
    /// Issues one of those cards, once, and sends it to its recipient like any other bought card.
    /// </summary>
    [HttpPost("gift-cards/purchased/{invoiceId:guid}/issue")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.GiftCardsManage)]
    [ProducesResponseType<GiftCardDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> IssueWaitingGiftCard(
        Guid invoiceId,
        [FromBody] IssueWaitingGiftCardDto dto,
        CancellationToken ct = default)
    {
        var result = await PurchasedGiftCards.IssueWaitingAsync(new IssueWaitingGiftCardParameters
        {
            InvoiceId = invoiceId,
            LineItemId = dto.LineItemId,
            IssuanceIndex = dto.IssuanceIndex,
            PerformedBy = User?.Identity?.Name ?? "Backoffice"
        }, ct);
        if (CrudErrors(result) is { } err)
        {
            return err;
        }

        return result.ResultObject == null
            ? Conflict(new { errors = result.Messages.Select(m => m.Message).ToList() })
            : Ok(MapDetail(result.ResultObject));
    }

    // Whoever issues a card sees its code once, to print it or send it on, with the recipient they entered.
    private GiftCardDetailDto MapIssued(GiftCard card)
    {
        var detail = MapDetail(card);
        detail.RecipientEmail = card.RecipientEmail;
        detail.RecipientName = card.RecipientName;
        detail.PersonalMessage = card.PersonalMessage;
        detail.Code = card.Code;
        detail.PhysicalCardNumber = card.PhysicalCardNumber;
        return detail;
    }

    private GiftCardListItemDto MapListItem(GiftCard card) => new()
    {
        Id = card.Id,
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
        RecipientEmail = CanViewCustomers ? card.RecipientEmail : CustomerDataMask.Email(card.RecipientEmail),
        RecipientName = CanViewCustomers ? card.RecipientName : CustomerDataMask.Text(card.RecipientName),
        BatchNumber = card.BatchNumber,
        ActivationDate = card.ActivationDate,
        ExpirationDate = card.ExpirationDate,
        DateCreated = card.DateCreated
    };

    private GiftCardDetailDto MapDetail(GiftCard card) => new()
    {
        Id = card.Id,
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
        RecipientEmail = CanViewCustomers ? card.RecipientEmail : CustomerDataMask.Email(card.RecipientEmail),
        RecipientName = CanViewCustomers ? card.RecipientName : CustomerDataMask.Text(card.RecipientName),
        BatchNumber = card.BatchNumber,
        ActivationDate = card.ActivationDate,
        ExpirationDate = card.ExpirationDate,
        DateCreated = card.DateCreated,
        PurchasedByCustomerId = card.PurchasedByCustomerId,
        IssuedToCustomerId = card.IssuedToCustomerId,
        PersonalMessage = CanViewCustomers ? card.PersonalMessage : CustomerDataMask.Text(card.PersonalMessage),
        SourceInvoiceId = card.SourceInvoiceId,
        SourceLineItemId = card.SourceLineItemId,
        PhysicalCardNumber = GiftCardCodeMask.IsSameSecret(card.PhysicalCardNumber, card.Code)
            ? giftCardService.MaskCode(card.Code)
            : card.PhysicalCardNumber,
        DateUpdated = card.DateUpdated,
        Transactions = (card.Transactions ?? [])
            .OrderByDescending(t => t.DateCreated)
            .Select(MapTransaction)
            .ToList()
    };

    private T GetService<T>() where T : notnull => HttpContext.RequestServices.GetRequiredService<T>();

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
