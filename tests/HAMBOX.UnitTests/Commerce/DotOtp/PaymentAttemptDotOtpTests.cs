using HAMBOX.Modules.Commerce.Domain.Enums;
using HAMBOX.Modules.Commerce.Domain.Orders;

namespace HAMBOX.UnitTests.Commerce.DotOtp;

public sealed class PaymentAttemptDotOtpTests
{
    private static PaymentAttempt NewAttempt() => PaymentAttempt.CreatePendingDotOtp(
        Guid.NewGuid(), "ptx-1", "215", "svc", 7.090m, "JOD", "********4567", DateTimeOffset.UtcNow.AddMinutes(30), null);

    [Fact]
    public void CreatePendingDotOtp_SetsProviderDotOtp()
    {
        var attempt = NewAttempt();

        Assert.Equal("DotOtp", attempt.Provider);
        Assert.Equal(PaymentAttemptStatus.Pending, attempt.Status);
        Assert.Equal("215", attempt.OperatorId);
        Assert.Equal(7.090m, attempt.ExpectedAmount);
        Assert.Equal("JOD", attempt.ExpectedCurrency);
        Assert.Equal("********4567", attempt.MaskedMsisdn);
        Assert.Equal(0, attempt.OtpSendCount);
        Assert.Null(attempt.OtpExpiresOnUtc);
    }

    [Fact]
    public void RecordOtpSent_IncrementsCountAndReplacesPartnerTxId()
    {
        var attempt = NewAttempt();
        var firstExpiry = DateTimeOffset.UtcNow.AddSeconds(60);
        var secondExpiry = firstExpiry.AddMinutes(2);

        attempt.RecordOtpSent("ptx-1", "otp-1", firstExpiry);
        attempt.RecordOtpSent("ptx-2", "otp-2", secondExpiry);

        Assert.Equal(2, attempt.OtpSendCount);
        Assert.Equal("ptx-2", attempt.PartnerTxId);
        Assert.Equal("otp-2", attempt.ProviderReferenceCode);
        Assert.Equal(secondExpiry, attempt.OtpExpiresOnUtc);
    }

    [Fact]
    public void RecordOtpSent_WhenNotPending_Throws()
    {
        var attempt = NewAttempt();
        attempt.BeginVerification();

        Assert.Throws<InvalidOperationException>(() => attempt.RecordOtpSent("ptx-2", "otp-2", DateTimeOffset.UtcNow));
    }
}
