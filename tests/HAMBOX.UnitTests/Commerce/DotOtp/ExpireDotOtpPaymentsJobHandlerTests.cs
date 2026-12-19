using HAMBOX.Modules.Commerce.Domain.Enums;
using HAMBOX.Modules.Commerce.Infrastructure.BackgroundJobs.Handlers;
using HAMBOX.UnitTests.Commerce.DotOtp.TestDoubles;
using HAMBOX.UnitTests.Commerce.TestDoubles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace HAMBOX.UnitTests.Commerce.DotOtp;

public sealed class ExpireDotOtpPaymentsJobHandlerTests
{
    private static ExpireDotOtpPaymentsJobHandler Handler(DotOtpTestHarness h) =>
        new(new FakeBackgroundJobSerializer(), h.CommerceDb, NullLogger<ExpireDotOtpPaymentsJobHandler>.Instance, h.Clock);

    [Fact]
    public async Task ExpireJob_ExpiresPendingPastReservation()
    {
        var h = DotOtpTestHarness.Create();
        await h.SeedCartWithProductAsync();
        await h.InitiateHandler.Handle(DotOtpTestHarness.Command(), CancellationToken.None);
        h.Clock.Advance(TimeSpan.FromHours(2));

        await Handler(h).HandleAsync(null, new FakeBackgroundJobContext(), CancellationToken.None);

        Assert.Equal(PaymentAttemptStatus.Expired, (await h.CommerceDb.PaymentAttempts.SingleAsync()).Status);
        Assert.Equal(OrderStatus.Failed, (await h.CommerceDb.Orders.SingleAsync()).Status);
    }

    [Fact]
    public async Task ExpireJob_LeavesFreshPendingAlone()
    {
        var h = DotOtpTestHarness.Create();
        await h.SeedCartWithProductAsync();
        await h.InitiateHandler.Handle(DotOtpTestHarness.Command(), CancellationToken.None);

        await Handler(h).HandleAsync(null, new FakeBackgroundJobContext(), CancellationToken.None);

        Assert.Equal(PaymentAttemptStatus.Pending, (await h.CommerceDb.PaymentAttempts.SingleAsync()).Status);
    }

    [Fact]
    public async Task ExpireJob_LeavesVerifyingAlone()
    {
        var h = DotOtpTestHarness.Create();
        await h.SeedCartWithProductAsync();
        var started = await h.InitiateHandler.Handle(DotOtpTestHarness.Command(), CancellationToken.None);
        h.Gateway.FailCheck = true;
        await h.PaymentService.ConfirmPinAsync(started.Value.PaymentAttemptId, "user-1", "12345", CancellationToken.None);
        h.Clock.Advance(TimeSpan.FromHours(2));

        await Handler(h).HandleAsync(null, new FakeBackgroundJobContext(), CancellationToken.None);

        Assert.Equal(PaymentAttemptStatus.Verifying, (await h.CommerceDb.PaymentAttempts.SingleAsync()).Status);
        Assert.Equal(OrderStatus.Pending, (await h.CommerceDb.Orders.SingleAsync()).Status);
    }

    [Fact]
    public async Task ExpireJob_StuckVerifying_AlertsAdminsOnce()
    {
        var h = DotOtpTestHarness.Create();
        await h.SeedCartWithProductAsync();
        var started = await h.InitiateHandler.Handle(DotOtpTestHarness.Command(), CancellationToken.None);
        h.Gateway.FailCheck = true;
        await h.PaymentService.ConfirmPinAsync(started.Value.PaymentAttemptId, "user-1", "12345", CancellationToken.None);

        await Handler(h).HandleAsync(null, new FakeBackgroundJobContext(), CancellationToken.None);
        Assert.Empty(h.CommerceDb.OperationalAlerts); // DOT may still be answering

        h.Clock.Advance(TimeSpan.FromMinutes(5));
        await Handler(h).HandleAsync(null, new FakeBackgroundJobContext(), CancellationToken.None);
        (await h.CommerceDb.OperationalAlerts.SingleAsync()).Acknowledge("admin-1");
        await h.CommerceDb.SaveChangesAsync();
        await Handler(h).HandleAsync(null, new FakeBackgroundJobContext(), CancellationToken.None);

        Assert.Equal(started.Value.OrderId.ToString(), (await h.CommerceDb.OperationalAlerts.SingleAsync()).RelatedEntityId);
    }
}
