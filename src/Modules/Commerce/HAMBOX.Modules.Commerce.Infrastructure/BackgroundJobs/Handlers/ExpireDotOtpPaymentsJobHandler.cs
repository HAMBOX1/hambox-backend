using HAMBOX.Application.BackgroundJobs;
using HAMBOX.Modules.Commerce.Application.Abstractions;
using HAMBOX.Modules.Commerce.Application.Services;
using HAMBOX.Modules.Commerce.Application.Services.DotOtp;
using HAMBOX.Modules.Commerce.Domain.Enums;
using HAMBOX.Modules.Commerce.Domain.Operations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace HAMBOX.Modules.Commerce.Infrastructure.BackgroundJobs.Handlers;

/// <summary>
/// Expires DOT OTP attempts the customer abandoned (Pending past the order reservation window) and
/// releases their stock. DOT's OTP API has no status lookup, so there is nothing to reconcile: an
/// attempt still Pending was never charged. <c>Verifying</c> attempts (check outcome unknown) are
/// never expired: once DOT can no longer be answering, admins are alerted (once per order) to settle them.
/// Runs every 5 minutes.
/// </summary>
internal sealed class ExpireDotOtpPaymentsJobHandler(
    IBackgroundJobSerializer serializer,
    ICommerceDbContext commerceDbContext,
    ILogger<ExpireDotOtpPaymentsJobHandler> logger,
    TimeProvider? timeProvider = null,
    OrderStockHoldService? stockHold = null,
    IOperationalAlertNotifier? notifier = null)
    : BackgroundJobHandlerBase<string?>(serializer)
{
    private const string StuckAlertCode = "DOT_OTP_PAYMENT_UNCONFIRMED";

    public override string JobType => OperationalJobTypes.ExpireDotOtpPayments;

    public override async Task HandleAsync(string? payload, IBackgroundJobContext context, CancellationToken cancellationToken)
    {
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        await ExpireAbandonedAsync(now, cancellationToken);
        await AlertStuckAsync(now, cancellationToken);
    }

    private async Task ExpireAbandonedAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var stale = await commerceDbContext.PaymentAttempts
            .Where(p => p.Provider == DotOtpLimits.Provider && p.Status == PaymentAttemptStatus.Pending && p.ExpiresOnUtc < now)
            .ToListAsync(cancellationToken);
        if (stale.Count == 0)
        {
            return;
        }

        var orderIds = stale.Select(a => a.OrderId).ToList();
        var orders = await commerceDbContext.Orders
            .Where(o => orderIds.Contains(o.Id) && o.Status == OrderStatus.Pending)
            .ToDictionaryAsync(o => o.Id, cancellationToken);

        foreach (var attempt in stale)
        {
            attempt.MarkExpired();
            if (orders.TryGetValue(attempt.OrderId, out var order))
            {
                order.MarkFailed();
            }
        }

        // Saved before releasing stock: if a customer confirms at this very moment the save loses, and the
        // order must not have given its stock away.
        await commerceDbContext.SaveChangesAsync(cancellationToken);
        if (stockHold is not null)
        {
            foreach (var orderId in orderIds)
            {
                await stockHold.ReleaseAsync(orderId, "Payment window expired", cancellationToken);
            }
        }

        logger.LogInformation("DOT OTP expiry sweep expired {Count} abandoned payment attempt(s).", stale.Count);
    }

    private async Task AlertStuckAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var cutoff = now - DotOtpLimits.ReviewAfter;
        var stuck = await (
            from attempt in commerceDbContext.PaymentAttempts
            join order in commerceDbContext.Orders on attempt.OrderId equals order.Id
            where attempt.Provider == DotOtpLimits.Provider && attempt.Status == PaymentAttemptStatus.Verifying && attempt.OtpExpiresOnUtc < cutoff
            select new { order.Id, order.OrderNumber, attempt.ExpectedAmount, attempt.ExpectedCurrency }).ToListAsync(cancellationToken);

        foreach (var payment in stuck)
        {
            var orderId = payment.Id.ToString();
            if (await commerceDbContext.OperationalAlerts.AnyAsync(a => a.Code == StuckAlertCode && a.RelatedEntityId == orderId, cancellationToken))
            {
                continue;
            }

            const string title = "Wallet payment needs checking with DOT";
            var message = $"Order {payment.OrderNumber} ({payment.ExpectedAmount:0.000} {payment.ExpectedCurrency}): DOT never said whether the wallet was charged. Ask DOT, then settle it from the order page.";
            commerceDbContext.OperationalAlerts.Add(OperationalAlert.Create(
                StuckAlertCode, title, message, OperationalAlertSeverity.Critical, "Order", orderId));
            await commerceDbContext.SaveChangesAsync(cancellationToken);
            if (notifier is not null)
            {
                await notifier.NotifyAsync(StuckAlertCode, title, message, nameof(OperationalAlertSeverity.Critical), cancellationToken);
            }
        }
    }
}
