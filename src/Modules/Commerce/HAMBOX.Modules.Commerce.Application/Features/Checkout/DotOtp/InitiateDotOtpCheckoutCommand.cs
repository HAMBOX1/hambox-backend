using FluentValidation;
using HAMBOX.Application.Idempotency;
using HAMBOX.Modules.Commerce.Application.Contracts;
using HAMBOX.SharedKernel.Results;
using MediatR;

namespace HAMBOX.Modules.Commerce.Application.Features.Checkout.DotOtp;

/// <summary>
/// Starts a DOT OTP wallet checkout: prices the cart like every other checkout, creates a Pending order +
/// attempt, and asks DOT to SMS a PIN. Payment is only ever confirmed later by
/// <c>DotOtpPaymentService.ConfirmPinAsync</c> on a check resultCode "0".
/// </summary>
/// <param name="Wallet">A wallet key from the <c>dototp</c> gateway's wallet table, e.g. "zaincash-jo".</param>
public sealed record InitiateDotOtpCheckoutCommand(
    string Email,
    string Country,
    string PhoneNumber,
    string? CustomerName,
    string Wallet,
    string IpAddress,
    string UserAgent,
    string Language)
    : IRequest<Result<DotOtpPaymentStatusDto>>, IIdempotentRequest<DotOtpPaymentStatusDto>;

public sealed class InitiateDotOtpCheckoutCommandValidator : AbstractValidator<InitiateDotOtpCheckoutCommand>
{
    public InitiateDotOtpCheckoutCommandValidator()
    {
        RuleFor(x => x.Email).NotEmpty().EmailAddress().MaximumLength(256);
        RuleFor(x => x.Country).NotEmpty().Length(2);
        RuleFor(x => x.Wallet).NotEmpty().MaximumLength(64);
        RuleFor(x => x.PhoneNumber).NotEmpty().MaximumLength(32);
        RuleFor(x => x.CustomerName).MaximumLength(256);
    }
}
