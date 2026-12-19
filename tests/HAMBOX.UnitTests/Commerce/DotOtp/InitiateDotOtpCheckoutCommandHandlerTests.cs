using HAMBOX.Modules.Commerce.Application.Abstractions;
using HAMBOX.Modules.Commerce.Application.Options;
using HAMBOX.Modules.Commerce.Domain.Enums;
using HAMBOX.UnitTests.Commerce.DotOtp.TestDoubles;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.UnitTests.Commerce.DotOtp;

public sealed class InitiateDotOtpCheckoutCommandHandlerTests
{
    [Fact]
    public async Task Handle_SendOk_CreatesPendingAttemptWithOtpIdAndExpiry()
    {
        var h = DotOtpTestHarness.Create();
        var (_, variant) = await h.SeedCartWithProductAsync(price: 10m);

        var result = await h.InitiateHandler.Handle(DotOtpTestHarness.Command(), CancellationToken.None);

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Description : null);
        var dto = result.Value;
        Assert.Equal("AwaitingPin", dto.Status);
        Assert.Equal("zaincash-jo", dto.WalletKey);
        Assert.Equal(7.090m, dto.ChargeAmount);
        Assert.Equal("JOD", dto.Currency);
        Assert.Equal(2, dto.SendsRemaining);
        Assert.Equal(h.Clock.GetUtcNow().AddSeconds(60), dto.OtpExpiresOnUtc);
        Assert.EndsWith("4567", dto.MaskedMsisdn);
        Assert.DoesNotContain("79123", dto.MaskedMsisdn);

        var attempt = await h.CommerceDb.PaymentAttempts.SingleAsync();
        Assert.Equal("DotOtp", attempt.Provider);
        Assert.Equal(PaymentAttemptStatus.Pending, attempt.Status);
        Assert.Equal("215", attempt.OperatorId);
        Assert.Equal("svc-default", attempt.ServiceId);
        Assert.Equal("otp-1", attempt.ProviderReferenceCode);
        Assert.Equal(7.090m, attempt.ExpectedAmount);
        Assert.Equal("JOD", attempt.ExpectedCurrency);
        Assert.Equal(1, attempt.OtpSendCount);

        var order = await h.CommerceDb.Orders.SingleAsync();
        Assert.Equal(OrderStatus.Pending, order.Status);
        Assert.Equal("dot-otp", order.PaymentMethod);
        Assert.Equal(5, h.InventoryEngine.AvailableStockByVariant[variant.Id]); // nothing committed before payment

        var send = Assert.Single(h.Gateway.SendCalls);
        Assert.Equal(215, send.OpId);
        Assert.Equal("svc-default", send.ServiceId);
        Assert.Equal(7.090m, send.Amount);
        Assert.Equal(attempt.PartnerTxId, send.PartnerTxId);
        Assert.Equal(40, send.PartnerTxId.Length);
    }

    [Fact]
    public async Task Handle_SendsNormalizedMsisdnAndArabicMessage()
    {
        var h = DotOtpTestHarness.Create();
        await h.SeedCartWithProductAsync();

        await h.InitiateHandler.Handle(DotOtpTestHarness.Command(phone: "+962 79 123 4567", language: "ar-JO"), CancellationToken.None);

        var send = Assert.Single(h.Gateway.SendCalls);
        Assert.Equal("962791234567", send.Msisdn);
        Assert.Equal("رمز الدفع الخاص بك في HAMBOX هو ##", send.OtpMessage);
    }

    [Fact]
    public async Task Handle_WalletServiceIdOverridesDefault()
    {
        var h = DotOtpTestHarness.Create();
        h.UseConfig(DotOtpConfigDefaults.JordanSeedJson.Replace(
            "\"opId\": 215, \"country\": \"JO\", \"currency\": \"JOD\", \"currencyPerUsd\": 0.709, \"minAmount\": null, \"otpValiditySeconds\": 60, \"msisdnPrefix\": \"962\", \"serviceId\": null",
            "\"opId\": 215, \"country\": \"JO\", \"currency\": \"JOD\", \"currencyPerUsd\": 0.709, \"minAmount\": null, \"otpValiditySeconds\": 60, \"msisdnPrefix\": \"962\", \"serviceId\": \"zain-svc\""));
        await h.SeedCartWithProductAsync();

        await h.InitiateHandler.Handle(DotOtpTestHarness.Command(), CancellationToken.None);

        Assert.Equal("zain-svc", Assert.Single(h.Gateway.SendCalls).ServiceId);
    }

    [Fact]
    public async Task Handle_OrangeMoneyInsufficientBalanceOnSend_FailsOrderAndReturnsInsufficientBalance()
    {
        var h = DotOtpTestHarness.Create();
        h.Gateway.SendResult = new DotOtpSendResult("1004", "Insufficient balance", "otp-1789996483613-c96f1ed1");
        await h.SeedCartWithProductAsync(price: 10m);

        var result = await h.InitiateHandler.Handle(DotOtpTestHarness.Command(wallet: "orangemoney-jo"), CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.Equal("DotOtp.InsufficientBalance", result.Error.Code);
        var attempt = await h.CommerceDb.PaymentAttempts.SingleAsync();
        Assert.Equal(PaymentAttemptStatus.Failed, attempt.Status);
        Assert.Equal("1004", attempt.LastReasonCode);
        Assert.Equal(OrderStatus.Failed, (await h.CommerceDb.Orders.SingleAsync()).Status);
    }

    [Fact]
    public async Task Handle_OrangeMoneyBelowMinimum_RejectsWithoutCallingDot()
    {
        var h = DotOtpTestHarness.Create();
        await h.SeedCartWithProductAsync(price: 1m); // 0.709 JOD < 1 JOD

        var result = await h.InitiateHandler.Handle(DotOtpTestHarness.Command(wallet: "orangemoney-jo"), CancellationToken.None);

        Assert.Equal("DotOtp.BelowMinimumAmount", result.Error.Code);
        Assert.Contains("1", result.Error.Description);
        Assert.Contains("JOD", result.Error.Description);
        Assert.Empty(h.Gateway.SendCalls);
        Assert.Empty(h.CommerceDb.Orders);
    }

    [Fact]
    public async Task Handle_WalletCountryMismatch_Rejects()
    {
        var h = DotOtpTestHarness.Create();
        await h.SeedCartWithProductAsync();

        var result = await h.InitiateHandler.Handle(DotOtpTestHarness.Command(country: "EG"), CancellationToken.None);

        Assert.Equal("DotOtp.WalletNotAvailableInCountry", result.Error.Code);
        Assert.Empty(h.Gateway.SendCalls);
        Assert.Empty(h.CommerceDb.Orders);
    }

    [Fact]
    public async Task Handle_DisabledWallet_Rejects()
    {
        var h = DotOtpTestHarness.Create();
        h.UseConfig("""
            { "otpMessage": "Code ##", "wallets": [ { "key": "zaincash-jo", "nameEn": "Zain Cash", "opId": 215, "country": "JO",
              "currency": "JOD", "currencyPerUsd": 0.709, "otpValiditySeconds": 60, "msisdnPrefix": "962", "enabled": false } ] }
            """);
        await h.SeedCartWithProductAsync();

        var result = await h.InitiateHandler.Handle(DotOtpTestHarness.Command(wallet: "zaincash-jo"), CancellationToken.None);

        Assert.Equal("DotOtp.WalletUnavailable", result.Error.Code);
        Assert.Empty(h.CommerceDb.Orders);
    }

    [Fact]
    public async Task Handle_InvalidConfigJson_ReturnsMisconfigured()
    {
        var h = DotOtpTestHarness.Create();
        h.UseConfig("{ not json");
        await h.SeedCartWithProductAsync();

        var result = await h.InitiateHandler.Handle(DotOtpTestHarness.Command(), CancellationToken.None);

        Assert.Equal("DotOtp.GatewayMisconfigured", result.Error.Code);
        Assert.Empty(h.CommerceDb.Orders);
    }

    [Fact]
    public async Task Handle_MissingCredentials_ReturnsMisconfigured()
    {
        var h = DotOtpTestHarness.Create();
        h.GatewaySettings.DotOtp = new DotOtpSettings { AdditionalConfigJson = DotOtpConfigDefaults.JordanSeedJson };
        await h.SeedCartWithProductAsync();

        var result = await h.InitiateHandler.Handle(DotOtpTestHarness.Command(), CancellationToken.None);

        Assert.Equal("DotOtp.GatewayMisconfigured", result.Error.Code);
    }

    [Fact]
    public async Task Handle_EgyptianNumber_ReturnsInvalidMsisdnWithoutOrder()
    {
        var h = DotOtpTestHarness.Create();
        await h.SeedCartWithProductAsync();

        var result = await h.InitiateHandler.Handle(DotOtpTestHarness.Command(phone: "+201001234567"), CancellationToken.None);

        Assert.Equal("DotOtp.InvalidMsisdn", result.Error.Code);
        Assert.Empty(h.Gateway.SendCalls);
        Assert.Empty(h.CommerceDb.Orders);
    }

    [Fact]
    public async Task Handle_SendTransportFailure_FailsAttempt()
    {
        var h = DotOtpTestHarness.Create();
        h.Gateway.FailSend = true;
        await h.SeedCartWithProductAsync();

        var result = await h.InitiateHandler.Handle(DotOtpTestHarness.Command(), CancellationToken.None);

        Assert.Equal("DotOtp.ProviderUnavailable", result.Error.Code);
        var attempt = await h.CommerceDb.PaymentAttempts.SingleAsync();
        Assert.Equal(PaymentAttemptStatus.Failed, attempt.Status);
        Assert.Equal("TRANSPORT", attempt.LastReasonCode);
    }

    [Fact]
    public async Task Handle_Unauthenticated_Rejected()
    {
        var h = DotOtpTestHarness.Create(userId: null);

        var result = await h.InitiateHandler.Handle(DotOtpTestHarness.Command(), CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.Empty(h.Gateway.SendCalls);
    }
}
