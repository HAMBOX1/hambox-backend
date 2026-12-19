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
/// deliberately left alone for admin review. Runs every 5 minutes.
/// </summary>
internal sealed class ExpireDotOtpPaymentsJobHandler(
    IBackgroundJobSerializer serializer,
    ICommerceDbContext commerceDbContext,
    ILogger<ExpireDotOtpPaymentsJobHandler> logger,
    TimeProvider? timeProvider = null,
    OrderStockHoldService? stockHold = null)
    : BackgroundJobHandlerBase<string?>(serializer)
{
    public override string JobType => OperationalJobTypes.ExpireDotOtpPayments;

    public override async Task HandleAsync(string? payload, IBackgroundJobContext context, CancellationToken cancellationToken)
    {
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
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

            if (stockHold is not null)
            {
                await stockHold.ReleaseAsync(attempt.OrderId, "Payment window expired", cancellationToken);
            }
        }

        await commerceDbContext.SaveChangesAsync(cancellationToken);
        logger.LogInformation("DOT OTP expiry sweep expired {Count} abandoned payment attempt(s).", stale.Count);
    }
}
