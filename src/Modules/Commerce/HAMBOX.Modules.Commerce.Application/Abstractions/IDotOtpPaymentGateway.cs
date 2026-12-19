using HAMBOX.SharedKernel.Results;

namespace HAMBOX.Modules.Commerce.Application.Abstractions;

/// <summary>
/// Client for DOT's OTP API (vendor PDF "OTP API"): <c>/otp/send/</c> sends the customer an SMS PIN and
/// returns an <c>otpId</c>; <c>/otp/check/</c> checks the PIN and charges. There is no webhook and no
/// transaction-status lookup, so the check response is the only proof of payment.
/// <para>
/// A failure <see cref="Result"/> means a transport-level problem (timeout, network, unparseable body):
/// for <see cref="CheckPinAsync"/> that means the charge outcome is UNKNOWN. Any parseable DOT answer —
/// including 400/500 bodies carrying resultCode 1008/1009 — is a success <see cref="Result"/> whose
/// <c>ResultCode</c> says what happened.
/// </para>
/// </summary>
public interface IDotOtpPaymentGateway
{
    Task<Result<DotOtpSendResult>> SendPinAsync(DotOtpSendRequest request, CancellationToken cancellationToken = default);

    Task<Result<DotOtpCheckResult>> CheckPinAsync(string otpId, string pin, CancellationToken cancellationToken = default);
}

/// <param name="OtpMessage">SMS text; must contain <c>##</c>, which DOT replaces with the PIN.</param>
public sealed record DotOtpSendRequest(
    string PartnerTxId,
    int OpId,
    string ServiceId,
    string Msisdn,
    decimal Amount,
    string OtpMessage);

/// <summary>Send codes: 0 ok, 1003 too many attempts, 1004 insufficient balance (Orange Money), 1005 operator error, 1007 invalid price point, 1008 invalid request, 1009 internal, 1010 blacklisted, 1011 invalid MSISDN.</summary>
public sealed record DotOtpSendResult(string ResultCode, string ResultDesc, string? OtpId)
{
    public bool IsSuccess => ResultCode == "0" && !string.IsNullOrWhiteSpace(OtpId);
}

/// <summary>Check codes: 0 charged, 1001 wrong PIN, 1002 timed out, 1003 too many attempts, 1004 insufficient balance, 1005 operator error, 1008 invalid request, 1009 internal.</summary>
public sealed record DotOtpCheckResult(string ResultCode, string ResultDesc, string? DotTransId)
{
    public bool IsCharged => ResultCode == "0";
}
