using HAMBOX.Modules.Commerce.Application.Abstractions;
using HAMBOX.Modules.Commerce.Domain.Enums;
using HAMBOX.UnitTests.Commerce.DotOtp.TestDoubles;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.UnitTests.Commerce.DotOtp;

public sealed class DotOtpPaymentServiceTests
{
    private const string User = "user-1";

    private static async Task<(DotOtpTestHarness H, Guid AttemptId)> StartAsync(string wallet = "zaincash-jo")
    {
        var h = DotOtpTestHarness.Create(User);
        await h.SeedCartWithProductAsync(price: 10m);
        var started = await h.InitiateHandler.Handle(DotOtpTestHarness.Command(wallet: wallet), CancellationToken.None);
        Assert.True(started.IsSuccess, started.IsFailure ? started.Error.Description : null);
        return (h, started.Value.PaymentAttemptId);
    }

    [Fact]
    public async Task Confirm_Charged_SucceedsOrderClearsCartQueuesFulfillment()
    {
        var (h, id) = await StartAsync();
        h.Gateway.CheckResult = new DotOtpCheckResult("0", "successfully charged", "dot-trans-9");

        var result = await h.PaymentService.ConfirmPinAsync(id, User, "12345", CancellationToken.None);

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Description : null);
        Assert.Equal("Succeeded", result.Value.Status);
        Assert.NotNull(result.Value.CompletedOrderId);
        Assert.Equal(("otp-1", "12345"), Assert.Single(h.Gateway.CheckCalls));

        var attempt = await h.CommerceDb.PaymentAttempts.SingleAsync();
        Assert.Equal(PaymentAttemptStatus.Succeeded, attempt.Status);
        Assert.Equal("dot-trans-9", attempt.ProviderTransactionId);
        Assert.Equal(7.090m, attempt.VerifiedAmount);
        Assert.Equal("JOD", attempt.VerifiedCurrency);

        var order = await h.CommerceDb.Orders.SingleAsync();
        Assert.Equal(PaymentStatus.Paid, order.PaymentStatus);
        Assert.Empty((await h.CommerceDb.ShoppingCarts.Include(c => c.Items).SingleAsync()).Items);
        Assert.NotEmpty(h.Communication.SentRequests);
    }

    [Fact]
    public async Task Confirm_CustomerDisconnectsDuringCheck_ChargeIsStillRecorded()
    {
        var (h, id) = await StartAsync();
        using var request = new CancellationTokenSource();
        h.Gateway.DuringCheck = request.Cancel;

        await h.PaymentService.ConfirmPinAsync(id, User, "12345", request.Token);

        Assert.Equal(PaymentAttemptStatus.Succeeded, (await h.CommerceDb.PaymentAttempts.SingleAsync()).Status);
        Assert.Equal(PaymentStatus.Paid, (await h.CommerceDb.Orders.SingleAsync()).PaymentStatus);
    }

    [Fact]
    public async Task Confirm_WrongPin_KeepsPendingAndReturnsInvalidPin()
    {
        var (h, id) = await StartAsync();
        h.Gateway.CheckResult = new DotOtpCheckResult("1001", "Invalid PIN", null);

        var result = await h.PaymentService.ConfirmPinAsync(id, User, "11111", CancellationToken.None);

        Assert.Equal("DotOtp.InvalidPin", result.Error.Code);
        Assert.Equal(PaymentAttemptStatus.Pending, (await h.CommerceDb.PaymentAttempts.SingleAsync()).Status);
        Assert.Equal(OrderStatus.Pending, (await h.CommerceDb.Orders.SingleAsync()).Status);
    }

    [Fact]
    public async Task Confirm_Timeout1002_KeepsPendingAndReturnsOtpExpired()
    {
        var (h, id) = await StartAsync();
        h.Gateway.CheckResult = new DotOtpCheckResult("1002", "OTP session timed out", null);

        var result = await h.PaymentService.ConfirmPinAsync(id, User, "12345", CancellationToken.None);

        Assert.Equal("DotOtp.OtpExpired", result.Error.Code);
        Assert.Equal(PaymentAttemptStatus.Pending, (await h.CommerceDb.PaymentAttempts.SingleAsync()).Status);
    }

    [Fact]
    public async Task Confirm_InsufficientBalance1004_FailsOrder()
    {
        var (h, id) = await StartAsync();
        h.Gateway.CheckResult = new DotOtpCheckResult("1004", "Insufficient balance", null);

        var result = await h.PaymentService.ConfirmPinAsync(id, User, "12345", CancellationToken.None);

        Assert.Equal("DotOtp.InsufficientBalance", result.Error.Code);
        var attempt = await h.CommerceDb.PaymentAttempts.SingleAsync();
        Assert.Equal(PaymentAttemptStatus.Failed, attempt.Status);
        Assert.Equal("1004", attempt.LastReasonCode);
        Assert.Equal(OrderStatus.Failed, (await h.CommerceDb.Orders.SingleAsync()).Status);
    }

    [Fact]
    public async Task Confirm_TransportFailure_LeavesVerifyingAndDoesNotFail()
    {
        var (h, id) = await StartAsync();
        h.Gateway.FailCheck = true;

        var result = await h.PaymentService.ConfirmPinAsync(id, User, "12345", CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("Verifying", result.Value.Status);
        Assert.Equal(PaymentAttemptStatus.Verifying, (await h.CommerceDb.PaymentAttempts.SingleAsync()).Status);
        var order = await h.CommerceDb.Orders.SingleAsync();
        Assert.Equal(OrderStatus.Pending, order.Status);
        Assert.NotEqual(PaymentStatus.Paid, order.PaymentStatus);
        Assert.Contains(h.CommerceDb.OrderPaymentCallbacks, c => c.EventType == "CheckPinUnknown");
    }

    [Fact]
    public async Task Confirm_Twice_CallsDotOnce()
    {
        var (h, id) = await StartAsync();

        await h.PaymentService.ConfirmPinAsync(id, User, "12345", CancellationToken.None);
        var second = await h.PaymentService.ConfirmPinAsync(id, User, "12345", CancellationToken.None);

        Assert.Single(h.Gateway.CheckCalls);
        Assert.Equal("Succeeded", second.Value.Status);
    }

    [Fact]
    public async Task Confirm_OtherUsersAttempt_ReturnsNotFound()
    {
        var (h, id) = await StartAsync();

        var result = await h.PaymentService.ConfirmPinAsync(id, "someone-else", "12345", CancellationToken.None);

        Assert.Equal("DotOtp.PaymentAttemptNotFound", result.Error.Code);
        Assert.Empty(h.Gateway.CheckCalls);
        Assert.Equal("DotOtp.PaymentAttemptNotFound", (await h.PaymentService.GetStatusAsync(id, "someone-else", CancellationToken.None)).Error.Code);
        Assert.Equal("DotOtp.PaymentAttemptNotFound", (await h.PaymentService.ResendPinAsync(id, "someone-else", "0791234567", CancellationToken.None)).Error.Code);
    }

    [Fact]
    public async Task Confirm_ExpiredOtp_DoesNotCallDot()
    {
        var (h, id) = await StartAsync();
        h.Clock.Advance(TimeSpan.FromSeconds(61));

        var result = await h.PaymentService.ConfirmPinAsync(id, User, "12345", CancellationToken.None);

        Assert.Equal("DotOtp.OtpExpired", result.Error.Code);
        Assert.Empty(h.Gateway.CheckCalls);
    }

    [Fact]
    public async Task Resend_AfterExpiry_SendsNewOtpAndIncrementsCount()
    {
        var (h, id) = await StartAsync();
        var firstPartnerTx = (await h.CommerceDb.PaymentAttempts.SingleAsync()).PartnerTxId;
        h.Clock.Advance(TimeSpan.FromSeconds(61));

        var result = await h.PaymentService.ResendPinAsync(id, User, "0791234567", CancellationToken.None);

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Description : null);
        Assert.Equal(1, result.Value.SendsRemaining);
        Assert.Equal(h.Clock.GetUtcNow().AddSeconds(60), result.Value.OtpExpiresOnUtc);
        Assert.Equal(2, h.Gateway.SendCalls.Count);
        Assert.Equal("962791234567", h.Gateway.SendCalls[1].Msisdn);
        Assert.Equal(7.090m, h.Gateway.SendCalls[1].Amount);
        Assert.NotEqual(firstPartnerTx, h.Gateway.SendCalls[1].PartnerTxId);

        await h.PaymentService.ConfirmPinAsync(id, User, "12345", CancellationToken.None);
        Assert.Equal("otp-2", h.Gateway.CheckCalls[0].OtpId);
    }

    [Fact]
    public async Task Resend_DifferentNumberThanOriginal_IsRejected()
    {
        var (h, id) = await StartAsync();
        h.Clock.Advance(TimeSpan.FromSeconds(61));

        var result = await h.PaymentService.ResendPinAsync(id, User, "0781112222", CancellationToken.None);

        Assert.Equal("DotOtp.InvalidMsisdn", result.Error.Code);
        Assert.Single(h.Gateway.SendCalls);
    }

    [Fact]
    public async Task Resend_BeforeExpiry_ReturnsResendTooSoon()
    {
        var (h, id) = await StartAsync();

        var result = await h.PaymentService.ResendPinAsync(id, User, "0791234567", CancellationToken.None);

        Assert.Equal("DotOtp.ResendTooSoon", result.Error.Code);
        Assert.Single(h.Gateway.SendCalls);
    }

    [Fact]
    public async Task Resend_FourthSend_ReturnsTooManyAttempts()
    {
        var (h, id) = await StartAsync();
        for (var i = 0; i < 2; i++)
        {
            h.Clock.Advance(TimeSpan.FromSeconds(61));
            Assert.True((await h.PaymentService.ResendPinAsync(id, User, "0791234567", CancellationToken.None)).IsSuccess);
        }

        h.Clock.Advance(TimeSpan.FromSeconds(61));
        var result = await h.PaymentService.ResendPinAsync(id, User, "0791234567", CancellationToken.None);

        Assert.Equal("DotOtp.TooManyAttempts", result.Error.Code);
        Assert.Equal(3, h.Gateway.SendCalls.Count);
    }

    [Fact]
    public async Task GetStatus_MapsVerifyingAndSucceeded()
    {
        var (h, id) = await StartAsync();
        Assert.Equal("AwaitingPin", (await h.PaymentService.GetStatusAsync(id, User, CancellationToken.None)).Value.Status);

        h.Gateway.FailCheck = true;
        await h.PaymentService.ConfirmPinAsync(id, User, "12345", CancellationToken.None);
        Assert.Equal("Verifying", (await h.PaymentService.GetStatusAsync(id, User, CancellationToken.None)).Value.Status);

        var (h2, id2) = await StartAsync();
        await h2.PaymentService.ConfirmPinAsync(id2, User, "12345", CancellationToken.None);
        var succeeded = (await h2.PaymentService.GetStatusAsync(id2, User, CancellationToken.None)).Value;
        Assert.Equal("Succeeded", succeeded.Status);
        Assert.Equal("zaincash-jo", succeeded.WalletKey);
    }
}
