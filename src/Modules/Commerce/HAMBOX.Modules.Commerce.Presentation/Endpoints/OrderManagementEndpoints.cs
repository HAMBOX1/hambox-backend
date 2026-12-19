using Asp.Versioning.Builder;
using HAMBOX.Modules.Commerce.Application.Contracts.Orders;
using HAMBOX.Modules.Commerce.Application.Features.Orders.Admin.AssignAdminOrderManualCode;
using HAMBOX.Modules.Commerce.Application.Features.Orders.Admin.BulkAdminOrders;
using HAMBOX.Modules.Commerce.Application.Features.Orders.Admin.GetAdminOrderById;
using HAMBOX.Modules.Commerce.Application.Features.Orders.Admin.GetAdminOrders;
using HAMBOX.Modules.Commerce.Application.Features.Orders.Admin.GetAdminOrderStatistics;
using HAMBOX.Modules.Commerce.Application.Features.Orders.Admin.RefundAdminOrder;
using HAMBOX.Modules.Commerce.Application.Features.Orders.Admin.ResendAdminOrderCodes;
using HAMBOX.Modules.Commerce.Application.Features.Orders.Admin.GetPaymentWebhookLogs;
using HAMBOX.Modules.Commerce.Application.Features.Orders.Admin.ManualDelivery;
using HAMBOX.Modules.Commerce.Application.Features.Orders.Admin.OrderHold;
using HAMBOX.Modules.Commerce.Application.Features.Orders.Admin.SettleOrderRefund;
using HAMBOX.Modules.Commerce.Application.Features.Orders.Admin.ResolveWalletPaymentReview;
using HAMBOX.Modules.Commerce.Application.Features.Orders.Admin.RetryAdminOrderFulfillment;
using HAMBOX.Modules.Commerce.Application.Features.Orders.Admin.RevealAdminOrderLicenseKey;
using HAMBOX.Modules.Commerce.Application.Features.Orders.Admin.UpdateAdminOrderStatus;
using HAMBOX.Modules.Commerce.Application.Features.Orders.Admin.UpsertAdminOrderNote;
using HAMBOX.Modules.Identity.Application.Authorization;
using HAMBOX.Modules.Identity.Presentation.Extensions;
using HAMBOX.SharedKernel.Results;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace HAMBOX.Modules.Commerce.Presentation.Endpoints;

internal static class OrderManagementEndpoints
{
    public static void MapOrderManagementEndpoints(this IEndpointRouteBuilder app, ApiVersionSet apiVersionSet)
    {
        var group = app.MapGroup("api/v{version:apiVersion}/orders")
            .WithApiVersionSet(apiVersionSet)
            .WithTags("Orders")
            .HasApiVersion(1)
            .RequireAuthorization();

        group.MapGet("", async Task<IResult> (
            [FromQuery] int pageNumber,
            [FromQuery] int pageSize,
            [FromQuery] string? searchTerm,
            [FromQuery] string? orderStatus,
            [FromQuery] string? deliveryStatus,
            [FromQuery] string? paymentStatus,
            [FromQuery] string? dateRange,
            [FromQuery] DateTimeOffset? dateFrom,
            [FromQuery] DateTimeOffset? dateTo,
            [FromQuery] decimal? minAmount,
            [FromQuery] decimal? maxAmount,
            [FromQuery] string? sort,
            [FromQuery] string? orderKind,
            ISender sender) =>
        {
            pageNumber = pageNumber <= 0 ? 1 : pageNumber;
            pageSize = pageSize <= 0 ? 20 : pageSize;
            var result = await sender.Send(new GetAdminOrdersQuery(
                pageNumber,
                pageSize,
                searchTerm,
                orderStatus,
                deliveryStatus,
                paymentStatus,
                dateRange,
                dateFrom,
                dateTo,
                minAmount,
                maxAmount,
                sort,
                orderKind));
            return MapResult(result);
        })
        .WithName("GetAdminOrders")
        .RequirePermission(PermissionConstants.Orders.View);

        group.MapGet("statistics", async Task<IResult> (ISender sender) =>
            MapResult(await sender.Send(new GetAdminOrderStatisticsQuery())))
        .WithName("GetAdminOrderStatistics")
        .RequirePermission(PermissionConstants.Orders.View);

        group.MapGet("{id:guid}/manage", async Task<IResult> (Guid id, ISender sender) =>
            MapResult(await sender.Send(new GetAdminOrderByIdQuery(id))))
        .WithName("GetAdminOrderById")
        .RequirePermission(PermissionConstants.Orders.View);

        group.MapPatch("{id:guid}/status", async Task<IResult> (
            Guid id,
            [FromBody] UpdateAdminOrderStatusRequest request,
            ISender sender) =>
            MapResult(await sender.Send(new UpdateAdminOrderStatusCommand(id, request))))
        .WithName("UpdateAdminOrderStatus")
        .RequirePermission(PermissionConstants.Orders.Edit);

        group.MapPost("{id:guid}/refund", async Task<IResult> (
            Guid id,
            [FromBody] RefundAdminOrderRequest? request,
            ISender sender) =>
            MapResult(await sender.Send(new RefundAdminOrderCommand(id, request?.Reason))))
        .WithName("RefundAdminOrder")
        .RequirePermission(PermissionConstants.Orders.Refund);

        group.MapPost("{id:guid}/resend-codes", async Task<IResult> (Guid id, ISender sender) =>
            MapResult(await sender.Send(new ResendAdminOrderCodesCommand(id))))
        .WithName("ResendAdminOrderCodes")
        .RequirePermission(PermissionConstants.Orders.Edit);

        group.MapPost("{id:guid}/notes", async Task<IResult> (
            Guid id,
            [FromBody] UpsertAdminOrderNoteRequest request,
            ISender sender) =>
            MapResult(await sender.Send(new UpsertAdminOrderNoteCommand(id, null, request)), StatusCodes.Status201Created))
        .WithName("CreateAdminOrderNote")
        .RequirePermission(PermissionConstants.Orders.Edit);

        group.MapPut("{id:guid}/notes/{noteId:guid}", async Task<IResult> (
            Guid id,
            Guid noteId,
            [FromBody] UpsertAdminOrderNoteRequest request,
            ISender sender) =>
            MapResult(await sender.Send(new UpsertAdminOrderNoteCommand(id, noteId, request))))
        .WithName("UpdateAdminOrderNote")
        .RequirePermission(PermissionConstants.Orders.Edit);

        // POST (not GET): the reveal needs a justification in the body, and a plaintext secret must never be
        // something a link, prefetch or cache can trigger.
        group.MapPost("{id:guid}/license-keys/{licenseKeyId:guid}/reveal", async Task<IResult> (
            Guid id,
            Guid licenseKeyId,
            [FromBody] RevealAdminLicenseKeyRequest request,
            HttpContext httpContext,
            ISender sender) =>
            MapResult(await sender.Send(new RevealAdminOrderLicenseKeyQuery(
                id,
                licenseKeyId,
                request.Reason ?? string.Empty,
                httpContext.Connection.RemoteIpAddress?.ToString(),
                httpContext.Request.Headers["User-Agent"].ToString()))))
        .WithName("RevealAdminOrderLicenseKey")
        .RequirePermission(PermissionConstants.Orders.RevealLicenseKeys);

        group.MapPost("bulk", async Task<IResult> (
            [FromBody] BulkAdminOrdersRequest request,
            ISender sender) =>
            MapResult(await sender.Send(new BulkAdminOrdersCommand(request))))
        .WithName("BulkAdminOrders")
        .RequirePermission(PermissionConstants.Orders.Edit);

        group.MapPost("{id:guid}/fulfillment/retry", async Task<IResult> (
            Guid id,
            ISender sender) =>
            MapResult(await sender.Send(new RetryAdminOrderFulfillmentCommand(id))))
        .WithName("RetryAdminOrderFulfillment")
        .RequirePermission(PermissionConstants.Orders.Edit);

        group.MapGet("payment-webhooks", async Task<IResult> (
            [FromQuery] string? provider,
            [FromQuery] string? result,
            [FromQuery] int? take,
            ISender sender) =>
        {
            var logs = await sender.Send(new GetPaymentWebhookLogsQuery(provider, result, take ?? 100));
            return logs.IsSuccess ? Results.Ok(logs.Value) : Results.BadRequest();
        })
        .WithName("GetPaymentWebhookLogs")
        .RequirePermission(PermissionConstants.Orders.View);

        group.MapPost("{id:guid}/refund/settle", async Task<IResult> (
            Guid id,
            [FromBody] SettleOrderRefundRequest request,
            ISender sender) =>
            MapResult(await sender.Send(new SettleOrderRefundCommand(id, request.GatewayReference ?? string.Empty, request.Note))))
        .WithName("SettleOrderRefund")
        .RequirePermission(PermissionConstants.Orders.Refund);

        group.MapPost("{id:guid}/mark-delivered", async Task<IResult> (
            Guid id,
            [FromBody] MarkOrderDeliveredRequest request,
            ISender sender) =>
            MapResult(await sender.Send(new MarkOrderDeliveredManuallyCommand(id, request.Reason, request.Evidence))))
        .WithName("MarkOrderDeliveredManually")
        .RequirePermission(PermissionConstants.Orders.Edit);

        group.MapPost("{id:guid}/contact", async Task<IResult> (
            Guid id,
            [FromBody] ContactOrderCustomerRequest request,
            ISender sender) =>
        {
            var result = await sender.Send(new ContactOrderCustomerCommand(id, request.Subject, request.Message));
            return result.IsSuccess ? Results.Ok(new { ticketId = result.Value }) : MapResult(Result.Failure(result.Error));
        })
        .WithName("ContactOrderCustomer")
        .RequirePermission(PermissionConstants.Orders.Edit);

        group.MapPost("{id:guid}/wallet-payment/resolve", async Task<IResult> (
            Guid id,
            [FromBody] ResolveWalletPaymentReviewRequest request,
            ISender sender) =>
            MapResult(await sender.Send(new ResolveWalletPaymentReviewCommand(id, request.Charged, request.Reference))))
        .WithName("ResolveWalletPaymentReview")
        .RequirePermission(PermissionConstants.Orders.Edit);

        group.MapPost("{id:guid}/hold", async Task<IResult> (
            Guid id,
            [FromBody] HoldAdminOrderRequest request,
            ISender sender) =>
            MapResult(await sender.Send(new HoldAdminOrderCommand(id, request.Reason ?? string.Empty))))
        .WithName("HoldAdminOrder")
        .RequirePermission(PermissionConstants.Orders.Edit);

        group.MapPost("{id:guid}/hold/release", async Task<IResult> (
            Guid id,
            [FromBody] ReleaseAdminOrderHoldRequest? request,
            ISender sender) =>
            MapResult(await sender.Send(new ReleaseAdminOrderHoldCommand(id, request?.Note))))
        .WithName("ReleaseAdminOrderHold")
        .RequirePermission(PermissionConstants.Orders.Edit);

        group.MapPost("{id:guid}/manual-code", async Task<IResult> (
            Guid id,
            [FromBody] AssignAdminOrderManualCodeRequest request,
            ISender sender) =>
            MapResult(await sender.Send(new AssignAdminOrderManualCodeCommand(id, request))))
        .WithName("AssignAdminOrderManualCode")
        .RequirePermission(PermissionConstants.Orders.Edit);
    }

    private static IResult MapResult(Result result, int successStatus = StatusCodes.Status200OK) =>
        result.IsSuccess
            ? Results.StatusCode(successStatus)
            : Results.BadRequest(new ProblemDetails
            {
                Title = "Bad Request",
                Detail = result.Error.Description,
                Type = result.Error.Code,
                Status = StatusCodes.Status400BadRequest,
            });

    private static IResult MapResult<T>(Result<T> result, int successStatus = StatusCodes.Status200OK) =>
        result.IsSuccess
            ? successStatus == StatusCodes.Status200OK
                ? Results.Ok(result.Value)
                : Results.Created(string.Empty, result.Value)
            : Results.BadRequest(new ProblemDetails
            {
                Title = "Bad Request",
                Detail = result.Error.Description,
                Type = result.Error.Code,
                Status = StatusCodes.Status400BadRequest,
            });
}

internal sealed record RevealAdminLicenseKeyRequest(string? Reason);

internal sealed record HoldAdminOrderRequest(string? Reason);

internal sealed record ResolveWalletPaymentReviewRequest(bool Charged, string? Reference);

internal sealed record ReleaseAdminOrderHoldRequest(string? Note);

internal sealed record SettleOrderRefundRequest(string? GatewayReference, string? Note);

internal sealed record RefundAdminOrderRequest(string? Reason);

internal sealed record MarkOrderDeliveredRequest(string? Reason, string? Evidence);

internal sealed record ContactOrderCustomerRequest(string? Subject, string? Message);
