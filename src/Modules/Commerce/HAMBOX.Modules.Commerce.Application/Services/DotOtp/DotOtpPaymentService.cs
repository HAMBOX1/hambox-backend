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
/// <item>a check call that fails at the transport level leaves the attempt in <c>Verifying</c> for admin
/// review — the customer may or may not have been charged, so it is never auto-failed or auto-completed.</item>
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
    private static readonly HashSet<string> RetryableCheckCodes = ["1001", "1002"];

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

        var order = await commerceDbContext.Orders.Include(o => o.Items).FirstAsync(o => o.Id == attempt.OrderId, cancellationToken);
        var check = await gateway.CheckPinAsync(attempt.ProviderReferenceCode!, pin.Trim(), cancellationToken);

        if (check.IsFailure)
        {
            logger.LogError(
                "DOT OTP check outcome UNKNOWN for payment attempt {PaymentAttemptId} (order {OrderId}): {Error}. Left in Verifying for admin review.",
                attempt.Id, order.Id, check.Error.Description);
            DotOtpAudit.Record(commerceDbContext, order.Id, "CheckPinUnknown", "Verifying", attempt, check.Error.Description);
            await commerceDbContext.SaveChangesAsync(cancellationToken);
            return Result.Success(DotOtpStatus.ToDto(attempt, config));
        }

        var outcome = check.Value;
        if (outcome.IsCharged)
        {
            await FinalizeSuccessAsync(attempt, order, outcome, cancellationToken);
            return Result.Success(DotOtpStatus.ToDto(attempt, config));
        }

        if (RetryableCheckCodes.Contains(outcome.ResultCode))
        {
            attempt.ReleaseForRetry();
            DotOtpAudit.Record(commerceDbContext, order.Id, "CheckPinRejected", "Pending", attempt, $"{outcome.ResultCode} {outcome.ResultDesc}");
            await commerceDbContext.SaveChangesAsync(cancellationToken);
            return Result.Failure<DotOtpPaymentStatusDto>(DotOtpResultCodes.ToCheckError(outcome.ResultCode));
        }

        attempt.MarkFailed(outcome.ResultCode, outcome.ResultDesc);
        order.MarkFailed();
        if (stockHold is not null)
        {
            await stockHold.ReleaseAsync(order.Id, "Payment failed", cancellationToken);
        }

        DotOtpAudit.Record(commerceDbContext, order.Id, "CheckPinFailed", "Failed", attempt, outcome.ResultDesc);
        await commerceDbContext.SaveChangesAsync(cancellationToken);
        return Result.Failure<DotOtpPaymentStatusDto>(DotOtpResultCodes.ToCheckError(outcome.ResultCode));
    }

    /// <param name="phoneNumber">
    /// The full number is not stored (only its masked form), so the page supplies it again; it must
    /// match the attempt's masked number, so a resend can never redirect the PIN to another phone.
    /// </param>
    public async Task<Result<DotOtpPaymentStatusDto>> ResendPinAsync(Guid attemptId, string userId, string phoneNumber, CancellationToken cancellationToken)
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
            commerceDbContext, gateway, attempt, order, wallet, config, msisdn, language: null, now, stockHold, logger, cancellationToken);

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

    private async Task FinalizeSuccessAsync(PaymentAttempt attempt, Order order, DotOtpCheckResult outcome, CancellationToken cancellationToken)
    {
        await transactionService.ExecuteAsync(async ct =>
        {
            var providerTransactionId = outcome.DotTransId ?? attempt.PartnerTxId;

            // DOT's check response carries no amount: the server-priced expected amount is what was charged.
            attempt.MarkSucceeded(providerTransactionId, attempt.ExpectedAmount, attempt.ExpectedCurrency);
            order.RecordPayment(DotOtpLimits.Provider, providerTransactionId);
            DotOtpAudit.Record(commerceDbContext, order.Id, "CheckPinSucceeded", "Paid", attempt, outcome.ResultDesc);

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

            // Delivery runs in the fulfillment job below, never inline in the payment path.
            order.MarkProcessing();

            await commerceDbContext.SaveChangesAsync(ct);
            await catalogDbContext.SaveChangesAsync(ct);
        }, cancellationToken);

        if (order.Status != OrderStatus.Completed)
        {
            await jobQueue.EnqueueAsync(
                OperationalJobTypes.ExecuteOrderFulfillment,
                JsonSerializer.Serialize(new { orderId = order.Id }),
                OperationalJobPriority.High,
                relatedEntityType: "Order",
                relatedEntityId: order.Id.ToString(),
                cancellationToken: cancellationToken);
        }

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
}
