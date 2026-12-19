using System.Security.Cryptography;
using System.Text.Json;
using HAMBOX.Modules.Commerce.Application.Abstractions;
using HAMBOX.Modules.Commerce.Application.Contracts;
using HAMBOX.Modules.Commerce.Application.Errors;
using HAMBOX.Modules.Commerce.Application.Options;
using HAMBOX.Modules.Commerce.Domain.Enums;
using HAMBOX.Modules.Commerce.Domain.Orders;
using HAMBOX.SharedKernel.Errors;
using HAMBOX.SharedKernel.Results;
using Microsoft.Extensions.Logging;

namespace HAMBOX.Modules.Commerce.Application.Services.DotOtp;

public static class DotOtpLimits
{
    /// <summary>Maximum PIN sends (initial + resends) per payment attempt.</summary>
    public const int MaxSends = 3;

    /// <summary>Wrong PINs accepted per payment before it is closed (PIN guessing).</summary>
    public const int MaxWrongPins = 5;

    /// <summary>New payments (each one sends an SMS) a customer can start per hour.</summary>
    public const int MaxPaymentsPerHour = 10;

    /// <summary>How long after the PIN expires a still-unanswered check counts as lost rather than in flight.</summary>
    public static readonly TimeSpan ReviewAfter = TimeSpan.FromMinutes(1);

    public const string Provider = "DotOtp";

    public const string GatewayKey = "dototp";

    public const string OrderPaymentMethod = "dot-otp";
}

/// <summary>Maps DOT OTP result codes (vendor PDF + DOT's Jordan notes) to customer-facing errors.</summary>
public static class DotOtpResultCodes
{
    public static Error ToSendError(string code) => code switch
    {
        "1003" => CommerceErrors.DotOtpTooManyAttempts,
        "1004" => CommerceErrors.DotOtpInsufficientBalance,
        "1010" => CommerceErrors.DotOtpBlacklisted,
        "1011" => CommerceErrors.DotOtpInvalidMsisdn,
        _ => CommerceErrors.DotOtpOperatorError,
    };

    public static Error ToCheckError(string code) => code switch
    {
        "1001" => CommerceErrors.DotOtpInvalidPin,
        "1002" => CommerceErrors.DotOtpOtpExpired,
        "1003" => CommerceErrors.DotOtpTooManyAttempts,
        "1004" => CommerceErrors.DotOtpInsufficientBalance,
        _ => CommerceErrors.DotOtpOperatorError,
    };
}

public static class DotOtpStatus
{
    public static DotOtpPaymentStatusDto ToDto(PaymentAttempt attempt, DotOtpConfig? config)
    {
        var status = attempt.Status switch
        {
            PaymentAttemptStatus.Pending => "AwaitingPin",
            PaymentAttemptStatus.Verifying => "Verifying",
            PaymentAttemptStatus.Succeeded => "Succeeded",
            PaymentAttemptStatus.Failed => "Failed",
            _ => "Expired",
        };

        return new DotOtpPaymentStatusDto(
            attempt.Id,
            attempt.OrderId,
            status,
            config?.FindByOpId(attempt.OperatorId)?.Key ?? attempt.OperatorId,
            attempt.MaskedMsisdn ?? "****",
            attempt.ExpectedAmount,
            attempt.ExpectedCurrency,
            attempt.OtpExpiresOnUtc,
            Math.Max(0, DotOtpLimits.MaxSends - attempt.OtpSendCount),
            attempt.Status == PaymentAttemptStatus.Failed ? attempt.LastReasonCode : null,
            attempt.Status == PaymentAttemptStatus.Succeeded ? attempt.OrderId : null);
    }
}

/// <summary>
/// Sends a PIN for a Pending DOT OTP attempt and applies the outcome to the attempt/order — shared by
/// initiation and resend so both treat DOT's answers identically. Nothing is charged at send time, so
/// any non-success (including a transport failure) safely fails the attempt and order.
/// </summary>
public static class DotOtpPinSender
{
    public static async Task<Result> SendAsync(
        ICommerceDbContext db,
        IDotOtpPaymentGateway gateway,
        PaymentAttempt attempt,
        Order order,
        DotOtpWallet wallet,
        DotOtpConfig config,
        string msisdn,
        string? language,
        DateTimeOffset now,
        OrderStockHoldService? stockHold,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var partnerTxId = RandomNumberGenerator.GetHexString(40, lowercase: true);
        var otpMessage = language?.StartsWith("ar", StringComparison.OrdinalIgnoreCase) == true && config.OtpMessageAr is not null
            ? config.OtpMessageAr
            : config.OtpMessage;

        var sendResult = await gateway.SendPinAsync(
            new DotOtpSendRequest(partnerTxId, wallet.OpId, attempt.ServiceId, msisdn, attempt.ExpectedAmount, otpMessage),
            cancellationToken);

        if (sendResult.IsSuccess && sendResult.Value.IsSuccess)
        {
            attempt.RecordOtpSent(partnerTxId, sendResult.Value.OtpId!, now.AddSeconds(wallet.OtpValiditySeconds));
            DotOtpAudit.Record(db, order.Id, "OtpSent", "Pending", attempt, sendResult.Value.ResultDesc);
            await db.SaveChangesAsync(cancellationToken);
            return Result.Success();
        }

        var (code, description, error) = sendResult.IsFailure
            ? ("TRANSPORT", sendResult.Error.Description, sendResult.Error)
            : (sendResult.Value.ResultCode, sendResult.Value.ResultDesc, DotOtpResultCodes.ToSendError(sendResult.Value.ResultCode));

        logger.LogWarning("DOT OTP send failed for payment attempt {PaymentAttemptId}: {ResultCode}.", attempt.Id, code);
        attempt.BeginVerification();
        attempt.MarkFailed(code, description);
        order.MarkFailed();
        if (stockHold is not null)
        {
            await stockHold.ReleaseAsync(order.Id, "Payment failed", cancellationToken);
        }

        DotOtpAudit.Record(db, order.Id, "OtpSendFailed", "Failed", attempt, description);
        await db.SaveChangesAsync(cancellationToken);
        return Result.Failure(error);
    }
}

public static class DotOtpAudit
{
    public static void Record(ICommerceDbContext db, Guid orderId, string eventType, string status, PaymentAttempt attempt, string? providerMessage)
    {
        var payload = JsonSerializer.Serialize(new
        {
            attempt.PartnerTxId,
            OtpId = attempt.ProviderReferenceCode,
            attempt.ProviderTransactionId,
            attempt.OperatorId,
            attempt.ServiceId,
            attempt.ExpectedAmount,
            attempt.ExpectedCurrency,
            attempt.MaskedMsisdn,
            attempt.OtpSendCount,
            attempt.LastReasonCode,
            ProviderMessage = providerMessage,
        });

        db.OrderPaymentCallbacks.Add(OrderPaymentCallback.Create(
            orderId, DotOtpLimits.Provider, eventType, status, attempt.ProviderTransactionId, payload,
            signatureVerificationResult: "NotApplicable",
            gatewayReference: attempt.ProviderTransactionId ?? attempt.PartnerTxId,
            processingResult: status));
    }
}
