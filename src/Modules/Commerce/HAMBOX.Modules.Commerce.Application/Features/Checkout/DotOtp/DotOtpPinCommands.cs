using FluentValidation;
using HAMBOX.Application.Abstractions;
using HAMBOX.Modules.Commerce.Application.Contracts;
using HAMBOX.Modules.Commerce.Application.Errors;
using HAMBOX.Modules.Commerce.Application.Services.DotOtp;
using HAMBOX.SharedKernel.Results;
using MediatR;

namespace HAMBOX.Modules.Commerce.Application.Features.Checkout.DotOtp;

public sealed record ConfirmDotOtpPinCommand(Guid PaymentAttemptId, string Pin) : IRequest<Result<DotOtpPaymentStatusDto>>;

public sealed record ResendDotOtpPinCommand(Guid PaymentAttemptId, string PhoneNumber, string? Language = null) : IRequest<Result<DotOtpPaymentStatusDto>>;

public sealed record CancelDotOtpPaymentCommand(Guid PaymentAttemptId) : IRequest<Result<DotOtpPaymentStatusDto>>;

public sealed record GetDotOtpPaymentStatusQuery(Guid PaymentAttemptId) : IRequest<Result<DotOtpPaymentStatusDto>>;

public sealed class ConfirmDotOtpPinCommandValidator : AbstractValidator<ConfirmDotOtpPinCommand>
{
    public ConfirmDotOtpPinCommandValidator()
    {
        RuleFor(x => x.PaymentAttemptId).NotEmpty();
        RuleFor(x => x.Pin).NotEmpty().Matches("^[0-9]{4,8}$").WithMessage("Enter the code from the SMS.");
    }
}

public sealed class ResendDotOtpPinCommandValidator : AbstractValidator<ResendDotOtpPinCommand>
{
    public ResendDotOtpPinCommandValidator()
    {
        RuleFor(x => x.PaymentAttemptId).NotEmpty();
        RuleFor(x => x.PhoneNumber).NotEmpty().MaximumLength(32);
    }
}

internal sealed class ConfirmDotOtpPinCommandHandler(ICurrentUserService currentUser, DotOtpPaymentService service)
    : IRequestHandler<ConfirmDotOtpPinCommand, Result<DotOtpPaymentStatusDto>>
{
    public Task<Result<DotOtpPaymentStatusDto>> Handle(ConfirmDotOtpPinCommand request, CancellationToken cancellationToken) =>
        currentUser.UserId is { } userId
            ? service.ConfirmPinAsync(request.PaymentAttemptId, userId, request.Pin, cancellationToken)
            : Task.FromResult(Result.Failure<DotOtpPaymentStatusDto>(CommerceErrors.AuthenticationRequired));
}

internal sealed class ResendDotOtpPinCommandHandler(ICurrentUserService currentUser, DotOtpPaymentService service)
    : IRequestHandler<ResendDotOtpPinCommand, Result<DotOtpPaymentStatusDto>>
{
    public Task<Result<DotOtpPaymentStatusDto>> Handle(ResendDotOtpPinCommand request, CancellationToken cancellationToken) =>
        currentUser.UserId is { } userId
            ? service.ResendPinAsync(request.PaymentAttemptId, userId, request.PhoneNumber, cancellationToken, request.Language)
            : Task.FromResult(Result.Failure<DotOtpPaymentStatusDto>(CommerceErrors.AuthenticationRequired));
}

internal sealed class CancelDotOtpPaymentCommandHandler(ICurrentUserService currentUser, DotOtpPaymentService service)
    : IRequestHandler<CancelDotOtpPaymentCommand, Result<DotOtpPaymentStatusDto>>
{
    public Task<Result<DotOtpPaymentStatusDto>> Handle(CancelDotOtpPaymentCommand request, CancellationToken cancellationToken) =>
        currentUser.UserId is { } userId
            ? service.CancelAsync(request.PaymentAttemptId, userId, cancellationToken)
            : Task.FromResult(Result.Failure<DotOtpPaymentStatusDto>(CommerceErrors.AuthenticationRequired));
}

internal sealed class GetDotOtpPaymentStatusQueryHandler(ICurrentUserService currentUser, DotOtpPaymentService service)
    : IRequestHandler<GetDotOtpPaymentStatusQuery, Result<DotOtpPaymentStatusDto>>
{
    public Task<Result<DotOtpPaymentStatusDto>> Handle(GetDotOtpPaymentStatusQuery request, CancellationToken cancellationToken) =>
        currentUser.UserId is { } userId
            ? service.GetStatusAsync(request.PaymentAttemptId, userId, cancellationToken)
            : Task.FromResult(Result.Failure<DotOtpPaymentStatusDto>(CommerceErrors.AuthenticationRequired));
}
