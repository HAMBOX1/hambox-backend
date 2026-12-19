using Asp.Versioning.Builder;
using HAMBOX.Modules.Commerce.Application.Contracts;
using HAMBOX.Modules.Commerce.Application.Features.Checkout.DotOtp;
using HAMBOX.Modules.Commerce.Application.RateLimiting;
using HAMBOX.Modules.Identity.Presentation.Extensions;
using HAMBOX.SharedKernel.Results;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace HAMBOX.Modules.Commerce.Presentation.Endpoints;

/// <summary>
/// DOT OTP wallet checkout (gateway <c>dototp</c>): initiate (sends the SMS PIN), confirm PIN, resend
/// PIN and status. All customer-authenticated; DOT's OTP API has no callback or webhook.
/// </summary>
internal static class DotOtpPaymentEndpoints
{
    public static void MapDotOtpPaymentEndpoints(this IEndpointRouteBuilder app, ApiVersionSet apiVersionSet)
    {
        var group = app.MapGroup("api/v{version:apiVersion}")
            .WithApiVersionSet(apiVersionSet)
            .WithTags("Commerce")
            .HasApiVersion(1);

        group.MapPost("checkout/dot-otp", async Task<Results<Ok<DotOtpPaymentStatusDto>, BadRequest<ProblemDetails>>> (
            [FromBody] InitiateDotOtpCheckoutRequest request,
            HttpContext httpContext,
            ISender sender) =>
        {
            var ipAddress = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var userAgent = httpContext.Request.Headers["User-Agent"].ToString() is { Length: > 0 } ua ? ua : "unknown";
            var language = RequestLanguage(httpContext);

            return ToHttp(await sender.Send(new InitiateDotOtpCheckoutCommand(
                CheckoutEmail.Resolve(httpContext.User, request.Email), request.Country, request.PhoneNumber, request.CustomerName,
                request.Wallet, ipAddress, userAgent, language)));
        })
        .WithName("InitiateDotOtpCheckout")
        .RequireAuthorization()
        .RequireCustomerContext()
        .RequireRateLimiting(CommerceRateLimitPolicies.CheckoutInitiation);

        group.MapPost("payments/dot-otp/{paymentAttemptId:guid}/confirm", async Task<Results<Ok<DotOtpPaymentStatusDto>, BadRequest<ProblemDetails>>> (
            Guid paymentAttemptId,
            [FromBody] ConfirmDotOtpPinRequest request,
            ISender sender) => ToHttp(await sender.Send(new ConfirmDotOtpPinCommand(paymentAttemptId, request.Pin))))
        .WithName("ConfirmDotOtpPin")
        .RequireAuthorization()
        .RequireCustomerContext()
        .RequireRateLimiting(CommerceRateLimitPolicies.CheckoutInitiation);

        group.MapPost("payments/dot-otp/{paymentAttemptId:guid}/resend", async Task<Results<Ok<DotOtpPaymentStatusDto>, BadRequest<ProblemDetails>>> (
            Guid paymentAttemptId,
            [FromBody] ResendDotOtpPinRequest request,
            HttpContext httpContext,
            ISender sender) => ToHttp(await sender.Send(new ResendDotOtpPinCommand(paymentAttemptId, request.PhoneNumber, RequestLanguage(httpContext)))))
        .WithName("ResendDotOtpPin")
        .RequireAuthorization()
        .RequireCustomerContext()
        .RequireRateLimiting(CommerceRateLimitPolicies.CheckoutInitiation);

        group.MapPost("payments/dot-otp/{paymentAttemptId:guid}/cancel", async Task<Results<Ok<DotOtpPaymentStatusDto>, BadRequest<ProblemDetails>>> (
            Guid paymentAttemptId,
            ISender sender) => ToHttp(await sender.Send(new CancelDotOtpPaymentCommand(paymentAttemptId))))
        .WithName("CancelDotOtpPayment")
        .RequireAuthorization()
        .RequireCustomerContext();

        group.MapGet("payments/dot-otp/{paymentAttemptId:guid}/status", async Task<Results<Ok<DotOtpPaymentStatusDto>, BadRequest<ProblemDetails>>> (
            Guid paymentAttemptId,
            ISender sender) => ToHttp(await sender.Send(new GetDotOtpPaymentStatusQuery(paymentAttemptId))))
        .WithName("GetDotOtpPaymentStatus")
        .RequireAuthorization()
        .RequireCustomerContext();
    }

    private static string RequestLanguage(HttpContext httpContext) =>
        httpContext.Request.Headers["Accept-Language"].ToString() is { Length: > 0 } acceptLanguage
            ? acceptLanguage.Split(',')[0].Split(';')[0].Trim()
            : "en";

    private static Results<Ok<DotOtpPaymentStatusDto>, BadRequest<ProblemDetails>> ToHttp(Result<DotOtpPaymentStatusDto> result) =>
        result.IsSuccess
            ? TypedResults.Ok(result.Value)
            : TypedResults.BadRequest(new ProblemDetails
            {
                Title = "Bad Request",
                Detail = result.Error.Description,
                Type = result.Error.Code,
                Status = StatusCodes.Status400BadRequest,
            });
}

internal sealed record InitiateDotOtpCheckoutRequest(string Email, string Country, string PhoneNumber, string? CustomerName, string Wallet);

internal sealed record ConfirmDotOtpPinRequest(string Pin);

internal sealed record ResendDotOtpPinRequest(string PhoneNumber);
