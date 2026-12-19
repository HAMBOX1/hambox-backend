using HAMBOX.Modules.Commerce.Application.Abstractions;
using HAMBOX.Modules.Commerce.Application.Services.DotOtp;
using HAMBOX.Modules.Commerce.Domain.Enums;
using HAMBOX.Modules.Commerce.Domain.Orders;
using HAMBOX.UnitTests.Commerce.DotOtp.TestDoubles;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.UnitTests.Commerce.DotOtp;

/// <summary>Once the wallet may have been charged, the money must always be traceable and the order always resolvable.</summary>
public sealed class DotOtpMoneySafetyTests
{
    private const string User = "user-1";
    private const string Phone = "0791234567";

    private static async Task<(DotOtpTestHarness H, Guid AttemptId, Guid OrderId)> StartAsync()
    {
        var h = DotOtpTestHarness.Create(User);
        await h.SeedCartWithProductAsync(price: 10m);
        var started = await h.InitiateHandler.Handle(DotOtpTestHarness.Command(), CancellationToken.None);
        Assert.True(started.IsSuccess, started.IsFailure ? started.Error.Description : null);
        return (h, started.Value.PaymentAttemptId, started.Value.OrderId);
    }

    /// <summary>Reads what was really saved, not what is still tracked in memory.</summary>
    private static async Task<(PaymentAttempt Attempt, Order Order)> SavedAsync(DotOtpTestHarness h)
    {
        h.CommerceDb.ChangeTracker.Clear();
        return (await h.CommerceDb.PaymentAttempts.SingleAsync(), await h.CommerceDb.Orders.SingleAsync());
    }

    private static async Task BreakSideEffectsAsync(DotOtpTestHarness h)
    {
        var attempt = await h.CommerceDb.PaymentAttempts.SingleAsync();
        h.CommerceDb.Entry(attempt).Property(a => a.PendingPromotionsJson).CurrentValue = "{not json";
        await h.CommerceDb.SaveChangesAsync();
    }

    private static async Task<(DotOtpTestHarness H, Guid AttemptId, Guid OrderId)> StuckAsync()
    {
        var started = await StartAsync();
        started.H.Gateway.FailCheck = true;
        await started.H.PaymentService.ConfirmPinAsync(started.AttemptId, User, "12345", CancellationToken.None);
        started.H.Clock.Advance(TimeSpan.FromMinutes(5));
        started.H.CommerceDb.ChangeTracker.Clear();
        return started;
    }

    [Fact]
    public async Task Charged_ButSideEffectFails_PaymentIsKeptAndOrderHeldForReview()
    {
        var (h, id, _) = await StartAsync();
        await BreakSideEffectsAsync(h);

        var result = await h.PaymentService.ConfirmPinAsync(id, User, "12345", CancellationToken.None);

        Assert.Equal("Succeeded", result.Value.Status);
        var (attempt, order) = await SavedAsync(h);
        Assert.Equal(PaymentAttemptStatus.Succeeded, attempt.Status);
        Assert.Equal("dot-trans-1", attempt.ProviderTransactionId);
        Assert.Equal(PaymentStatus.Paid, order.PaymentStatus);
        Assert.Equal(OrderHoldKind.ManualReview, order.HoldKind);
        Assert.Contains(h.CommerceDb.OperationalAlerts, a => a.RelatedEntityId == order.Id.ToString());
        Assert.Empty((await h.CommerceDb.ShoppingCarts.Include(c => c.Items).SingleAsync()).Items);
    }

    [Fact]
    public async Task Charged_WhileAdminCancelsOrder_PaymentIsKeptAndRefundIsOwed()
    {
        var (h, id, orderId) = await StartAsync();
        h.Gateway.DuringCheck = () =>
        {
            h.CommerceDb.Orders.Single(o => o.Id == orderId).Cancel();
            h.CommerceDb.SaveChanges();
        };

        await h.PaymentService.ConfirmPinAsync(id, User, "12345", CancellationToken.None);

        var (attempt, order) = await SavedAsync(h);
        Assert.Equal(PaymentAttemptStatus.Succeeded, attempt.Status);
        Assert.Equal(OrderStatus.Cancelled, order.Status);
        Assert.Equal(PaymentStatus.Paid, order.PaymentStatus);
        Assert.Equal(RefundSettlementStatus.AwaitingGatewayRefund, order.RefundSettlement);
        Assert.Contains(h.CommerceDb.OperationalAlerts, a => a.RelatedEntityId == order.Id.ToString());
    }

    [Fact]
    public async Task Confirm_OrderAlreadyCancelled_NeverCharges()
    {
        var (h, id, _) = await StartAsync();
        (await h.CommerceDb.Orders.SingleAsync()).Cancel();
        await h.CommerceDb.SaveChangesAsync();

        var result = await h.PaymentService.ConfirmPinAsync(id, User, "12345", CancellationToken.None);

        Assert.Equal("Expired", result.Value.Status);
        Assert.Empty(h.Gateway.CheckCalls);
        Assert.Equal(OrderStatus.Cancelled, (await SavedAsync(h)).Order.Status);
    }

    [Fact]
    public async Task ConfirmAndResend_AfterReservationWindow_NeverReachDot()
    {
        var (h, id, _) = await StartAsync();
        h.Clock.Advance(TimeSpan.FromHours(2));

        var resend = await h.PaymentService.ResendPinAsync(id, User, Phone, CancellationToken.None);
        var confirm = await h.PaymentService.ConfirmPinAsync(id, User, "12345", CancellationToken.None);

        Assert.Equal("Expired", resend.Value.Status);
        Assert.Equal("Expired", confirm.Value.Status);
        Assert.Single(h.Gateway.SendCalls);
        Assert.Empty(h.Gateway.CheckCalls);
    }

    [Theory]
    [InlineData("1000")]
    [InlineData("1009")]
    [InlineData("9999")]
    public async Task Confirm_AmbiguousCode_StaysVerifyingInsteadOfInvitingASecondPayment(string code)
    {
        var (h, id, _) = await StartAsync();
        h.Gateway.CheckResult = new DotOtpCheckResult(code, "?", null);

        var result = await h.PaymentService.ConfirmPinAsync(id, User, "12345", CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("Verifying", result.Value.Status);
        Assert.Equal(OrderStatus.Pending, (await SavedAsync(h)).Order.Status);
    }

    [Fact]
    public async Task Confirm_FifthWrongPin_ClosesThePayment()
    {
        var (h, id, _) = await StartAsync();
        h.Gateway.CheckResult = new DotOtpCheckResult("1001", "Invalid PIN", null);
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal("DotOtp.InvalidPin", (await h.PaymentService.ConfirmPinAsync(id, User, "11111", CancellationToken.None)).Error.Code);
        }

        var fifth = await h.PaymentService.ConfirmPinAsync(id, User, "11111", CancellationToken.None);

        Assert.Equal("DotOtp.TooManyAttempts", fifth.Error.Code);
        var (attempt, order) = await SavedAsync(h);
        Assert.Equal(PaymentAttemptStatus.Failed, attempt.Status);
        Assert.Equal(OrderStatus.Failed, order.Status);
    }

    [Fact]
    public async Task Initiate_GatewayDisabled_SendsNothingAndCreatesNoOrder()
    {
        var h = DotOtpTestHarness.Create(User);
        await h.SeedCartWithProductAsync();
        h.GatewaySettings.DisabledGateways.Add(DotOtpLimits.GatewayKey);

        var result = await h.InitiateHandler.Handle(DotOtpTestHarness.Command(), CancellationToken.None);

        Assert.Equal("DotOtp.WalletUnavailable", result.Error.Code);
        Assert.Empty(h.Gateway.SendCalls);
        Assert.Empty(h.CommerceDb.Orders);
    }

    [Fact]
    public async Task Initiate_TooManyPaymentsInAnHour_IsRejectedUntilTheHourPasses()
    {
        var h = DotOtpTestHarness.Create(User);
        await h.SeedCartWithProductAsync();
        for (var i = 0; i < DotOtpLimits.MaxPaymentsPerHour; i++)
        {
            Assert.True((await h.InitiateHandler.Handle(DotOtpTestHarness.Command(), CancellationToken.None)).IsSuccess);
        }

        foreach (var order in h.CommerceDb.Orders)
        {
            h.CommerceDb.Entry(order).Property(o => o.CreatedOnUtc).CurrentValue = h.Clock.GetUtcNow();
        }

        await h.CommerceDb.SaveChangesAsync();

        var blocked = await h.InitiateHandler.Handle(DotOtpTestHarness.Command(), CancellationToken.None);
        Assert.Equal("DotOtp.TooManyAttempts", blocked.Error.Code);
        Assert.Equal(DotOtpLimits.MaxPaymentsPerHour, h.Gateway.SendCalls.Count);

        h.Clock.Advance(TimeSpan.FromMinutes(61));
        Assert.True((await h.InitiateHandler.Handle(DotOtpTestHarness.Command(), CancellationToken.None)).IsSuccess);
    }

    [Fact]
    public async Task Cancel_PendingPayment_ClosesOrderSoTheCustomerCanStartAgain()
    {
        var (h, id, _) = await StartAsync();

        var result = await h.PaymentService.CancelAsync(id, User, CancellationToken.None);

        Assert.Equal("Expired", result.Value.Status);
        var (attempt, order) = await SavedAsync(h);
        Assert.Equal(PaymentAttemptStatus.Expired, attempt.Status);
        Assert.Equal(OrderStatus.Failed, order.Status);
    }

    [Fact]
    public async Task Cancel_VerifyingOrForeignPayment_ChangesNothing()
    {
        var (h, id, _) = await StuckAsync();

        Assert.Equal("Verifying", (await h.PaymentService.CancelAsync(id, User, CancellationToken.None)).Value.Status);
        Assert.Equal("DotOtp.PaymentAttemptNotFound", (await h.PaymentService.CancelAsync(id, "someone-else", CancellationToken.None)).Error.Code);
        Assert.Equal(OrderStatus.Pending, (await SavedAsync(h)).Order.Status);
    }

    [Fact]
    public async Task Review_ConfirmedPaid_CompletesThePaymentLikeANormalOne()
    {
        var (h, _, orderId) = await StuckAsync();

        var result = await h.PaymentService.ResolveReviewAsync(orderId, charged: true, "DOT-REF-7", "admin-1", "Admin", CancellationToken.None);

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Description : null);
        var (attempt, order) = await SavedAsync(h);
        Assert.Equal(PaymentAttemptStatus.Succeeded, attempt.Status);
        Assert.Equal("DOT-REF-7", attempt.ProviderTransactionId);
        Assert.Equal(PaymentStatus.Paid, order.PaymentStatus);
        Assert.Equal(OrderStatus.Processing, order.Status);
        Assert.Contains(h.CommerceDb.OrderAuditEntries, e => e.OrderId == orderId && e.ActorUserId == "admin-1");
        Assert.Empty((await h.CommerceDb.ShoppingCarts.Include(c => c.Items).SingleAsync()).Items);
    }

    [Fact]
    public async Task Review_NotCharged_FailsTheOrder()
    {
        var (h, _, orderId) = await StuckAsync();

        Assert.True((await h.PaymentService.ResolveReviewAsync(orderId, charged: false, null, "admin-1", "Admin", CancellationToken.None)).IsSuccess);

        var (attempt, order) = await SavedAsync(h);
        Assert.Equal(PaymentAttemptStatus.Failed, attempt.Status);
        Assert.Equal(OrderStatus.Failed, order.Status);
        Assert.NotEqual(PaymentStatus.Paid, order.PaymentStatus);
    }

    [Fact]
    public async Task Review_RefusesWithoutReferenceOrWhileDotIsStillAnsweringOrWhenNothingIsStuck()
    {
        var (h, _, orderId) = await StuckAsync();
        Assert.Equal("DotOtp.ReviewReferenceRequired",
            (await h.PaymentService.ResolveReviewAsync(orderId, true, " ", "admin-1", "Admin", CancellationToken.None)).Error.Code);

        var (fresh, freshId, freshOrder) = await StartAsync();
        Assert.Equal("DotOtp.NothingToReview",
            (await fresh.PaymentService.ResolveReviewAsync(freshOrder, true, "R", "admin-1", "Admin", CancellationToken.None)).Error.Code);
        fresh.Gateway.FailCheck = true;
        await fresh.PaymentService.ConfirmPinAsync(freshId, User, "12345", CancellationToken.None);
        Assert.Equal("DotOtp.StillProcessing",
            (await fresh.PaymentService.ResolveReviewAsync(freshOrder, false, null, "admin-1", "Admin", CancellationToken.None)).Error.Code);
    }

    [Fact]
    public async Task Resend_UsesTheCustomersLanguage()
    {
        var (h, id, _) = await StartAsync();
        h.Clock.Advance(TimeSpan.FromSeconds(61));

        await h.PaymentService.ResendPinAsync(id, User, Phone, CancellationToken.None, language: "ar");

        Assert.Contains("رمز الدفع", h.Gateway.SendCalls[1].OtpMessage);
    }

    [Theory]
    [InlineData("+962 079 123 4567")]
    [InlineData("00962 079 123 4567")]
    public void Msisdn_ExtraZeroAfterCountryCode_IsDropped(string input)
    {
        Assert.True(DotOtpMsisdn.TryNormalize(input, "962", out var msisdn));
        Assert.Equal("962791234567", msisdn);
    }

    [Fact]
    public void Config_NullWalletEntry_IsRejectedInsteadOfBreakingCheckout()
    {
        var result = HAMBOX.Modules.Commerce.Application.Options.DotOtpConfigParser.Parse("""{"otpMessage":"code ##","wallets":[null]}""");

        Assert.True(result.IsFailure);
    }
}
