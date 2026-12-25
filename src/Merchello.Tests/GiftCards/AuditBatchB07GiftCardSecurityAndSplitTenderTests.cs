using Merchello.Core;
using Merchello.Core.Accounting.Handlers.Interfaces;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Data;
using Merchello.Core.GiftCards.Factories;
using Merchello.Core.GiftCards.Handlers;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Notifications.GiftCard;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Services;
using Merchello.Testing.Host;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.GiftCards;

[Collection("Integration Tests")]
public class AuditBatchB07GiftCardSecurityAndSplitTenderTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB07GiftCardSecurityAndSplitTenderTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task S07_01_BulkGenerateAsync_NeverPersistsTransientPinToDatabase()
    {
        var giftCardService = _fixture.GetService<IGiftCardService>();

        var bulkResult = await giftCardService.BulkGenerateAsync(new BulkGenerateGiftCardsParameters
        {
            Count = 3,
            InitialBalance = 50m,
            CurrencyCode = "USD",
            GeneratePin = true,
            ActivateImmediately = true,
            BatchNumber = "BATCH-S0701"
        });

        bulkResult.Success.ShouldBeTrue();
        bulkResult.ResultObject.ShouldNotBeNull();
        bulkResult.ResultObject.Count.ShouldBe(3);

        // In-memory return still carries one-time _TransientPin for backoffice display
        foreach (var returnedCard in bulkResult.ResultObject)
        {
            returnedCard.ExtendedData.ContainsKey("_TransientPin").ShouldBeTrue();
            returnedCard.Pin.ShouldBeNull();
            returnedCard.PinHash.ShouldNotBeNullOrWhiteSpace();
        }

        // Fresh DB reload proves plaintext _TransientPin was NEVER written to SQL
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var cardIds = bulkResult.ResultObject.Select(c => c.Id).ToList();
        using var scope = scopeProvider.CreateScope();
        var persistedCards = await scope.ExecuteWithContextAsync(async db =>
            await db.GiftCards
                .AsNoTracking()
                .Where(g => cardIds.Contains(g.Id))
                .ToListAsync());
        scope.Complete();

        persistedCards.Count.ShouldBe(3);
        foreach (var persisted in persistedCards)
        {
            persisted.ExtendedData.ContainsKey("_TransientPin").ShouldBeFalse();
            persisted.Pin.ShouldBeNull();
            persisted.PinHash.ShouldNotBeNullOrWhiteSpace();
        }
    }

    [Fact]
    public async Task S07_02_GiftCardPurchaseFulfilment_ConcurrentMinting_Over200Cards_StoreBScope_AndClawback()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer(email: "gc-buyer@example.com");
        var warehouse = dataBuilder.CreateWarehouse();
        var shippingOption = dataBuilder.CreateShippingOption(warehouse: warehouse);

        var storeB = new MerchelloStore
        {
            Id = Guid.NewGuid(),
            StoreKey = "store-b-gc",
            DisplayName = "Store B",
            IsDefault = false,
            IsActive = true
        };

        var invoice = dataBuilder.CreateInvoice(total: 100m, customer: customer);
        invoice.StoreId = storeB.Id;
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption);
        var giftCardLine = new LineItem
        {
            OrderId = order.Id,
            Name = "$50 Digital Gift Card",
            Sku = "GC-50",
            Quantity = 2,
            Amount = 50m,
            LineItemType = LineItemType.GiftCard
        };
        order.LineItems!.Add(giftCardLine);
        var payment = dataBuilder.CreatePayment(invoice, amount: 100m);
        payment.PaymentSuccess = true;
        payment.CaptureStatus = PaymentCaptureStatus.Captured;

        // Seed 205 existing historical gift cards for the same customer to verify no 200-card pagination cap bug
        var historicalCards = Enumerable.Range(0, 205).Select(i => new GiftCard
        {
            StoreId = storeB.Id,
            Code = $"GC-HIST-{i:D4}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}",
            CurrencyCode = "USD",
            InitialBalance = 10m,
            CurrentBalance = 10m,
            Status = GiftCardStatus.Active,
            PurchasedByCustomerId = customer.Id,
            IssuedToCustomerId = customer.Id
        }).ToList();
        _fixture.DbContext.GiftCards.AddRange(historicalCards);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var storeContext = new StoreContext();
        var multiStoreMock = new Mock<IMerchelloMultiStoreService>();
        multiStoreMock.Setup(m => m.GetStoreByIdAsync(storeB.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(storeB);

        // Two handler calls started back-to-back never interleave on SQLite, so place the competing node's mint in the
        // real race window instead: after this handler has read the invoice's existing cards (none) and before it
        // writes slot 0, another node commits slot 0 for the same line item (outside any scope of this flow).
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var competingCardId = Guid.Empty;
        bool? scopeHeldWhenCompetitorCommitted = null;
        var publisherMock = new Mock<IMerchelloNotificationPublisher>();
        publisherMock
            .Setup(p => p.PublishCancelableAsync(It.IsAny<GiftCardCreatingNotification>(), It.IsAny<CancellationToken>()))
            .Returns(async (GiftCardCreatingNotification n, CancellationToken ct) =>
            {
                if (competingCardId == Guid.Empty && n.GiftCard.IssuanceIndex == 0)
                {
                    scopeHeldWhenCompetitorCommitted = TestEfCoreScopeProviderProxy.HasAmbientScope(scopeProvider);
                    var competing = new GiftCard
                    {
                        Id = Guid.NewGuid(),
                        StoreId = storeB.Id,
                        Code = $"GC-RACE-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}",
                        CurrencyCode = "USD",
                        InitialBalance = 50m,
                        CurrentBalance = 50m,
                        Status = GiftCardStatus.Active,
                        PurchasedByCustomerId = customer.Id,
                        SourceInvoiceId = invoice.Id,
                        SourceLineItemId = giftCardLine.Id,
                        IssuanceIndex = 0
                    };
                    await using var competitorDb = _fixture.CreateDbContext();
                    competitorDb.GiftCards.Add(competing);
                    await competitorDb.SaveChangesAsync(ct);
                    competingCardId = competing.Id;
                }

                return false;
            });

        var giftCardService = new GiftCardService(
            scopeProvider,
            _fixture.GetService<GiftCardFactory>(),
            _fixture.GetService<ICurrencyService>(),
            publisherMock.Object,
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            NullLogger<GiftCardService>.Instance,
            storeContext: storeContext);

        var fulfilmentHandler = new GiftCardPurchaseFulfilmentHandler(
            null,
            null,
            null,
            NullLogger<GiftCardPurchaseFulfilmentHandler>.Instance,
            storeContext,
            multiStoreMock.Object,
            new PurchasedGiftCardService(
                scopeProvider,
                _fixture.GetService<IPaymentService>(),
                _fixture.GetService<ICurrencyService>(),
                giftCardService,
                NullLogger<PurchasedGiftCardService>.Instance,
                storeContext,
                multiStoreMock.Object));

        // 1. Mint while a competing node issues slot 0 mid-fulfilment, all under All-Stores scope
        using (storeContext.BeginAllStoresScope())
        {
            await fulfilmentHandler.HandleAsync(new PaymentCapturedNotification(payment, 100m), CancellationToken.None);

            // Duplicate deliveries after issuance, with 205 historical cards for this customer -> still exactly 2 cards
            await fulfilmentHandler.HandleAsync(new PaymentCreatedNotification(payment), CancellationToken.None);
            await fulfilmentHandler.HandleAsync(new PaymentCapturedNotification(payment, 100m), CancellationToken.None);
        }

        competingCardId.ShouldNotBe(Guid.Empty, "The competing mint never ran, so the race branch was not exercised.");
        scopeHeldWhenCompetitorCommitted.ShouldBe(false);

        var issuedCards = await giftCardService.GetGiftCardsBySourceInvoiceAsync(invoice.Id);
        issuedCards.Count.ShouldBe(2);
        issuedCards.ShouldContain(c => c.Id == competingCardId, "The handler must reconcile to the competitor's slot 0 card, not mint a duplicate.");
        issuedCards.ShouldAllBe(c => c.StoreId == storeB.Id);
        issuedCards.Select(c => c.IssuanceIndex).OrderBy(x => x).ShouldBe([0, 1]);

        // 2. Partially spend card #2 ($15 spent out of $50) while card #1 stays unspent ($50)
        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var redeem = await giftCardService.RedeemAsync(new RedeemGiftCardParameters
            {
                Code = issuedCards[1].Code,
                Amount = 15m,
                CurrencyCode = invoice.CurrencyCode,
                InvoiceId = Guid.NewGuid(),
                TransactionReference = "spend-partial-s0702"
            });
            redeem.Success.ShouldBeTrue(redeem.ErrorMessage);
        }

        // 3. Record full refund on the purchasing invoice and invoke GiftCardRefundClawbackHandler under All-Stores scope
        var refundPayment = new Payment
        {
            InvoiceId = invoice.Id,
            ParentPaymentId = payment.Id,
            Amount = -100m,
            CurrencyCode = invoice.CurrencyCode,
            PaymentType = PaymentType.Refund,
            PaymentSuccess = true,
            PaymentProviderAlias = payment.PaymentProviderAlias,
            TransactionId = "ref_s0702_full"
        };
        _fixture.DbContext.Payments.Add(refundPayment);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var clawbackHandler = new GiftCardRefundClawbackHandler(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IPaymentService>(),
            giftCardService,
            NullLogger<GiftCardRefundClawbackHandler>.Instance,
            storeContext,
            multiStoreMock.Object);

        using (storeContext.BeginAllStoresScope())
        {
            await clawbackHandler.HandleAsync(
                new PaymentRefundedNotification(payment, refundPayment),
                CancellationToken.None);
        }

        var afterClawback = await giftCardService.GetGiftCardsBySourceInvoiceAsync(invoice.Id);
        var unspentCard = afterClawback.Single(c => c.Id == issuedCards[0].Id);
        var partiallySpentCard = afterClawback.Single(c => c.Id == issuedCards[1].Id);

        unspentCard.Status.ShouldBe(GiftCardStatus.Cancelled);
        unspentCard.CurrentBalance.ShouldBe(0m);

        partiallySpentCard.Status.ShouldBe(GiftCardStatus.Suspended);
        partiallySpentCard.CurrentBalance.ShouldBe(35m);

        // Merchant review note recorded on invoice for the partially spent card
        var updatedInvoice = await _fixture.DbContext.Invoices.AsNoTracking().FirstAsync(i => i.Id == invoice.Id);
        updatedInvoice.Notes.ShouldContain(n => n.Description != null && n.Description.Contains("already spent", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task S07_02_GiftCardClawbackHandler_SuspendsCardsOnPaymentDispute_AndCancelsOnInvoiceCancel()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 50m);
        var payment = dataBuilder.CreatePayment(invoice, amount: 50m);
        payment.PaymentSuccess = true;
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var giftCardService = _fixture.GetService<IGiftCardService>();
        var created = await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 50m,
            CurrencyCode = "USD",
            ActivateImmediately = true,
            SourceInvoiceId = invoice.Id,
            SourceLineItemId = Guid.NewGuid(),
            IssuanceIndex = 0
        });
        created.Success.ShouldBeTrue();
        var cardId = created.ResultObject!.Id;

        var clawbackHandler = new GiftCardRefundClawbackHandler(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IPaymentService>(),
            giftCardService,
            NullLogger<GiftCardRefundClawbackHandler>.Instance);

        // Dispute suspends card
        await clawbackHandler.HandleAsync(
            new PaymentDisputeOpenedNotification(payment, "dp_001", "fraudulent", 50m),
            CancellationToken.None);
        (await giftCardService.GetGiftCardAsync(cardId))!.Status.ShouldBe(GiftCardStatus.Suspended);

        // The store still has the money, so the card stays as it is
        await clawbackHandler.HandleAsync(
            new InvoiceCancelledNotification(invoice, "Cancelled by admin", 0),
            CancellationToken.None);
        (await giftCardService.GetGiftCardAsync(cardId))!.Status.ShouldBe(GiftCardStatus.Suspended);

        // Invoice cancellation cancels the unspent card when no money is kept for it
        await _fixture.DbContext.Payments.Where(p => p.Id == payment.Id).ExecuteUpdateAsync(p => p.SetProperty(x => x.PaymentSuccess, false));
        await clawbackHandler.HandleAsync(
            new InvoiceCancelledNotification(invoice, "Cancelled by admin", 0),
            CancellationToken.None);
        (await giftCardService.GetGiftCardAsync(cardId))!.Status.ShouldBe(GiftCardStatus.Cancelled);
    }

    [Fact]
    public async Task S04_03_CheckoutGiftCardHelper_UncappedCardBelowHalfInvoiceTotal_IsIdempotentOn3DsRetry()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var giftCardService = _fixture.GetService<IGiftCardService>();
        var paymentService = _fixture.GetService<IPaymentService>();

        var createdCard = await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 30m,
            CurrencyCode = invoice.CurrencyCode,
            ActivateImmediately = true
        });
        createdCard.Success.ShouldBeTrue();
        var card = createdCard.ResultObject!;

        var session = new CheckoutSession
        {
            BasketId = Guid.NewGuid(),
            AppliedGiftCards =
            [
                new AppliedGiftCardSessionItem
                {
                    GiftCardId = card.Id,
                    Code = card.Code,
                    MaskedCode = giftCardService.MaskCode(card.Code),
                    CurrencyCode = invoice.CurrencyCode,
                    AvailableBalance = 30m,
                    AppliedAmount = 30m,
                    MaxApplyAmount = null
                }
            ]
        };

        // Attempt 1 (pre-3DS): redeems $30 from card, leaving $70 balance due on invoice
        var tracker1 = new List<CheckoutGiftCardHelper.RedeemedGiftCardEntry>();
        var attempt1 = await CheckoutGiftCardHelper.RedeemSessionGiftCardsForInvoiceAsync(
            giftCardService,
            paymentService,
            invoice,
            session,
            tracker1,
            authenticatedCustomerId: null,
            CancellationToken.None);

        attempt1.Success.ShouldBeTrue();
        attempt1.RemainingBalanceDue.ShouldBe(70m);
        tracker1.Count.ShouldBe(1);

        // Attempt 2 (post-3DS retry): card is now Depleted ($0), must succeed idempotently with $70 remaining
        var tracker2 = new List<CheckoutGiftCardHelper.RedeemedGiftCardEntry>();
        var attempt2 = await CheckoutGiftCardHelper.RedeemSessionGiftCardsForInvoiceAsync(
            giftCardService,
            paymentService,
            invoice,
            session,
            tracker2,
            authenticatedCustomerId: null,
            CancellationToken.None);

        attempt2.Success.ShouldBeTrue();
        attempt2.ErrorMessage.ShouldBeNull();
        attempt2.RemainingBalanceDue.ShouldBe(70m);
        tracker2.ShouldBeEmpty();

        var payments = (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id)).ToList();
        payments.Count.ShouldBe(1);
        payments[0].Amount.ShouldBe(30m);

        var reloadedCard = await giftCardService.GetGiftCardAsync(card.Id);
        reloadedCard!.CurrentBalance.ShouldBe(0m);
        reloadedCard.Status.ShouldBe(GiftCardStatus.Depleted);
    }

    [Fact]
    public async Task S07_03_CompensateRedeemedGiftCards_DoesNotCreditCard_WhenVoidPaymentFails()
    {
        var invoiceId = Guid.NewGuid();
        var paymentId = Guid.NewGuid();
        var giftCardId = Guid.NewGuid();

        var failedVoid = new CrudResult<Payment>();
        failedVoid.AddErrorMessage("Simulated transient DB failure voiding payment.");

        var paymentServiceMock = new Mock<IPaymentService>();
        paymentServiceMock
            .Setup(p => p.VoidAuthorizationAsync(It.IsAny<VoidPaymentParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(failedVoid);

        var giftCardServiceMock = new Mock<IGiftCardService>();

        var entries = new List<CheckoutGiftCardHelper.RedeemedGiftCardEntry>
        {
            new(giftCardId, 30m, paymentId, "gc-chk-test-ref")
        };

        await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
            giftCardServiceMock.Object,
            paymentServiceMock.Object,
            NullLogger.Instance,
            invoiceId,
            entries,
            CancellationToken.None);

        paymentServiceMock.Verify(
            p => p.VoidAuthorizationAsync(It.Is<VoidPaymentParameters>(v => v.PaymentId == paymentId), It.IsAny<CancellationToken>()),
            Times.Once);
        giftCardServiceMock.Verify(
            g => g.RefundToGiftCardAsync(It.IsAny<RefundToGiftCardParameters>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task S07_03_UnpaidInvoiceExpiration_VoidsPaymentRowBeforeRefundingGiftCard()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse();
        var shippingOption = dataBuilder.CreateShippingOption(warehouse: warehouse);
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        invoice.BasketId = Guid.NewGuid();
        invoice.DateCreated = DateTime.UtcNow.AddHours(-12);
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption);

        var giftCardId1 = Guid.NewGuid();
        var giftCardId2 = Guid.NewGuid();
        var gcPay1 = new Payment
        {
            InvoiceId = invoice.Id,
            Amount = 30m,
            CurrencyCode = "USD",
            PaymentType = PaymentType.Payment,
            PaymentSuccess = true,
            CaptureStatus = PaymentCaptureStatus.Captured,
            PaymentProviderAlias = Constants.PaymentProviders.Aliases.GiftCard,
            TransactionId = $"gc:{giftCardId1:N}:{Guid.NewGuid():N}",
            IdempotencyKey = "gc-exp-ref-1"
        };
        var gcPay2 = new Payment
        {
            InvoiceId = invoice.Id,
            Amount = 20m,
            CurrencyCode = "USD",
            PaymentType = PaymentType.Payment,
            PaymentSuccess = true,
            CaptureStatus = PaymentCaptureStatus.Captured,
            PaymentProviderAlias = Constants.PaymentProviders.Aliases.GiftCard,
            TransactionId = $"gc:{giftCardId2:N}:{Guid.NewGuid():N}",
            IdempotencyKey = "gc-exp-ref-2"
        };
        _fixture.DbContext.Payments.AddRange(gcPay1, gcPay2);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var refundCallsSawVoidedState = new List<bool>();

        var giftCardServiceMock = new Mock<IGiftCardService>();
        giftCardServiceMock
            .Setup(g => g.RefundToGiftCardAsync(It.IsAny<RefundToGiftCardParameters>(), It.IsAny<CancellationToken>()))
            .Returns(async (RefundToGiftCardParameters p, CancellationToken ct) =>
            {
                // A scope opened here would nest into a still-open write scope and see its uncommitted changes, so prove
                // the credit runs outside any scope, then read COMMITTED state through a separate connection: both the
                // invoice cancellation and the payment-row void must already be durable before the card is credited.
                var isVoidedInDb = false;
                if (!TestEfCoreScopeProviderProxy.HasAmbientScope(scopeProvider))
                {
                    await using var committedDb = _fixture.CreateDbContext();
                    var inv = await committedDb.Invoices.AsNoTracking().Include(i => i.Payments).FirstAsync(i => i.Id == invoice.Id, ct);
                    var pay = inv.Payments!.Single(x => x.Id == p.PaymentId);
                    isVoidedInDb = inv.IsCancelled && pay.CaptureStatus == PaymentCaptureStatus.Voided && !pay.PaymentSuccess;
                }

                refundCallsSawVoidedState.Add(isVoidedInDb);

                var res = new CrudResult<GiftCard>();
                if (p.GiftCardId == giftCardId2)
                {
                    // Even if card #2 is cancelled and fails refund, card #1 was refunded and both rows are voided
                    res.AddErrorMessage("Cannot refund to a cancelled gift card.");
                    return res;
                }

                res.ResultObject = new GiftCard { Id = p.GiftCardId };
                return res;
            });

        var expirationService = new UnpaidInvoiceExpirationService(
            scopeProvider,
            _fixture.GetService<IInventoryService>(),
            _fixture.GetService<IOrderStatusHandler>(),
            NullLogger<UnpaidInvoiceExpirationService>.Instance,
            storeContext: null,
            giftCardService: giftCardServiceMock.Object);

        var expired = await expirationService.ExpireUnpaidCheckoutInvoicesAsync(TimeSpan.FromHours(1));
        expired.ShouldBe(1);
        refundCallsSawVoidedState.Count.ShouldBe(2);
        refundCallsSawVoidedState.ShouldAllBe(v => v);

        var dbPayments = await _fixture.DbContext.Payments.AsNoTracking().Where(p => p.InvoiceId == invoice.Id).ToListAsync();
        dbPayments.ShouldAllBe(p => p.CaptureStatus == PaymentCaptureStatus.Voided && !p.PaymentSuccess);
    }

    [Fact]
    public async Task S07_14_ReloadIdempotency_ToctouCancelGuard_AdjustExpiredReject_AndPerCardExpiration()
    {
        var giftCardService = _fixture.GetService<IGiftCardService>();

        // 1. Reload idempotency via TransactionReference
        var reloadable = await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 25m,
            CurrencyCode = "USD",
            IsReloadable = true,
            ActivateImmediately = true
        });
        reloadable.Success.ShouldBeTrue();
        var cardId = reloadable.ResultObject!.Id;

        var r1 = await giftCardService.ReloadAsync(new ReloadGiftCardParameters
        {
            GiftCardId = cardId,
            Amount = 15m,
            TransactionReference = "reload-idem-001"
        });
        var r2 = await giftCardService.ReloadAsync(new ReloadGiftCardParameters
        {
            GiftCardId = cardId,
            Amount = 15m,
            TransactionReference = "reload-idem-001"
        });

        r1.Success.ShouldBeTrue();
        r2.Success.ShouldBeTrue();
        (await giftCardService.GetGiftCardAsync(cardId))!.CurrentBalance.ShouldBe(40m);

        // 2. TOCTOU: card cancelled after pre-check (inside GiftCardReloadingNotification) cannot be reloaded or resurrected
        var publisherMock = new Mock<IMerchelloNotificationPublisher>();
        publisherMock
            .Setup(p => p.PublishCancelableAsync(It.IsAny<GiftCardReloadingNotification>(), It.IsAny<CancellationToken>()))
            .Returns(async (GiftCardReloadingNotification _, CancellationToken ct) =>
            {
                await giftCardService.CancelGiftCardAsync(cardId, "Cancelled mid-reload", "Admin", ct);
                return false;
            });

        var toctouService = new GiftCardService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<GiftCardFactory>(),
            _fixture.GetService<ICurrencyService>(),
            publisherMock.Object,
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            NullLogger<GiftCardService>.Instance);

        var reloadAfterCancel = await toctouService.ReloadAsync(new ReloadGiftCardParameters
        {
            GiftCardId = cardId,
            Amount = 50m,
            TransactionReference = "reload-after-cancel-002"
        });
        reloadAfterCancel.Success.ShouldBeFalse();
        var cancelledCard = await giftCardService.GetGiftCardAsync(cardId);
        cancelledCard!.Status.ShouldBe(GiftCardStatus.Cancelled);
        cancelledCard.CurrentBalance.ShouldBe(0m);

        // 3. ProcessExpirationsAsync expires multiple cards cleanly and AdjustBalanceAsync rejects Expired cards
        var expCard1 = await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 20m,
            CurrencyCode = "USD",
            ActivateImmediately = true,
            ExpirationDate = DateTime.UtcNow.AddDays(-1)
        });
        var expCard2 = await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 30m,
            CurrencyCode = "USD",
            ActivateImmediately = true,
            ExpirationDate = DateTime.UtcNow.AddDays(-2)
        });

        var expiredCount = await giftCardService.ProcessExpirationsAsync(expiringWarningDays: 0);
        expiredCount.ShouldBe(2);

        var adjustExpired = await giftCardService.AdjustBalanceAsync(new AdjustGiftCardBalanceParameters
        {
            GiftCardId = expCard1.ResultObject!.Id,
            DeltaAmount = 10m,
            Reason = "Should reject expired card"
        });
        adjustExpired.Success.ShouldBeFalse();
        adjustExpired.Messages.ShouldContain(m => m.Message != null && m.Message.Contains("expired", StringComparison.OrdinalIgnoreCase));
        (await giftCardService.GetGiftCardAsync(expCard1.ResultObject.Id))!.CurrentBalance.ShouldBe(0m);
        (await giftCardService.GetGiftCardAsync(expCard2.ResultObject!.Id))!.Status.ShouldBe(GiftCardStatus.Expired);
    }
}
