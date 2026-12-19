using HAMBOX.Modules.Commerce.Application.Abstractions;
using HAMBOX.Modules.Commerce.Application.Errors;
using HAMBOX.SharedKernel.Results;

namespace HAMBOX.UnitTests.Commerce.DotOtp.TestDoubles;

internal sealed class FakeDotOtpPaymentGateway : IDotOtpPaymentGateway
{
    private int sendCounter;

    public List<DotOtpSendRequest> SendCalls { get; } = [];

    public List<(string OtpId, string Pin)> CheckCalls { get; } = [];

    /// <summary>When null, each send succeeds with a fresh otpId "otp-1", "otp-2", ...</summary>
    public DotOtpSendResult? SendResult { get; set; }

    public bool FailSend { get; set; }

    public DotOtpCheckResult CheckResult { get; set; } = new("0", "successfully charged", "dot-trans-1");

    public bool FailCheck { get; set; }

    /// <summary>Runs while DOT is processing the check, e.g. to simulate the customer's connection dropping.</summary>
    public Action? DuringCheck { get; set; }

    public Task<Result<DotOtpSendResult>> SendPinAsync(DotOtpSendRequest request, CancellationToken cancellationToken = default)
    {
        SendCalls.Add(request);
        if (FailSend)
        {
            return Task.FromResult(Result.Failure<DotOtpSendResult>(CommerceErrors.DotOtpProviderUnavailable));
        }

        sendCounter++;
        return Task.FromResult(Result.Success(SendResult ?? new DotOtpSendResult("0", "The request has been processed", $"otp-{sendCounter}")));
    }

    public Task<Result<DotOtpCheckResult>> CheckPinAsync(string otpId, string pin, CancellationToken cancellationToken = default)
    {
        CheckCalls.Add((otpId, pin));
        DuringCheck?.Invoke();
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(FailCheck
            ? Result.Failure<DotOtpCheckResult>(CommerceErrors.DotOtpProviderUnavailable)
            : Result.Success(CheckResult));
    }
}
