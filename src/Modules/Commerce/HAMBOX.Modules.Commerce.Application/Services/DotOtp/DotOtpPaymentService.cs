using System.Text.Json;
using HAMBOX.Application.Communication;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Commerce.Application.Abstractions;
using HAMBOX.Modules.Commerce.Application.Contracts;
using HAMBOX.Modules.Commerce.Application.Errors;
using HAMBOX.Modules.Commerce.Application.Options;
using HAMBOX.Modules.Commerce.Application.Promotions.Models;
using HAMBOX.Modules.Commerce.Application.Referrals;
using HAMBOX.Modules.Commerce.Domain.Enums;
using HAMBOX.Modules.Commerce.Domain.Operations;
using HAMBOX.Modules.Commerce.Domain.Orders;
using HAMBOX.SharedKernel.Results;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace HAMBOX.Modules.Commerce.Application.Services.DotOtp;

/// <summary>
/// Confirms a DOT OTP payment (check PIN), resends PINs and reports status — the single place a
/// <c>DotOtp</c> attempt is resolved. DOT's OTP API has no webhook and no status lookup, so:
/// <list type="bullet">
/// <item>payment is confirmed ONLY on check resultCode "0";</item>
/// <item>a check whose outcome is unclear (transport failure, or a code DOT does not document as a refusal)
/// leaves the attempt in <c>Verifying</c> — the customer may or may not have been charged, so it is never
/// auto-failed or auto-completed; an admin settles it via <see cref="ResolveReviewAsync"/>.</item>
/// <item>once DOT says "charged", that fact is saved on its own before any side effect, so nothing that
/// fails afterwards can lose it.</item>
/// </list>
/// The success side effects copy <c>DotFawryPaymentVerificationService</c>'s so the Egyptian gateways stay untouched.
/// </summary>
public sealed class DotOtpPaymentService(
    ICommerceDbContext commerceDbContext,
    ICatalogDbContext catalogDbContext,
    ICommerceTransactionService transactionService,
    IDotOtpPaymentGateway gateway,
    IPaymentGatewayConfigurationProvider gatewaySettings,
    PromotionRedemptionService promotionRedemptionService,
    ReferralLifecycleService referralLifecycle,
    ICommunicationService communicationService,
    IOperationalJobQueue jobQueue,
    ILogger<DotOtpPaymentService> logger,
    TimeProvider? timeProvider = null,
    OrderStockHoldService? stockHold = null)
{
    private const string PinRejectedEvent = "CheckPinRejected";

    private static readonly HashSet<string> RetryableCheckCodes = ["1001", "1002"];

    /// <summary>Documented refusals. 1009 ("internal") is deliberately absent: it does not say whether the wallet was debited.</summary>
    private static readonly HashSet<string> RefusedCheckCodes = ["1003", "1004", "1005", "1008"];

    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public async Task<Result<DotOtpPaymentStatusDto>> GetStatusAsync(Guid attemptId, string userId, CancellationToken cancellationToken)
    {
        var attempt = await FindOwnedAsync(attemptId, userId, tracking: false, cancellationToken);
        return attempt is null
            ? Result.Failure<DotOtpPaymentStatusDto>(CommerceErrors.DotOtpPaymentAttemptNotFound)
            : Result.Success(DotOtpStatus.ToDto(attempt, await LoadConfigAsync(cancellationToken)));
    }

    public async Task<Result<DotOtpPaymentStatusDto>> ConfirmPinAsync(Guid attemptId, string userId, string pin, CancellationToken cancellationToken)
    {
        var attempt = await FindOwnedAsync(attemptId, userId, tracking: true, cancellationToken);
        if (attempt is null)
        {
            return Result.Failure<DotOtpPaymentStatusDto>(CommerceErrors.DotOtpPaymentAttemptNotFound);
        }

        var config = await LoadConfigAsync(cancellationToken);
        if (attempt.Status != PaymentAttemptStatus.Pending)
        {
            return Result.Success(DotOtpStatus.ToDto(attempt, config)); // idempotent: already resolved or being resolved
        }

        if (await CannotBePaidAnymoreAsync(attempt, cancellationToken))
        {
            return await CloseUnpaidAsync(attempt, userId, config, cancellationToken);
        }

        if (attempt.OtpExpiresOnUtc is null || attempt.OtpExpiresOnUtc <= clock.GetUtcNow())
        {
            return Result.Failure<DotOtpPaymentStatusDto>(CommerceErrors.DotOtpOtpExpired);
        }

        // From here on the wallet may be charged: the customer closing the tab must not abort the call or
        // lose its outcome, so the request's cancellation is deliberately ignored (the gateway has its own timeout).
        cancellationToken = CancellationToken.None;

        attempt.BeginVerification();
        try
        {
            await commerceDbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // A concurrent confirm claimed it first: report whatever it left behind.
            var current = await FindOwnedAsync(attemptId, userId, tracking: false, cancellationToken);
            return Result.Success(DotOtpStatus.ToDto(current!, config));
        }

        var check = await gateway.CheckPinAsync(attempt.ProviderReferenceCode!, pin.Trim(), cancellationToken);

        // Loaded after the call: an admin may have changed the order while DOT was answering.
        var order = await commerceDbContext.Orders.Include(o => o.Items).FirstAsync(o => o.Id == attempt.OrderId, cancellationToken);

        if (check.IsSuccess && check.Value.IsCharged)
        {
            var providerTransactionId = check.Value.DotTransId ?? attempt.PartnerTxId;
            if (await CompleteChargeAsync(attempt, order, providerTransactionId, "CheckPinSucceeded", check.Value.ResultDesc, cancellationToken))
            {
                return Result.Success(DotOtpStatus.ToDto(attempt, config));
            }

            var unsaved = await FindOwnedAsync(attemptId, userId, tracking: false, cancellationToken);
            return Result.Success(DotOtpStatus.ToDto(unsaved!, config));
        }

        var code = check.IsSuccess ? check.Value.ResultCode : null;
        if (code is null || !(RetryableCheckCodes.Contains(code) || RefusedCheckCodes.Contains(code)))
        {
            var problem = check.IsSuccess ? $"{code} {check.Value.ResultDesc}" : check.Error.Description;
            logger.LogError(
                "DOT OTP check outcome UNKNOWN for payment attempt {PaymentAttemptId} (order {OrderId}): {Error}. Left in Verifying for admin review.",
                attempt.Id, order.Id, problem);
            DotOtpAudit.Record(commerceDbContext, order.Id, "CheckPinUnknown", "Verifying", attempt, problem);
            await commerceDbContext.SaveChangesAsync(cancellationToken);
            return Result.Success(DotOtpStatus.ToDto(attempt, config));
        }

        if (RetryableCheckCodes.Contains(code))
        {
            var rejectedBefore = await commerceDbContext.OrderPaymentCallbacks
                .CountAsync(c => c.OrderId == order.Id && c.EventType == PinRejectedEvent, cancellationToken);
            if (rejectedBefore + 1 < DotOtpLimits.MaxWrongPins)
            {
                attempt.ReleaseForRetry();
                DotOtpAudit.Record(commerceDbContext, order.Id, PinRejectedEvent, "Pending", attempt, $"{code} {check.Value.ResultDesc}");
                await commerceDbContext.SaveChangesAsync(cancellationToken);
                return Result.Failure<DotOtpPaymentStatusDto>(DotOtpResultCodes.ToCheckError(code));
            }

            code = "1003"; // too many wrong PINs on our side: same outcome as DOT's own limit
        }

        await FailAsync(attempt, order, code, check.Value.ResultDesc, "CheckPinFailed", cancellationToken);
        return Result.Failure<DotOtpPaymentStatusDto>(DotOtpResultCodes.ToCheckError(code));
    }

    /// <summary>The customer goes back to change number or method: closes a still-unpaid payment so its order stops holding stock, Stars and limits.</summary>
    public async Task<Result<DotOtpPaymentStatusDto>> CancelAsync(Guid attemptId, string userId, CancellationToken cancellationToken)
    {
        var attempt = await FindOwnedAsync(attemptId, userId, tracking: true, cancellationToken);
        if (attempt is null)
        {
            return Result.Failure<DotOtpPaymentStatusDto>(CommerceErrors.DotOtpPaymentAttemptNotFound);
        }

        var config = await LoadConfigAsync(cancellationToken);
        return attempt.Status == PaymentAttemptStatus.Pending
            ? await CloseUnpaidAsync(attempt, userId, config, cancellationToken)
            : Result.Success(DotOtpStatus.ToDto(attempt, config));
    }

    /// <summary>
    /// Settles a payment stuck in <c>Verifying</c> after an admin asked DOT what happened. "Charged" needs DOT's
    /// reference and completes the order exactly like a normal confirmation.
    /// </summary>
    public async Task<Result> ResolveReviewAsync(
        Guid orderId, bool charged, string? reference, string actorId, string actorName, CancellationToken cancellationToken)
    {
        var attempt = await commerceDbContext.PaymentAttempts.FirstOrDefaultAsync(
            p => p.OrderId == orderId && p.Provider == DotOtpLimits.Provider && p.Status == PaymentAttemptStatus.Verifying, cancellationToken);
        if (attempt is null)
        {
            return Result.Failure(CommerceErrors.DotOtpNothingToReview);
        }

        if (attempt.OtpExpiresOnUtc + DotOtpLimits.ReviewAfter > clock.GetUtcNow())
        {
            return Result.Failure(CommerceErrors.DotOtpStillProcessing);
        }

        reference = reference?.Trim();
        if (charged && (string.IsNullOrEmpty(reference) || reference.Length > 128))
        {
            return Result.Failure(CommerceErrors.DotOtpReviewReferenceRequired);
        }

        if (charged && await commerceDbContext.PaymentAttempts.AnyAsync(
                p => p.Provider == DotOtpLimits.Provider && p.ProviderTransactionId == reference && p.Id != attempt.Id, cancellationToken))
        {
            return Result.Failure(CommerceErrors.DotOtpReviewReferenceUsed);
        }

        var order = await commerceDbContext.Orders.Include(o => o.Items).FirstAsync(o => o.Id == orderId, cancellationToken);
        commerceDbContext.OrderAuditEntries.Add(OrderAuditEntry.Create(
            orderId,
            charged ? "WalletPaymentConfirmed" : "WalletPaymentNotCharged",
            charged ? $"Wallet payment confirmed with DOT (reference {reference})." : "DOT confirmed the wallet was not charged.",
            actorId,
            actorName));
        order.RecordAdminEdit(actorId, actorName);

        if (!charged)
        {
            await FailAsync(attempt, order, "NOT_CHARGED", "Confirmed not charged by an admin.", "ReviewNotCharged", cancellationToken);
            return Result.Success();
        }

        return await CompleteChargeAsync(attempt, order, reference!, "ReviewCharged", $"Confirmed by {actorName}", CancellationToken.None)
            ? Result.Success()
            : Result.Failure(CommerceErrors.DotOtpStillProcessing);
    }

    /// <param name="phoneNumber">
    /// The full number is not stored (only its masked form), so the page supplies it again; it must
    /// match the attempt's masked number, so a resend can never redirect the PIN to another phone.
    /// </param>
    public async Task<Result<DotOtpPaymentStatusDto>> ResendPinAsync(Guid attemptId, string userId, string phoneNumber, CancellationToken cancellationToken, string? language = null)
    {
        var attempt = await FindOwnedAsync(attemptId, userId, tracking: true, cancellationToken);
        if (attempt is null)
        {
            return Result.Failure<DotOtpPaymentStatusDto>(CommerceErrors.DotOtpPaymentAttemptNotFound);
        }

        var config = await LoadConfigAsync(cancellationToken);
        if (attempt.Status != PaymentAttemptStatus.Pending)
        {
            return Result.Success(DotOtpStatus.ToDto(attempt, config));
        }

        if (await CannotBePaidAnymoreAsync(attempt, cancellationToken))
        {
            return await CloseUnpaidAsync(attempt, userId, config, cancellationToken);
        }

        if (attempt.OtpSendCount >= DotOtpLimits.MaxSends)
        {
            return Result.Failure<DotOtpPaymentStatusDto>(CommerceErrors.DotOtpTooManyAttempts);
        }

        var now = clock.GetUtcNow();
        if (attempt.OtpExpiresOnUtc is { } expires && now < expires)
        {
            return Result.Failure<DotOtpPaymentStatusDto>(CommerceErrors.DotOtpResendTooSoon);
        }

        var wallet = config?.FindByOpId(attempt.OperatorId);
        if (config is null || wallet is null)
        {
            return Result.Failure<DotOtpPaymentStatusDto>(CommerceErrors.DotOtpGatewayMisconfigured);
        }

        if (!DotOtpMsisdn.TryNormalize(phoneNumber, wallet.MsisdnPrefix, out var msisdn)
            || MsisdnMasker.Mask(msisdn) != attempt.MaskedMsisdn)
        {
            return Result.Failure<DotOtpPaymentStatusDto>(CommerceErrors.DotOtpInvalidMsisdn);
        }

        var order = await commerceDbContext.Orders.FirstAsync(o => o.Id == attempt.OrderId, cancellationToken);
        var sent = await DotOtpPinSender.SendAsync(
            commerceDbContext, gateway, attempt, order, wallet, config, msisdn, language, now, stockHold, logger, cancellationToken);

        return sent.IsSuccess
            ? Result.Success(DotOtpStatus.ToDto(attempt, config))
            : Result.Failure<DotOtpPaymentStatusDto>(sent.Error);
    }

    private async Task<PaymentAttempt?> FindOwnedAsync(Guid attemptId, string userId, bool tracking, CancellationToken cancellationToken)
    {
        var query = commerceDbContext.PaymentAttempts.Where(p => p.Id == attemptId && p.Provider == DotOtpLimits.Provider);
        var attempt = tracking ? await query.FirstOrDefaultAsync(cancellationToken) : await query.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        if (attempt is null)
        {
            return null;
        }

        var owned = await commerceDbContext.Orders.AnyAsync(o => o.Id == attempt.OrderId && o.UserId == userId, cancellationToken);
        return owned ? attempt : null;
    }

    private async Task<DotOtpConfig?> LoadConfigAsync(CancellationToken cancellationToken)
    {
        var settings = await gatewaySettings.GetDotOtpSettingsAsync(cancellationToken);
        var parsed = DotOtpConfigParser.Parse(settings.AdditionalConfigJson);
        return parsed.IsSuccess ? parsed.Value : null;
    }

    private async Task<bool> CannotBePaidAnymoreAsync(PaymentAttempt attempt, CancellationToken cancellationToken) =>
        attempt.ExpiresOnUtc <= clock.GetUtcNow()
        || !await commerceDbContext.Orders.AnyAsync(o => o.Id == attempt.OrderId && o.Status == OrderStatus.Pending, cancellationToken);

    /// <summary>Closes a Pending (never charged) attempt and its order. Loses cleanly to a confirm that claimed it first.</summary>
    private async Task<Result<DotOtpPaymentStatusDto>> CloseUnpaidAsync(
        PaymentAttempt attempt, string userId, DotOtpConfig? config, CancellationToken cancellationToken)
    {
        attempt.MarkExpired();
        var order = await commerceDbContext.Orders.FirstAsync(o => o.Id == attempt.OrderId, cancellationToken);
        if (order.Status == OrderStatus.Pending)
        {
            order.MarkFailed();
        }

        try
        {
            await commerceDbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            var current = await FindOwnedAsync(attempt.Id, userId, tracking: false, cancellationToken);
            return Result.Success(DotOtpStatus.ToDto(current!, config));
        }

        if (stockHold is not null)
        {
            await stockHold.ReleaseAsync(attempt.OrderId, "Payment closed unpaid", cancellationToken);
        }

        return Result.Success(DotOtpStatus.ToDto(attempt, config));
    }

    private async Task FailAsync(
        PaymentAttempt attempt, Order order, string code, string? description, string eventType, CancellationToken cancellationToken)
    {
        attempt.MarkFailed(code, description);
        if (order.Status == OrderStatus.Pending)
        {
            order.MarkFailed();
        }

        DotOtpAudit.Record(commerceDbContext, order.Id, eventType, "Failed", attempt, description);
        await commerceDbContext.SaveChangesAsync(cancellationToken);
        if (stockHold is not null)
        {
            await stockHold.ReleaseAsync(order.Id, "Payment failed", cancellationToken);
        }
    }

    /// <summary>
    /// Records a charge and then completes the order. The charge is saved alone first; if anything after it
    /// fails the payment stands and the order is held for an admin instead.
    /// </summary>
    /// <returns><see langword="false"/> only when the charge itself could not be saved (the attempt stays Verifying).</returns>
    private async Task<bool> CompleteChargeAsync(
        PaymentAttempt attempt, Order order, string providerTransactionId, string eventType, string? providerMessage, CancellationToken cancellationToken)
    {
        try
        {
            // DOT's check response carries no amount: the server-priced expected amount is what was charged.
            attempt.MarkSucceeded(providerTransactionId, attempt.ExpectedAmount, attempt.ExpectedCurrency);
            order.RecordPayment(DotOtpLimits.Provider, providerTransactionId);
            DotOtpAudit.Record(commerceDbContext, order.Id, eventType, "Paid", attempt, providerMessage);
            await commerceDbContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogCritical(
                ex, "DOT CHARGED order {OrderId} (attempt {PaymentAttemptId}, DOT transaction {ProviderTransactionId}) but it could not be saved. Settle it from the order page.",
                order.Id, attempt.Id, providerTransactionId);
            ((DbContext)commerceDbContext).ChangeTracker.Clear();
            return false;
        }

        var orderOpen = true;
        try
        {
            await ApplySideEffectsAsync(attempt, order, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogCritical(ex, "Order {OrderId} is paid via DOT OTP but could not be completed; holding it for review.", order.Id);
            orderOpen = await HoldPaidOrderAsync(order.Id, cancellationToken);
        }

        if (orderOpen)
        {
            await NotifyCustomerAsync(order, cancellationToken);
        }

        return true;
    }

    private async Task ApplySideEffectsAsync(PaymentAttempt attempt, Order order, CancellationToken cancellationToken)
    {
        await transactionService.ExecuteAsync(async ct =>
        {
            // Delivery runs in the fulfillment job below, never inline in the payment path.
            order.MarkProcessing();

            var cart = await commerceDbContext.ShoppingCarts.Include(c => c.Items).FirstOrDefaultAsync(c => c.UserId == order.UserId, ct);
            cart?.Clear();

            if (!string.IsNullOrWhiteSpace(attempt.PendingPromotionsJson))
            {
                var appliedPromotions = JsonSerializer.Deserialize<List<HAMBOX.Modules.Commerce.Application.Promotions.Models.AppliedPromotionDto>>(attempt.PendingPromotionsJson) ?? [];
                if (appliedPromotions.Count > 0)
                {
                    await promotionRedemptionService.RedeemAsync(order, appliedPromotions, order.UserId, ct);
                }
            }

            await referralLifecycle.ProcessOrderCompletedAsync(order, ct);

            await commerceDbContext.SaveChangesAsync(ct);
            await catalogDbContext.SaveChangesAsync(ct);
        }, cancellationToken);

        await jobQueue.EnqueueAsync(
            OperationalJobTypes.ExecuteOrderFulfillment,
            JsonSerializer.Serialize(new { orderId = order.Id }),
            OperationalJobPriority.High,
            relatedEntityType: "Order",
            relatedEntityId: order.Id.ToString(),
            cancellationToken: cancellationToken);
    }

    /// <returns>Whether the order is still open (held for review) rather than cancelled with a refund owed.</returns>
    private async Task<bool> HoldPaidOrderAsync(Guid orderId, CancellationToken cancellationToken)
    {
        try
        {
            // Drop the half-applied side effects, or the save below would write them.
            ((DbContext)commerceDbContext).ChangeTracker.Clear();
            var order = await commerceDbContext.Orders.FirstAsync(o => o.Id == orderId, cancellationToken);
            var cart = await commerceDbContext.ShoppingCarts.Include(c => c.Items).FirstOrDefaultAsync(c => c.UserId == order.UserId, cancellationToken);
            cart?.Clear();

            var open = order.Status is OrderStatus.Pending or OrderStatus.Processing;
            string message;
            if (open)
            {
                message = $"Order {order.OrderNumber} was paid by wallet but could not be completed automatically (for example its coupon ran out meanwhile). Review it, then release the hold to deliver.";
                order.PlaceOnHold(OrderHoldKind.ManualReview, message);
            }
            else
            {
                message = $"Order {order.OrderNumber} was already {order.Status.ToString().ToLowerInvariant()} when the wallet was charged. The money must be returned.";
                order.SetAdminStatus(OrderStatus.Cancelled); // flags the refund as owed
            }

            commerceDbContext.OperationalAlerts.Add(OperationalAlert.Create(
                "DOT_OTP_PAID_ORDER_NEEDS_REVIEW", "Paid wallet order needs review", message, OperationalAlertSeverity.Critical, "Order", orderId.ToString()));
            await commerceDbContext.SaveChangesAsync(cancellationToken);
            return open;
        }
        catch (Exception ex)
        {
            logger.LogCritical(ex, "Paid DOT OTP order {OrderId} could not even be held for review; it stays Paid and undelivered.", orderId);
            return true;
        }
    }

    private async Task NotifyCustomerAsync(Order order, CancellationToken cancellationToken)
    {
        try
        {
            await communicationService.SendAsync(new CommunicationRequest(
                UserId: order.UserId,
                TemplateKey: "OrderConfirmation",
                Category: CommunicationCategory.Order,
                Variables: new Dictionary<string, string>
                {
                    ["OrderNumber"] = order.OrderNumber,
                    ["Total"] = order.TotalAmount.ToString("0.00"),
                },
                RelatedEntityType: "Order",
                RelatedEntityId: order.Id.ToString(),
                ActionUrl: $"/account/library?orderId={order.Id}"), cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Order confirmation for paid order {OrderId} could not be sent.", order.Id);
        }
    }
}
