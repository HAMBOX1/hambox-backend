namespace HAMBOX.Modules.Commerce.Application.Contracts;

/// <summary>
/// Customer-safe status of a DOT OTP wallet payment. <see cref="Status"/> is one of AwaitingPin,
/// Verifying (charge outcome unknown — never pay again), Succeeded, Failed, Expired. Never carries the
/// full MSISDN, the otpId or any raw DOT field beyond the failure code.
/// </summary>
public sealed record DotOtpPaymentStatusDto(
    Guid PaymentAttemptId,
    Guid OrderId,
    string Status,
    string WalletKey,
    string MaskedMsisdn,
    decimal ChargeAmount,
    string Currency,
    DateTimeOffset? OtpExpiresOnUtc,
    int SendsRemaining,
    string? FailureCode,
    Guid? CompletedOrderId);

/// <summary>One enabled DOT OTP wallet as offered at checkout.</summary>
public sealed record DotOtpWalletOptionDto(
    string Key,
    string NameEn,
    string NameAr,
    string Country,
    string Currency,
    decimal CurrencyPerUsd,
    decimal? MinAmount,
    string MsisdnPrefix);
