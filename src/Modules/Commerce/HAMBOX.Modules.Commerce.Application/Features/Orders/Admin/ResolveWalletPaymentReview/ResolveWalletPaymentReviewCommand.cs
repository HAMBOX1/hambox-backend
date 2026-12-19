using HAMBOX.Application.Abstractions;
using HAMBOX.Modules.Commerce.Application.Services.DotOtp;
using HAMBOX.SharedKernel.Results;
using MediatR;

namespace HAMBOX.Modules.Commerce.Application.Features.Orders.Admin.ResolveWalletPaymentReview;

/// <summary>
/// An admin settles a DOT OTP payment whose outcome HAMBOX never learned (e.g. a timeout during the PIN check),
/// after asking DOT: either it was charged (with DOT's reference) or it was not.
/// </summary>
public sealed record ResolveWalletPaymentReviewCommand(Guid OrderId, bool Charged, string? Reference) : IRequest<Result>;

internal sealed class ResolveWalletPaymentReviewCommandHandler(DotOtpPaymentService service, ICurrentUserService currentUser)
    : IRequestHandler<ResolveWalletPaymentReviewCommand, Result>
{
    public Task<Result> Handle(ResolveWalletPaymentReviewCommand request, CancellationToken cancellationToken)
    {
        var actorId = currentUser.UserId ?? "system";
        return service.ResolveReviewAsync(
            request.OrderId, request.Charged, request.Reference, actorId, currentUser.DisplayName ?? actorId, cancellationToken);
    }
}
